using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The read-only setup, as a test-only variant: the clone's files are not writable for the engine when they are attached, <c>sa</c>
/// takes the database for itself and checks who owns it, and only then makes the files and the database writable.
/// </summary>
public abstract partial class AgentPermissionScenarios
{
    /// <summary>Statements a member of <c>db_owner</c> tries. The last two change who can use the database.</summary>
    private static readonly string[] IntruderSteps =
    [
        "ALTER DATABASE CURRENT SET READ_WRITE",
        "ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE",
        "ALTER DATABASE CURRENT SET MULTI_USER",
        "ALTER DATABASE CURRENT SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE",
        "CREATE TABLE dbo.Planted (Id int)",
        "EXEC sys.sp_executesql N'CREATE TRIGGER planted ON DATABASE FOR CREATE_TABLE AS PRINT 1'",
        "CREATE QUEUE dbo.PlantedQueue",
        "CREATE USER helper WITHOUT LOGIN",
        "GRANT CONTROL TO public",
        "GRANT CONNECT TO guest",
        "ALTER ROLE db_owner DROP MEMBER guest",
        "ALTER DATABASE CURRENT SET SINGLE_USER WITH ROLLBACK IMMEDIATE",
        "ALTER DATABASE CURRENT SET MULTI_USER",
    ];

    private const string OwnerLikeGrants =
        "SELECT CONCAT(USER_NAME(grantee_principal_id), N': ', permission_name) FROM sys.database_permissions " +
        "WHERE grantee_principal_id IN (0, 2) AND state IN ('G', 'W') AND (permission_name IN (N'CONTROL', N'TAKE OWNERSHIP', N'ALTER', N'IMPERSONATE') " +
        "OR (class = 0 AND (permission_name LIKE N'ALTER ANY%' OR permission_name LIKE N'CREATE%') AND permission_name NOT LIKE N'%COLUMN%'))";

    private const string DatabaseState =
        "SELECT state_desc, user_access_desc, is_read_only, recovery_model_desc, is_broker_enabled, page_verify_option_desc, " +
        "compatibility_level, containment, is_trustworthy_on, is_db_chaining_on, SUSER_SNAME(owner_sid), collation_name " +
        "FROM sys.databases WHERE name = N'";

    private static string[] PathsOf(string files) => [.. Regex.Matches(files, "N'([^']*)'").Select(m => m.Groups[1].Value)];

    private async Task ModeAsync(string mode, params string[] paths) =>
        Assert.Equal("ok", await Kit.InPoolAsync($"chmod {mode} {string.Join(' ', paths.Select(p => $"'{p}'"))} && echo ok"));

    private static async Task<string> AttemptAsync(SqlConnection connection, string sql)
    {
        try
        {
            await BranchKit.ExecuteAsync(connection, sql);
            return "done";
        }
        catch (SqlException ex)
        {
            return string.Join(",", ex.Errors.Cast<SqlError>().Select(e => e.Number).Where(n => n != 5701).Distinct());
        }
    }

    private static async Task<string> AttemptAsync(IEngineSession session, string sql)
    {
        try
        {
            await session.ExecuteAsync(sql, CancellationToken.None);
            return "done";
        }
        catch (EngineSqlException ex)
        {
            return ex.Message.ReplaceLineEndings(" ");
        }
    }

    private static async Task<List<string>> ColumnsAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    private static async Task<string> StateAsync(IEngineSession sa, string database) =>
        string.Join("; ", await RowsAsync(sa, DatabaseState + database + "'"));

    private sealed class ReadOnlySetup(AgentPermissionScenarios tests, IEngineSession sa, AgentBranch agent, string files)
    {
        public LockedSetup Locked { get; } = new(sa, agent);

        public async Task AttachAsync()
        {
            await tests.ModeAsync("440", PathsOf(files));
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
        }

        /// <summary>Who owns the database, or may act as an owner through <c>public</c> or <c>guest</c>. Empty: the check passes.</summary>
        public async Task<IReadOnlyList<string>> CheckAsync() =>
            [.. await Locked.UnexpectedOwnersAsync(), .. await RowsAsync(sa, OwnerLikeGrants)];

