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

    /// <summary>A login that gets in as <c>guest</c> must have no more than <c>public</c>: no role and no permission but <c>CONNECT</c>.</summary>
    private const string GuestBeyondConnect =
        "SELECT CONCAT(N'guest in role ', USER_NAME(role_principal_id)) FROM sys.database_role_members WHERE member_principal_id = 2 " +
        "UNION ALL SELECT CONCAT(N'guest has ', permission_name) FROM sys.database_permissions WHERE grantee_principal_id = 2 AND state IN ('G', 'W') AND permission_name <> N'CONNECT'";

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
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.CloseAsync();
                await connection.OpenAsync();
            }

            await BranchKit.ExecuteAsync(connection, sql);
            return "done";
        }
        catch (InvalidOperationException)
        {
            return "connection closed";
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

    private sealed class RefusedException(string found) : Exception("refused: " + found);

    private sealed class ReadOnlySetup(AgentPermissionScenarios tests, IEngineSession sa, AgentBranch agent, string files)
    {
        public LockedSetup Locked { get; } = new(sa, agent);

        /// <summary>The image's options, read before any <c>ALTER DATABASE</c>: the first one on a read-only database loses them.</summary>
        private object?[] _options = [];

        public async Task AttachAsync()
        {
            await tests.ModeAsync("440", PathsOf(files));
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
            _options = (await sa.QueryAsync($"SELECT recovery_model_desc, page_verify_option_desc FROM sys.databases WHERE name = N'{agent.Name}'", CancellationToken.None))[0];
        }

        /// <summary>Gives the database the options the image had. The query store's own wanted state is kept inside the database.</summary>
        public async Task RestoreOptionsAsync()
        {
            await sa.ExecuteAsync($"ALTER DATABASE CURRENT SET RECOVERY {_options[0]};", CancellationToken.None);
            await sa.ExecuteAsync($"ALTER DATABASE CURRENT SET PAGE_VERIFY {_options[1]};", CancellationToken.None);
            var store = (string?)await sa.ScalarAsync("SELECT desired_state_desc FROM sys.database_query_store_options", CancellationToken.None);
            if (store is "READ_WRITE" or "READ_ONLY")
            {
                await sa.ExecuteAsync($"ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = {store});", CancellationToken.None);
            }
        }

        /// <summary>Who owns the database, or may act as an owner through <c>public</c> or <c>guest</c>. Empty: the check passes.</summary>
        public async Task<IReadOnlyList<string>> CheckAsync() =>
            [.. await Locked.UnexpectedOwnersAsync(), .. await RowsAsync(sa, OwnerLikeGrants), .. await RowsAsync(sa, GuestBeyondConnect)];

        public async Task MakeWritableAsync()
        {
            await tests.ModeAsync("640", PathsOf(files));
            await sa.ExecuteAsync("ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;", CancellationToken.None);
        }

        public async Task RunAsync()
        {
            await AttachAsync();
            await ContinueAsync();
        }

        /// <summary>Every step after the attach. A step that fails throws, and nothing after it runs.</summary>
        public async Task ContinueAsync()
        {
            Assert.True(Convert.ToBoolean(await sa.ScalarAsync($"SELECT is_read_only FROM sys.databases WHERE name = N'{agent.Name}'", CancellationToken.None), CultureInfo.InvariantCulture),
                "The attach is not read only.");
            await Locked.EnterAsync();
            var found = await CheckAsync();
            if (found.Count > 0)
            {
                throw new RefusedException(string.Join(", ", found));
            }

            await MakeWritableAsync();
            Assert.Equal($"{agent.Name} | SINGLE_USER", (await RowsAsync(sa, "SELECT DB_NAME(), user_access_desc FROM sys.databases WHERE database_id = DB_ID()"))[0]);
            Assert.Empty(await CheckAsync());
            await RestoreOptionsAsync();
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
                        // A failed READ_WRITE has thrown the session out to master.
                        output.WriteLine($"{variant}: after the failure sa is in {await sa.ScalarAsync("SELECT DB_NAME()", CancellationToken.None)}; back in: {await AttemptAsync(sa, "USE [agent-target];")}");
                        output.WriteLine($"{variant}: READ_WRITE after chmod: {await AttemptAsync(sa, "ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;")}");
                        output.WriteLine($"{variant}: sa creates a table: {await AttemptAsync(sa, "CREATE TABLE dbo.BySa2 (Id int);")}; {await StateAsync(sa, agent.Name)}");
                    }
                }

                await AttemptAsync(sa, "USE master;");
                output.WriteLine($"{variant}: drop by the same session: {await AttemptAsync(sa, "IF DB_ID(N'agent-target') IS NOT NULL DROP DATABASE [agent-target];")}");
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
            Assert.Contains("guest", found);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    /// <summary>Everything of a database that a login could have added to: objects, principals, members, permissions, triggers, notifications.</summary>
    private const string Catalog =
        "SELECT CONCAT(N'object ', s.name, N'.', o.name, N' ', o.type COLLATE DATABASE_DEFAULT) FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id WHERE o.is_ms_shipped = 0 " +
        "UNION ALL SELECT CONCAT(N'principal ', name, N' ', type COLLATE DATABASE_DEFAULT) FROM sys.database_principals WHERE is_fixed_role = 0 AND principal_id > 4 " +
        "UNION ALL SELECT CONCAT(N'member ', USER_NAME(member_principal_id), N' of ', USER_NAME(role_principal_id)) FROM sys.database_role_members " +
        "UNION ALL SELECT CONCAT(N'permission ', state COLLATE DATABASE_DEFAULT, N' ', permission_name COLLATE DATABASE_DEFAULT, N' ', class, N' ', USER_NAME(grantee_principal_id)) FROM sys.database_permissions WHERE class <> 1 OR major_id >= 0 " +
        "UNION ALL SELECT CONCAT(N'trigger ', name, N' ', is_disabled) FROM sys.triggers " +
        "UNION ALL SELECT CONCAT(N'notification ', name) FROM sys.event_notifications";

    private async Task<string[]> CatalogAsync(string database, string without)
    {
        await using var sa = await SaAsync();
        await sa.ExecuteAsync($"USE [{database}];", CancellationToken.None);
        var rows = (await RowsAsync(sa, Catalog)).Where(r => !r.Contains(without, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        await sa.ExecuteAsync("USE master;", CancellationToken.None);
        return rows;
    }

    /// <summary>
    /// Question b: two other logins try from before the attach until after <c>MULTI_USER</c>, inside the database and from
    /// <c>master</c> by its name. With <c>guest</c> in <c>db_owner</c> the setup refuses; with a connecting <c>guest</c> it finishes.
    /// </summary>
    [IntegrationFact]
    public async Task ReadOnly_intruders_in_a_loop_from_before_the_attach_change_nothing()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var done = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var outcomes = new List<string>();
        var changed = new List<string>();
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var second = await CreateAgentAsync("agent-second", "plain");
            var expected = new Dictionary<string, string[]>();
            foreach (var image in new[] { "guestowner", "connectguest" })
            {
                await Kit.CreateAsync("agent-as-is", image);
                expected[image] = await CatalogAsync("agent-as-is", "sqlbranch_");
                await Kit.DropBranchAsync("agent-as-is");
            }

            // The single slot, going offline, renaming and dropping only take the branch away; the cleanup test covers them.
            string[] inside = [.. IntruderSteps.Where(s => !s.Contains("SINGLE_USER", StringComparison.Ordinal)), "INSERT dbo.Item (Id) VALUES (1)", $"CREATE USER planter FOR LOGIN [{second.Login}]", "ALTER ROLE db_owner ADD MEMBER planter"];
            string[] outside =
            [
                "ALTER DATABASE [agent-target] SET READ_WRITE WITH ROLLBACK IMMEDIATE", "ALTER DATABASE [agent-target] SET MULTI_USER WITH ROLLBACK IMMEDIATE",
                "ALTER DATABASE [agent-target] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE",
            ];
            foreach (var image in new[] { "guestowner", "connectguest" })
            {
                for (var round = 0; round < 5; round++)
                {
                    var (agent, files) = await DetachedBranchAsync("agent-target", image);
                    var stop = false;
                    var entered = 0;
                    var tries = Task.WhenAll(new[] { other, second, other, second }.Select(login => Task.Run(async () =>
                    {
                        await using var intruder = new SqlConnection(ConnectionString(login, "master"));
                        await intruder.OpenAsync();
                        while (!Volatile.Read(ref stop))
                        {
                            if (intruder.State != System.Data.ConnectionState.Open)
                            {
                                await intruder.OpenAsync();
                            }

                            foreach (var step in outside)
                            {
                                if (await AttemptAsync(intruder, step) == "done")
                                {
                                    done.AddOrUpdate($"{image}: {step}", 1, (_, n) => n + 1);
                                }
                            }

                            if (await AttemptAsync(intruder, "USE [agent-target]") != "done")
                            {
                                continue;
                            }

                            Interlocked.Increment(ref entered);
                            foreach (var step in inside)
                            {
                                if (await AttemptAsync(intruder, step) == "done")
                                {
                                    done.AddOrUpdate($"{image}: {step}", 1, (_, n) => n + 1);
                                }
                            }

                            await AttemptAsync(intruder, "USE master");
                        }
                    })));
                    var outcome = "finished";
                    await using var sa = await SaAsync();
                    try
                    {
                        var setup = new ReadOnlySetup(this, sa, agent, files);
                        await setup.AttachAsync();
                        await Task.Delay(1000);
                        await setup.ContinueAsync();
                        await Task.Delay(1000);
                    }
                    catch (Exception ex) when (ex is RefusedException or EngineSqlException or Xunit.Sdk.XunitException)
                    {
                        outcome = ex.Message.ReplaceLineEndings(" ");
                    }
                    finally
                    {
                        Volatile.Write(ref stop, true);
                        await tries;
                        await AttemptAsync(sa, "USE master;");
                    }

                    if (outcome == "finished")
                    {
                        var after = await CatalogAsync("agent-target", agent.User);
                        var difference = after.Except(expected[image]).Concat(expected[image].Except(after)).ToArray();
                        var rows = Convert.ToInt32(await sa.ScalarAsync("SELECT COUNT(*) FROM [agent-target].dbo.Item", CancellationToken.None), CultureInfo.InvariantCulture);
                        if (difference.Length > 0 || rows != 0)
                        {
                            changed.Add($"{image} round {round}: {string.Join("; ", difference)}, rows {rows}");
                        }
                    }

                    outcomes.Add($"{image} {round}: {outcome} (entries {entered})");
                    await RemoveAsync("agent-target");
                }
            }

            output.WriteLine("rounds: " + string.Join(" / ", outcomes));
            output.WriteLine("statements that succeeded: " + string.Join("; ", done.Select(d => $"{d.Key} x {d.Value}")));
            Assert.Empty(changed);
            Assert.DoesNotContain(outcomes, o => o.StartsWith("guestowner", StringComparison.Ordinal) && o.Contains(": finished", StringComparison.Ordinal));
            Assert.DoesNotContain(done.Keys, k => k.Contains(": CREATE", StringComparison.Ordinal) || k.Contains(": GRANT", StringComparison.Ordinal) ||
                k.Contains(": EXEC", StringComparison.Ordinal) || k.Contains(": INSERT", StringComparison.Ordinal) || k.Contains(": ALTER ROLE", StringComparison.Ordinal) ||
                k.Contains("READ_WRITE", StringComparison.Ordinal));
        }
        finally
        {
            await RemoveAsync("agent-target");
            await Kit.DropBranchAsync("agent-as-is");
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    private static readonly string[] Settings =
    [
        "ENABLE_BROKER WITH ROLLBACK IMMEDIATE", "NEW_BROKER WITH ROLLBACK IMMEDIATE", "HONOR_BROKER_PRIORITY ON", "RECOVERY SIMPLE", "AUTO_CLOSE ON",
        "AUTO_SHRINK ON", "PAGE_VERIFY NONE", "ANSI_NULLS ON", "RECURSIVE_TRIGGERS ON", "CURSOR_DEFAULT LOCAL", "AUTO_UPDATE_STATISTICS OFF",
        "PARAMETERIZATION FORCED", "ALLOW_SNAPSHOT_ISOLATION ON", "READ_COMMITTED_SNAPSHOT ON", "DELAYED_DURABILITY = FORCED",
        "TARGET_RECOVERY_TIME = 120 SECONDS", "TRUSTWORTHY ON", "DB_CHAINING ON", "CONTAINMENT = PARTIAL", "ENCRYPTION ON",
        "COMPATIBILITY_LEVEL = 100", "QUERY_STORE = OFF", "DATE_CORRELATION_OPTIMIZATION ON", "ACCELERATED_DATABASE_RECOVERY = ON",
    ];

    private async Task<Dictionary<string, string>> DatabaseRowAsync(string database)
    {
        await using var connection = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"127.0.0.1,{World.Port.ToString(CultureInfo.InvariantCulture)}",
            UserID = "sa",
            Password = World.Password,
            TrustServerCertificate = true,
            Pooling = false,
        }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT * FROM sys.databases WHERE name = N'{database}'", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        string[] own = ["name", "database_id", "create_date", "service_broker_guid", "log_reuse_wait", "log_reuse_wait_desc"];
        return Enumerable.Range(0, reader.FieldCount).Where(i => !own.Contains(reader.GetName(i)))
            .ToDictionary(reader.GetName, i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "");
    }

    /// <summary>
    /// Question b: which settings changed on the read-only database are still there after <c>READ_WRITE</c>, and which of them a
    /// login that only connects as <c>guest</c> can change. The setup of a <c>guest</c> owner is refused; it is finished here only to look.
    /// </summary>
    [IntegrationFact]
    public async Task ReadOnly_settings_an_intruder_changed_and_what_is_left_of_them()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            foreach (var image in new[] { "connectguest", "guestowner" })
            {
                await Kit.CreateAsync("agent-as-is", image);
                var expected = await DatabaseRowAsync("agent-as-is");
                await Kit.DropBranchAsync("agent-as-is");

                var (agent, files) = await DetachedBranchAsync("agent-target", image);
                await using var sa = await SaAsync();
                var setup = new ReadOnlySetup(this, sa, agent, files);
                await setup.AttachAsync();
                var attached = await DatabaseRowAsync("agent-target");
                var accepted = new List<string>();
                await using (var intruder = new SqlConnection(ConnectionString(other, "master")))
                {
                    await intruder.OpenAsync();
                    foreach (var setting in Settings)
                    {
                        var result = await AttemptAsync(intruder, $"ALTER DATABASE [agent-target] SET {setting}");
                        if (result == "done")
                        {
                            accepted.Add(setting);
                        }
                        else
                        {
                            output.WriteLine($"{image}: {setting} -> {result}");
                        }
                    }
                }

                output.WriteLine($"{image}: accepted from the intruder: {string.Join("; ", accepted)}");
                await setup.Locked.EnterAsync();
                await setup.MakeWritableAsync();
                await setup.Locked.GrantAsync();
                await setup.Locked.OpenAsync();
                var after = await DatabaseRowAsync("agent-target");
                output.WriteLine($"{image}: differs from today's branch: {string.Join("; ", expected.Where(e => after[e.Key] != e.Value).Select(e => $"{e.Key}: {e.Value} -> {after[e.Key]}"))}");
                output.WriteLine($"{image}: right after the attach differs: {string.Join("; ", expected.Where(e => attached[e.Key] != e.Value).Select(e => $"{e.Key}: {e.Value} -> {attached[e.Key]}"))}");
                if (image == "connectguest")
                {
                    Assert.Empty(accepted);
                }

                await RemoveAsync("agent-target");
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
            await Kit.DropBranchAsync("agent-as-is");
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>Where the image's database options are lost on a read-only attach.</summary>
    [IntegrationFact]
    public async Task ReadOnly_probe_of_the_database_options()
    {
        await EnsureImageAsync("ordinary2", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        const string options = "SELECT recovery_model_desc, page_verify_option_desc, is_query_store_on, snapshot_isolation_state, user_access_desc, is_read_only FROM sys.databases WHERE name = N'agent-target'";
        try
        {
            await Kit.CreateAsync("agent-as-is", "ordinary2");
            await using (var reader = await SaAsync())
            {
                output.WriteLine("today: " + (await RowsAsync(reader, options.Replace("agent-target", "agent-as-is", StringComparison.Ordinal)))[0]);
            }

            await Kit.DropBranchAsync("agent-as-is");
            foreach (var (label, attach, enter) in new (string, string, bool)[]
            {
                ("restricted, single user", " WITH RESTRICTED_USER", true), ("restricted, no single user", " WITH RESTRICTED_USER", false),
                ("plain attach, single user", "", true), ("plain attach, no single user", "", false),
            })
            {
                var (agent, files) = await DetachedBranchAsync("agent-target", "ordinary2");
                await using (var sa = await SaAsync())
                {
                    await ModeAsync("440", PathsOf(files));
                    await sa.ExecuteAsync($"CREATE DATABASE [agent-target] ON {files} FOR ATTACH{attach};", CancellationToken.None);
                    output.WriteLine($"{label}: attached {(await RowsAsync(sa, options))[0]}");
                    if (enter)
                    {
                        await new LockedSetup(sa, agent).EnterAsync();
                        output.WriteLine($"{label}: entered {(await RowsAsync(sa, options))[0]}");
                    }

                    await ModeAsync("640", PathsOf(files));
                    var write = await AttemptAsync(sa, "ALTER DATABASE [agent-target] SET READ_WRITE WITH ROLLBACK IMMEDIATE;");
                    output.WriteLine($"{label}: READ_WRITE {write}; {(await RowsAsync(sa, options))[0]}");
                    await AttemptAsync(sa, "ALTER DATABASE [agent-target] SET MULTI_USER;");
                    await AttemptAsync(sa, "USE master;");
                }

                await RemoveAsync("agent-target");
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
            await Kit.DropBranchAsync("agent-as-is");
        }
    }

    /// <summary>
    /// Which statements remove a <c>SINGLE_USER</c> database: with <c>sa</c>'s own session left in <c>master</c>, and against
    /// another login that takes the slot again as fast as it can. Each way is tried five times.
    /// </summary>
    [IntegrationFact]
    public async Task ReadOnly_probe_of_the_drop_of_a_single_user_database()
    {
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        const string single = "ALTER DATABASE [agent-target] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;";
        const string drop = "DROP DATABASE [agent-target];";
        const string offline = "ALTER DATABASE [agent-target] SET OFFLINE WITH ROLLBACK IMMEDIATE;";
        const string left = "SELECT COUNT(*) FROM sys.databases WHERE name = N'agent-target'";
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");

            // sa set SINGLE_USER, left for master and keeps its connection: what holds the database, and who may drop it.
            foreach (var sameSession in new[] { true, false })
            {
                var (agent, files) = await DetachedBranchAsync("agent-target", "connectguest");
                await using var sa = await SaAsync();
                await ModeAsync("440", PathsOf(files));
                await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
                await new LockedSetup(sa, agent).EnterAsync();
                await sa.ExecuteAsync("USE master;", CancellationToken.None);
                await using var second = await SaAsync();
                var holding = await RowsAsync(second, "SELECT request_session_id, request_mode FROM sys.dm_tran_locks WHERE resource_type = N'DATABASE' AND resource_database_id = DB_ID(N'agent-target')");
                output.WriteLine($"sa session {await sa.ScalarAsync("SELECT @@SPID", CancellationToken.None)} left for master; database locks held by: {string.Join("; ", holding)}");
                var by = sameSession ? sa : second;
                output.WriteLine($"drop by {(sameSession ? "the same session" : "another session")}: {await AttemptAsync(by, drop)}; databases left {await second.ScalarAsync(left, CancellationToken.None)}");
                await AttemptAsync(sa, "ALTER DATABASE [agent-target] SET MULTI_USER;");
                await RemoveAsync("agent-target");
            }

            foreach (var (label, statements) in new (string, string[])[]
            {
                ("single user, then drop", [single, drop]), ("single user and drop in one batch", [single + " " + drop]),
                ("offline, then drop", [offline, drop]), ("offline and drop in one batch", [offline + " " + drop]),
                ("restricted, single user and drop", ["ALTER DATABASE [agent-target] SET RESTRICTED_USER WITH ROLLBACK IMMEDIATE;", single + " " + drop]),
                ("kill the sessions in it and drop, one batch, up to 50 times", [.. Enumerable.Repeat(KillAndDrop, 50)]),
            })
            {
                var outcomes = new List<string>();
                for (var i = 0; i < 3; i++)
                {
                    var (agent, files) = await DetachedBranchAsync("agent-target", "connectguest");
                    await using (var sa = await SaAsync())
                    {
                        await ModeAsync("440", PathsOf(files));
                        await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
                        await new LockedSetup(sa, agent).EnterAsync();
                        await fixture.SqlAsync($"KILL {await sa.ScalarAsync("SELECT @@SPID", CancellationToken.None)}");
                    }

                    var holder = new SqlConnection(ConnectionString(other, "master"));
                    await holder.OpenAsync();
                    var stop = false;
                    var keep = KeepEnteringAsync(holder, "agent-target", () => Volatile.Read(ref stop));
                    await Task.Delay(200);
                    await using var cleaner = await SaAsync();
                    var errors = new List<string>();
                    foreach (var statement in statements)
                    {
                        if (Convert.ToInt32(await cleaner.ScalarAsync(left, CancellationToken.None), CultureInfo.InvariantCulture) == 0)
                        {
                            break;
                        }

                        var result = await AttemptAsync(cleaner, statement);
                        if (result != "done")
                        {
                            errors.Add(result.Split('.')[0]);
                        }
                    }

                    var remaining = Convert.ToInt32(await cleaner.ScalarAsync(left, CancellationToken.None), CultureInfo.InvariantCulture);
                    Volatile.Write(ref stop, true);
                    await keep;
                    await holder.DisposeAsync();
                    outcomes.Add(remaining == 0 ? "removed" : "left (" + string.Join(" / ", errors) + ")");
                    await RemoveAsync("agent-target");
                }

                output.WriteLine($"{label}: {string.Join(", ", outcomes)}");
            }

            var (idleAgent, idleFiles) = await DetachedBranchAsync("agent-target", "connectguest");
            await using (var sa = await SaAsync())
            {
                await ModeAsync("440", PathsOf(idleFiles));
                await sa.ExecuteAsync(AgentAccess.AttachStatement(idleAgent.Name, idleFiles), CancellationToken.None);
                await new LockedSetup(sa, idleAgent).EnterAsync();
                await fixture.SqlAsync($"KILL {await sa.ScalarAsync("SELECT @@SPID", CancellationToken.None)}");
            }

            await using (var idle = new SqlConnection(ConnectionString(other, "master")))
            {
                await idle.OpenAsync();
                output.WriteLine("idle holder enters: " + await AttemptAsync(idle, "USE [agent-target]"));
                var removed = World.RunCli("branch", "rm", "agent-target", "--format", "json");
                output.WriteLine($"idle holder: branch rm exit {removed.Exit} {(removed.Exit == 0 ? "" : removed.Out.ReplaceLineEndings(" "))}");
            }
        }
        finally
        {
            await AttemptSqlAsync("IF DB_ID(N'agent-target') IS NOT NULL ALTER DATABASE [agent-target] SET OFFLINE WITH ROLLBACK IMMEDIATE");
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }

    private const string KillAndDrop =
        "DECLARE @k nvarchar(max) = N''; SELECT @k += N'KILL ' + CONVERT(nvarchar(10), request_session_id) + N';' FROM sys.dm_tran_locks " +
        "WHERE resource_type = N'DATABASE' AND resource_database_id = DB_ID(N'agent-target') AND request_session_id <> @@SPID; " +
        "BEGIN TRY EXEC (@k); END TRY BEGIN CATCH END CATCH; IF DB_ID(N'agent-target') IS NOT NULL DROP DATABASE [agent-target];";

    private static async Task KeepEnteringAsync(SqlConnection holder, string database, Func<bool> stop)
    {
        await Task.Yield();
        while (!stop())
        {
            try
            {
                if (holder.State != System.Data.ConnectionState.Open)
                {
                    await holder.OpenAsync();
                }

                await AttemptAsync(holder, $"USE [{database}]");
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                await Task.Delay(10);
            }
        }
    }

    private async Task AttemptSqlAsync(string sql)
    {
        await using var sa = await SaAsync();
        await AttemptAsync(sa, sql);
    }

    /// <summary>The check refuses every image in which a login that enters as <c>guest</c> would have more than <c>public</c>.</summary>
    [IntegrationFact]
    public async Task ReadOnly_check_refuses_a_guest_with_more_than_connect()
    {
        (string Image, string Grant)[] cases =
        [
            ("guestsecurity", "ALTER ROLE db_securityadmin ADD MEMBER guest"), ("guestwriter", "ALTER ROLE db_datawriter ADD MEMBER guest"),
            ("guestinsert", "GRANT INSERT TO guest"), ("publiccontrol", "GRANT CONTROL TO public"),
            ("nestedowner", "CREATE ROLE r1; ALTER ROLE db_owner ADD MEMBER r1; ALTER ROLE r1 ADD MEMBER guest"),
        ];
        try
        {
            foreach (var (image, grant) in cases)
            {
                await EnsureImageAsync(image, "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest", grant);
                var (agent, files) = await DetachedBranchAsync("agent-target", image);
                await using var sa = await SaAsync();
                var setup = new ReadOnlySetup(this, sa, agent, files);
                var refused = await Assert.ThrowsAsync<RefusedException>(setup.RunAsync);
                output.WriteLine($"{image}: {refused.Message}");
                // sa's session holds the single slot even from master: the same session gives the database back.
                await AttemptAsync(sa, "ALTER DATABASE CURRENT SET MULTI_USER; USE master;");
                await RemoveAsync("agent-target");
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }

    /// <summary>
    /// Question c: the connection of <c>sa</c> is lost at each step. With a <c>guest</c> that only connects, whoever enters has no more
    /// than <c>public</c>. With <c>guest</c> in <c>db_owner</c> the setup refuses before the files are writable, and nothing can be written.
    /// </summary>
    [IntegrationFact]
    public async Task ReadOnly_losing_the_sa_connection_leaves_at_most_public_rights_and_a_removable_branch()
    {
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var problems = new List<string>();
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            (string Image, string Step)[] cases =
            [
                ("connectguest", "attached"), ("connectguest", "single user"), ("connectguest", "chmod"), ("connectguest", "read write"),
                ("connectguest", "halfway through the setup"), ("guestowner", "attached"), ("guestowner", "single user"),
            ];
            foreach (var (image, step) in cases)
            {
                var name = $"{image}, lost when {step}";
                var (agent, files) = await DetachedBranchAsync("agent-target", image);
                await using var sa = await SaAsync();
                var setup = new ReadOnlySetup(this, sa, agent, files);
                await setup.AttachAsync();
                var spid = Convert.ToInt32(await sa.ScalarAsync("SELECT @@SPID", CancellationToken.None), CultureInfo.InvariantCulture);
                if (step != "attached")
                {
                    await setup.Locked.EnterAsync();
                    var found = await setup.CheckAsync();
                    Assert.Equal(image == "guestowner", found.Count > 0);
                }

                if (step == "chmod")
                {
                    await ModeAsync("640", PathsOf(files));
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
                var modes = (await Kit.InPoolAsync($"stat -c %a {string.Join(' ', PathsOf(files))}")).ReplaceLineEndings(" ");
                output.WriteLine($"{name}: {await StateAsync(check, agent.Name)}; file modes {modes}");

                var holder = new SqlConnection(ConnectionString(other, "master"));
                await holder.OpenAsync();
                var entered = await AttemptAsync(holder, $"USE [{agent.Name}]");
                output.WriteLine($"{name}: another agent enters: {entered}");
                if (entered == "done")
                {
                    var rights = await ColumnsAsync(holder,
                        "SELECT IS_MEMBER('db_owner'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), " +
                        "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'SELECT')");
                    var all = await ColumnsAsync(holder, "SELECT permission_name FROM sys.fn_my_permissions(NULL, 'DATABASE') ORDER BY 1");
                    var create = await AttemptAsync(holder, "CREATE TABLE dbo.Planted (Id int)");
                    var insert = await AttemptAsync(holder, "INSERT dbo.Item (Id) VALUES (1)");
                    var writable = await AttemptAsync(holder, "ALTER DATABASE CURRENT SET READ_WRITE");
                    output.WriteLine($"{name}: db_owner|CONTROL|ALTER|CREATE TABLE|INSERT|SELECT = {rights[0]}; all: {string.Join(", ", all)}; CREATE TABLE {create}; INSERT {insert}; SET READ_WRITE {writable}");
                    if (create == "done" || insert == "done" || (image == "connectguest" && !rights[0].StartsWith("0 | 0 | 0 | 0 | 0", StringComparison.Ordinal)))
                    {
                        problems.Add($"{name}: {rights[0]}, CREATE TABLE {create}, INSERT {insert}");
                    }
                }

                if (image == "guestowner" && modes.Split(' ').Any(m => m != "440"))
                {
                    problems.Add($"{name}: file modes {modes}");
                }

                var removed = await RemoveWhileHeldAsync(holder, agent.Name);
                output.WriteLine($"{name}: branch rm while the login keeps trying: {removed}");
                if (!removed.EndsWith("exit 0", StringComparison.Ordinal))
                {
                    problems.Add($"{name}: branch rm {removed}");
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

    /// <summary><c>branch rm</c> while <paramref name="holder"/> keeps its connection and takes the database again whenever it is put out.</summary>
    private async Task<string> RemoveWhileHeldAsync(SqlConnection holder, string branch)
    {
        var stop = false;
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

                    await AttemptAsync(holder, $"USE [{branch}]");
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                {
                    await Task.Delay(10);
                }
            }
        });
        var removed = World.RunCli("branch", "rm", branch, "--format", "json");
        var first = removed.Exit == 0 ? "" : $"first branch rm exit {removed.Exit}; ";
        if (removed.Exit != 0)
        {
            Assert.Equal("agent-target", branch);
            await using var sa = await SaAsync();
            var tried = 0;
            while (tried++ < 50 && await AttemptAsync(sa, KillAndDrop) != "done")
            {
            }

            removed = World.RunCli("branch", "rm", branch, "--format", "json");
            first += $"killed and dropped after {tried} tries; ";
        }

        Volatile.Write(ref stop, true);
        await keep;
        await holder.DisposeAsync();
        return first + (removed.Exit == 0 ? "exit 0" : $"exit {removed.Exit} {removed.Out.ReplaceLineEndings(" ")}");
    }

    /// <summary>Question c: whatever a <c>db_owner</c> intruder does to the read-only database, the setup refuses and the branch can be removed.</summary>
    [IntegrationFact]
    public async Task ReadOnly_the_branch_can_be_removed_whatever_the_intruder_did()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var problems = new List<string>();
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            foreach (var damage in new[]
            {
                "ALTER DATABASE [agent-target] SET SINGLE_USER WITH ROLLBACK IMMEDIATE", "ALTER DATABASE [agent-target] SET OFFLINE WITH ROLLBACK IMMEDIATE",
                "ALTER DATABASE [agent-target] SET EMERGENCY WITH ROLLBACK IMMEDIATE", "ALTER DATABASE [agent-target] MODIFY NAME = [agent-renamed]",
                "DROP DATABASE [agent-target]",
            })
            {
                var (agent, files) = await DetachedBranchAsync("agent-target", "guestowner");
                await using var sa = await SaAsync();
                var setup = new ReadOnlySetup(this, sa, agent, files);
                await setup.AttachAsync();
                var holder = new SqlConnection(ConnectionString(other, "master"));
                await holder.OpenAsync();
                if (damage.Contains("SINGLE_USER", StringComparison.Ordinal))
                {
                    await AttemptAsync(holder, "USE [agent-target]");
                }

                var did = await AttemptAsync(holder, damage);
                string outcome;
                try
                {
                    await setup.ContinueAsync();
                    outcome = "the setup went through";
                    problems.Add($"{damage}: {outcome}");
                }
                catch (Exception ex) when (ex is RefusedException or EngineSqlException or InvalidOperationException or Xunit.Sdk.XunitException)
                {
                    outcome = ex.Message.ReplaceLineEndings(" ");
                }

                // The product's way out: the session that may hold the single slot leaves for master and drops the database itself.
                var own = await AttemptAsync(sa, "USE master;");
                if (own == "done")
                {
                    own = await AttemptAsync(sa, "IF DB_ID(N'agent-target') IS NOT NULL DROP DATABASE [agent-target];");
                }

                var removed = await RemoveWhileHeldAsync(holder, agent.Name);
                await using var check = await SaAsync();
                var databases = await RowsAsync(check, "SELECT name, state_desc FROM sys.databases WHERE name LIKE N'agent-target%' OR name LIKE N'agent-renamed%'");
                var left = await Kit.InPoolAsync($"ls {string.Join(' ', PathsOf(files))} 2>/dev/null || true");
                output.WriteLine($"{damage}: intruder {did}; setup: {outcome}; drop by the setup session {own}; branch rm {removed}; databases left [{string.Join("; ", databases)}]; files left [{left.ReplaceLineEndings(" ")}]");
                if (!removed.EndsWith("exit 0", StringComparison.Ordinal) || databases.Count > 0 || left.Length > 0)
                {
                    problems.Add($"{damage}: rm {removed}, databases {databases.Count}, files {left}");
                }

                await AttemptAsync(check, "IF DB_ID(N'agent-renamed') IS NOT NULL DROP DATABASE [agent-renamed];");
                await AttemptAsync(sa, "ALTER DATABASE [agent-target] SET MULTI_USER;");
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
            await setup.AttachAsync();
            // As an intruder could: with the broker on, the image's own notification and activation can run.
            await sa.ExecuteAsync("ALTER DATABASE [agent-target] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE;", CancellationToken.None);
            await setup.ContinueAsync();
            await Task.Delay(5000);
            var rows = await FiredAsync(sa, agent.Name);
            output.WriteLine($"rows in the image {asIs}, after the setup {rows.Count}: {string.Join("; ", rows.Skip(asIs))}");
            output.WriteLine("state: " + await StateAsync(sa, agent.Name));
            output.WriteLine("events waiting in the queue: " + await sa.ScalarAsync("SELECT COUNT(*) FROM [agent-target].dbo.EventQueue", CancellationToken.None));
            output.WriteLine("notifications kept: " + await sa.ScalarAsync("SELECT COUNT(*) FROM [agent-target].sys.event_notifications", CancellationToken.None));
            Assert.DoesNotContain(rows.Skip(asIs), r => r.Contains("t_all", StringComparison.Ordinal) || r.Contains("sysadmin=1", StringComparison.Ordinal));
        }
        finally
        {
            await RemoveAsync("agent-target");
            await Kit.DropBranchAsync("noisy-as-is");
        }
    }

    /// <summary>
    /// Question a: a pool where the mode bits do not stop the engine is found with a file of its own, before any database is attached.
    /// </summary>
    [IntegrationFact]
    public async Task ReadOnly_a_pool_that_ignores_mode_bits_is_seen_before_any_attach()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var probe = await Kit.InPoolAsync(
            "mkdir -p /pool/branches; f=/pool/branches/.modeprobe; : > $f && chmod 440 $f && if (echo x >> $f) 2>/dev/null; then echo ignored; else echo honoured; fi; rm -f $f");
        output.WriteLine("probe: " + probe);
        try
        {
            var (agent, files) = await DetachedBranchAsync("agent-target", "plain");
            await using var sa = await SaAsync();
            await ModeAsync("440", PathsOf(files));
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
            var readOnly = Convert.ToBoolean(await sa.ScalarAsync($"SELECT is_read_only FROM sys.databases WHERE name = N'{agent.Name}'", CancellationToken.None), CultureInfo.InvariantCulture);
            output.WriteLine("attached read only: " + readOnly);
            Assert.Equal(probe == "honoured", readOnly);
        }
        finally
        {
            await RemoveAsync("agent-target");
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
            var rows = new Dictionary<string, Dictionary<string, string>>();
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
                        rows[path] = await DatabaseRowAsync(agent.Name);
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
            var differences = rows["today"].Where(e => rows["read only"][e.Key] != e.Value).Select(e => $"{e.Key}: {e.Value} -> {rows["read only"][e.Key]}").ToArray();
            output.WriteLine("end state differs from today's: " + string.Join("; ", differences));
            Assert.Empty(differences);

        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }
}