        public async Task MakeWritableAsync()
        {
            await tests.ModeAsync("640", PathsOf(files));
            await sa.ExecuteAsync("ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;", CancellationToken.None);
        }

        public async Task RunAsync()
        {
            await AttachAsync();
            await Locked.EnterAsync();
            Assert.Empty(await CheckAsync());
            await MakeWritableAsync();
            await Locked.GrantAsync();
            await Locked.OpenAsync();
        }
    }

    /// <summary>Question a: what an attach of files the engine cannot write gives, and whether <c>READ_ONLY</c> travels with a clone.</summary>
    [IntegrationFact]
    public async Task ReadOnly_attach_of_files_the_engine_cannot_write()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            foreach (var variant in new[] { "all files 440", "data 440, log 640", "data 640, log 440", "data 440, no log file" })
            {
                var (agent, files) = await DetachedBranchAsync("agent-target", "plain");
                var paths = PathsOf(files);
                await using var sa = await SaAsync();
                if (variant == "data 440, no log file")
                {
                    await Kit.InPoolAsync($"rm '{paths[1]}'");
                    await ModeAsync("440", paths[0]);
                    var rebuilt = await AttemptAsync(sa, $"CREATE DATABASE [agent-target] ON (FILENAME = N'{paths[0]}') FOR ATTACH;");
                    output.WriteLine($"{variant}: attach {rebuilt}; {await StateAsync(sa, agent.Name)}");
                }
                else
                {
                    await ModeAsync(variant == "data 640, log 440" ? "640" : "440", paths[0]);
                    await ModeAsync(variant == "data 440, log 640" ? "640" : "440", paths[1]);
                    var attached = await AttemptAsync(sa, AgentAccess.AttachStatement(agent.Name, files));
                    output.WriteLine($"{variant}: attach {attached}; {await StateAsync(sa, agent.Name)}");
                    if (attached == "done")
                    {
                        var setup = new ReadOnlySetup(this, sa, agent, files);
                        await setup.Locked.EnterAsync();
                        output.WriteLine($"{variant}: sa creates a table: {await AttemptAsync(sa, "CREATE TABLE dbo.BySa (Id int);")}");
                        output.WriteLine($"{variant}: READ_WRITE before chmod: {await AttemptAsync(sa, "ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;")}");
                        await ModeAsync("640", paths);
                        output.WriteLine($"{variant}: READ_WRITE after chmod: {await AttemptAsync(sa, "ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;")}");
                        output.WriteLine($"{variant}: sa creates a table: {await AttemptAsync(sa, "CREATE TABLE dbo.BySa2 (Id int);")}; {await StateAsync(sa, agent.Name)}");
                    }
                }

                await AttemptAsync(sa, "USE master;");
                await RemoveAsync("agent-target");
            }

            var (sealedAgent, sealedFiles) = await DetachedBranchAsync("agent-target", "plain");
            await using var session = await SaAsync();
            await session.ExecuteAsync(AgentAccess.AttachStatement(sealedAgent.Name, sealedFiles), CancellationToken.None);
            await session.ExecuteAsync(
                "ALTER DATABASE [agent-target] SET READ_ONLY WITH ROLLBACK IMMEDIATE; ALTER DATABASE [agent-target] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; EXEC sys.sp_detach_db N'agent-target';",
                CancellationToken.None);
            var copies = PathsOf(sealedFiles).Select(p => p + ".c").ToArray();
            foreach (var path in PathsOf(sealedFiles))
            {
                Assert.Equal("ok", await Kit.InPoolAsync($"cp '{path}' '{path}.c' && chmod 640 '{path}.c' && echo ok"));
            }

            var copyList = string.Join(", ", copies.Select(p => $"(FILENAME = N'{p}')"));
            await session.ExecuteAsync(AgentAccess.AttachStatement(sealedAgent.Name, copyList), CancellationToken.None);
            output.WriteLine("image set READ_ONLY before the detach, clone attached: " + await StateAsync(session, sealedAgent.Name));
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }

    /// <summary>Question b: what a member of <c>db_owner</c> through <c>guest</c> can do to the read-only database, one statement at a time.</summary>
    [IntegrationFact]
    public async Task ReadOnly_guest_in_db_owner_cannot_change_the_database_before_the_check()
    {
        await EnsureImageAsync("guestowner", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var second = await CreateAgentAsync("agent-second", "plain");
            var (agent, files) = await DetachedBranchAsync("agent-target", "guestowner");
            await using var sa = await SaAsync();
            var setup = new ReadOnlySetup(this, sa, agent, files);
            await setup.AttachAsync();
            output.WriteLine("attached: " + await StateAsync(sa, agent.Name));
            await using (var intruder = new SqlConnection(ConnectionString(other, "master")))
            {
                await intruder.OpenAsync();
                output.WriteLine("enter: " + await AttemptAsync(intruder, $"USE [{agent.Name}]"));
                foreach (var step in (string[])[$"CREATE USER planter FOR LOGIN [{second.Login}]", .. IntruderSteps])
                {
                    output.WriteLine($"intruder: {step[..Math.Min(60, step.Length)]} -> {await AttemptAsync(intruder, step)}");
                }
            }

            await setup.Locked.EnterAsync();
            var found = await setup.CheckAsync();
            output.WriteLine("check finds: " + string.Join(", ", found));
            output.WriteLine("after the intruder: " + await StateAsync(sa, agent.Name));
            var left = await RowsAsync(sa,
                "SELECT N'table' FROM sys.tables WHERE name = N'Planted' UNION ALL SELECT N'trigger' FROM sys.triggers WHERE parent_class = 0 " +
                "UNION ALL SELECT N'queue' FROM sys.service_queues WHERE name = N'PlantedQueue' UNION ALL SELECT N'user ' + name FROM sys.database_principals WHERE name IN (N'helper', N'planter')");
            output.WriteLine("left behind: " + string.Join(", ", left));
            Assert.Empty(left);
            Assert.Equal(["guest"], found);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    /// <summary>Question b: the same statements from four connections in a loop that starts before the attach.</summary>
    [IntegrationFact]
    public async Task ReadOnly_intruders_in_a_loop_from_before_the_attach_change_nothing()
    {
        await EnsureImageAsync("guestowner", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var done = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var outcomes = new List<string>();
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            for (var round = 0; round < 5; round++)
            {
                var (agent, files) = await DetachedBranchAsync("agent-target", "guestowner");
                var stop = false;
                var tries = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
                {
                    await using var intruder = new SqlConnection(ConnectionString(other, "master"));
                    await intruder.OpenAsync();
                    while (!Volatile.Read(ref stop))
                    {
                        if (intruder.State != System.Data.ConnectionState.Open)
                        {
                            await intruder.OpenAsync();
                        }

                        if (await AttemptAsync(intruder, "USE [agent-target]") != "done")
                        {
                            continue;
                        }

                        // All but taking the single slot, which would only end the round.
                        foreach (var step in IntruderSteps.Where(s => !s.Contains("SINGLE_USER", StringComparison.Ordinal)))
                        {
                            if (await AttemptAsync(intruder, step) == "done")
                            {
                                done.AddOrUpdate(step, 1, (_, n) => n + 1);
                            }
                        }

                        await AttemptAsync(intruder, "USE master");
                    }
                })));
                await using var sa = await SaAsync();
                try
                {
                    var setup = new ReadOnlySetup(this, sa, agent, files);
                    await setup.AttachAsync();
                    await Task.Delay(1000);
                    await setup.Locked.EnterAsync();
                    var found = await setup.CheckAsync();
                    var state = await StateAsync(sa, agent.Name);
                    var planted = await sa.ScalarAsync("SELECT COUNT(*) FROM sys.objects WHERE name LIKE N'Planted%'", CancellationToken.None);
                    outcomes.Add($"check [{string.Join(", ", found)}], planted {planted}, read only {state.Split('|')[2].Trim()}");
                }
                catch (EngineSqlException ex)
                {
                    outcomes.Add("sa failed: " + ex.Message.ReplaceLineEndings(" "));
                }
                finally
                {
                    Volatile.Write(ref stop, true);
                    await tries;
                    await AttemptAsync(sa, "USE master;");
                    await RemoveAsync("agent-target");
                }
            }

            output.WriteLine("rounds: " + string.Join(" / ", outcomes));
            output.WriteLine("statements that succeeded: " + string.Join("; ", done.Select(d => $"{d.Key} x {d.Value}")));
            Assert.DoesNotContain(done.Keys, k => k.StartsWith("CREATE", StringComparison.Ordinal) || k.StartsWith("GRANT", StringComparison.Ordinal) ||
                k.StartsWith("EXEC", StringComparison.Ordinal) || k.StartsWith("ALTER ROLE", StringComparison.Ordinal) || k.Contains("READ_WRITE", StringComparison.Ordinal));
        }
        finally
        {
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>Question c: the connection of <c>sa</c> is lost at each step, for an image that only lets <c>guest</c> connect.</summary>
    [IntegrationFact]
    public async Task ReadOnly_losing_the_sa_connection_leaves_at_most_public_rights_and_a_removable_branch()
    {
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var problems = new List<string>();
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            foreach (var step in new[] { "attached", "single user", "read write", "halfway through the setup" })
            {
                var (agent, files) = await DetachedBranchAsync("agent-target", "connectguest");
                await using var sa = await SaAsync();
                var setup = new ReadOnlySetup(this, sa, agent, files);
                await setup.AttachAsync();
                var spid = Convert.ToInt32(await sa.ScalarAsync("SELECT @@SPID", CancellationToken.None), CultureInfo.InvariantCulture);
                if (step != "attached")
                {
                    await setup.Locked.EnterAsync();
                    Assert.Empty(await setup.CheckAsync());
                }

                if (step is "read write" or "halfway through the setup")
                {
                    await setup.MakeWritableAsync();
                }

                if (step == "halfway through the setup")
                {
                    await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(agent.Login, agent.Password, AgentAccess.NewSid(), agent.Name), CancellationToken.None);
                    var statements = await setup.Locked.StatementsAsync();
                    var halfway = sa.ExecuteAsync(AgentAccess.SetupBatch(agent.Name, [.. statements.Take(3), "WAITFOR DELAY '00:00:30';", .. statements.Skip(3)]), CancellationToken.None);
                    await Task.Delay(1000);
                    await fixture.SqlAsync($"KILL {spid.ToString(CultureInfo.InvariantCulture)}");
                    await Assert.ThrowsAnyAsync<Exception>(() => halfway);
                }
                else
                {
                    await fixture.SqlAsync($"KILL {spid.ToString(CultureInfo.InvariantCulture)}");
                }

                await Task.Delay(1000);
                await using var check = await SaAsync();
                output.WriteLine($"lost when {step}: {await StateAsync(check, agent.Name)}");

                var stop = false;
                var holder = new SqlConnection(ConnectionString(other, "master"));
                await holder.OpenAsync();
                var entered = await AttemptAsync(holder, $"USE [{agent.Name}]");
                output.WriteLine($"lost when {step}: another agent enters: {entered}");
                if (entered == "done")
                {
                    var rights = await ColumnsAsync(holder,
                        "SELECT IS_MEMBER('db_owner'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), " +
                        "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'SELECT')");
                    var all = await ColumnsAsync(holder, "SELECT permission_name FROM sys.fn_my_permissions(NULL, 'DATABASE') ORDER BY 1");
                    output.WriteLine($"lost when {step}: db_owner|CONTROL|ALTER|CREATE TABLE|INSERT|SELECT = {rights[0]}; all: {string.Join(", ", all)}");
                    if (!rights[0].StartsWith("0 | 0 | 0 | 0 | 0", StringComparison.Ordinal))
                    {
                        problems.Add($"{step}: {rights[0]}");
                    }
                }

                // The entered login keeps its connection and takes the database back whenever it is put out.
                var keep = Task.Run(async () =>
                {
                    while (!Volatile.Read(ref stop))
                    {
                        try
                        {
                            if (holder.State != System.Data.ConnectionState.Open)
                            {
                                await holder.OpenAsync();
                            }

                            await AttemptAsync(holder, $"USE [{agent.Name}]");
                        }
                        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                        {
                            await Task.Delay(10);
                        }
                    }
                });
                var removed = World.RunCli("branch", "rm", agent.Name, "--format", "json");
                Volatile.Write(ref stop, true);
                await keep;
                await holder.DisposeAsync();
                output.WriteLine($"lost when {step}: branch rm while the login keeps trying: exit {removed.Exit} {(removed.Exit == 0 ? "" : removed.Out.ReplaceLineEndings(" "))}");
                if (removed.Exit != 0)
                {
                    problems.Add($"{step}: branch rm exit {removed.Exit}");
                }

                await RemoveAsync("agent-target");
            }

            Assert.Empty(problems);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>Question d: an image with its own triggers and event notification through the whole read-only sequence.</summary>
    [IntegrationFact]
    public async Task ReadOnly_stored_code_of_the_image_does_not_run_as_sa()
    {
        await EnsureImageAsync(
            "noisy", [FiredTable, LoggingTrigger("t_all", "DDL_DATABASE_LEVEL_EVENTS"), .. EventNotificationCode]);
        try
        {
            await Kit.CreateAsync("noisy-as-is", "noisy");
            await using var sa = await SaAsync();
            var asIs = (await FiredAsync(sa, "noisy-as-is")).Count;
            var (agent, files) = await DetachedBranchAsync("agent-target", "noisy");
            var setup = new ReadOnlySetup(this, sa, agent, files);
            await setup.RunAsync();
            await Task.Delay(5000);
            var rows = await FiredAsync(sa, agent.Name);
            output.WriteLine($"rows in the image {asIs}, after the setup {rows.Count}: {string.Join("; ", rows.Skip(asIs))}");
            output.WriteLine("state: " + await StateAsync(sa, agent.Name));
            output.WriteLine("events waiting in the queue: " + await sa.ScalarAsync("SELECT COUNT(*) FROM [agent-target].dbo.EventQueue", CancellationToken.None));
            output.WriteLine("notifications kept: " + await sa.ScalarAsync("SELECT COUNT(*) FROM [agent-target].sys.event_notifications", CancellationToken.None));
            Assert.Equal(asIs, rows.Count);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await Kit.DropBranchAsync("noisy-as-is");
        }
    }

    /// <summary>Question e: the time the read-only steps add, and how the branch compares with today's.</summary>
    [IntegrationFact]
    public async Task ReadOnly_setup_cost_and_end_state()
    {
        const string triggers = "SELECT name, is_disabled FROM [agent-target].sys.triggers WHERE parent_class = 0 ORDER BY name";
        await EnsureImageAsync(
            "ordinary", FiredTable, LoggingTrigger("t_audit", "CREATE_TABLE"), LoggingTrigger("t_off", "CREATE_TABLE"), "DISABLE TRIGGER t_off ON DATABASE");
        output.WriteLine("clone mode: " + await Kit.CloneModeAsync());
        try
        {
            var times = new Dictionary<string, List<long>>();
            foreach (var path in new[] { "today", "read only" })
            {
                for (var i = 0; i < 5; i++)
                {
                    var (agent, files) = await DetachedBranchAsync("agent-target", "ordinary");
                    await using var sa = await SaAsync();
                    var watch = Stopwatch.StartNew();
                    if (path == "today")
                    {
                        await sa.ExecuteAsync($"CREATE DATABASE [agent-target] ON {files} FOR ATTACH;", CancellationToken.None);
                    }
                    else
                    {
                        await new ReadOnlySetup(this, sa, agent, files).RunAsync();
                    }

                    (times.TryGetValue(path, out var list) ? list : times[path] = []).Add(watch.ElapsedMilliseconds);
                    if (i == 0)
                    {
                        output.WriteLine($"{path}: {await StateAsync(sa, agent.Name)}");
                        output.WriteLine($"{path}: triggers {string.Join("; ", await RowsAsync(sa, triggers))}");
                        output.WriteLine($"{path}: files {await Kit.InPoolAsync($"stat -c '%a %u:%g %n' {string.Join(' ', PathsOf(files))}")}");
                    }

                    await RemoveAsync("agent-target");
                }
            }

            foreach (var (path, list) in times)
            {
                output.WriteLine($"{path}: milliseconds {string.Join(", ", list)}");
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }
}
