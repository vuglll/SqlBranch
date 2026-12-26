using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The setup of a new agent branch against other logins, lost connections and images that carry their own code, and the
/// removal of a database that someone holds.
/// </summary>
public abstract partial class AgentPermissionScenarios
{
    private const string Target = "agent-target";

    /// <summary>Records who ran it in a table of its database; only a member of <c>db_owner</c> or a module of dbo writes there.</summary>
    private const string FiredTable =
        "CREATE TABLE dbo.Fired (Id int IDENTITY, Source sysname, Event sysname NULL, Login sysname, UserName sysname)";

    private static string LoggingTrigger(string name, string events) =>
        $"CREATE TRIGGER {name} ON DATABASE FOR {events} AS INSERT dbo.Fired (Source, Event, Login, UserName) " +
        $"VALUES (N'{name}', EVENTDATA().value(N'(/EVENT_INSTANCE/EventType)[1]', 'sysname'), ORIGINAL_LOGIN(), USER_NAME())";

    /// <summary>A queue with a procedure that runs as the database owner for every DDL event of the database.</summary>
    private static readonly string[] EventNotificationCode =
    [
        "CREATE PROCEDURE dbo.OnEvent AS BEGIN DECLARE @b varbinary(max); WHILE 1 = 1 BEGIN " +
        "RECEIVE TOP (1) @b = message_body FROM dbo.EventQueue; IF @@ROWCOUNT = 0 BREAK; " +
        "INSERT dbo.Fired (Source, Event, Login, UserName) VALUES (CONCAT(N'activation, sysadmin=', IS_SRVROLEMEMBER('sysadmin')), CAST(@b AS xml).value(N'(/EVENT_INSTANCE/EventType)[1]', 'sysname'), SUSER_SNAME(), USER_NAME()); END END",
        "CREATE QUEUE dbo.EventQueue WITH ACTIVATION (STATUS = ON, PROCEDURE_NAME = dbo.OnEvent, MAX_QUEUE_READERS = 1, EXECUTE AS OWNER)",
        "CREATE SERVICE EventService ON QUEUE dbo.EventQueue ([http://schemas.microsoft.com/SQL/Notifications/PostEventNotification])",
        "CREATE EVENT NOTIFICATION EventsOfDatabase ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS TO SERVICE 'EventService', 'current database'",
    ];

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

    private static readonly string[] Settings =
    [
        "ENABLE_BROKER WITH ROLLBACK IMMEDIATE", "NEW_BROKER WITH ROLLBACK IMMEDIATE", "HONOR_BROKER_PRIORITY ON", "RECOVERY SIMPLE", "AUTO_CLOSE ON",
        "AUTO_SHRINK ON", "PAGE_VERIFY NONE", "ANSI_NULLS ON", "RECURSIVE_TRIGGERS ON", "CURSOR_DEFAULT LOCAL", "AUTO_UPDATE_STATISTICS OFF",
        "PARAMETERIZATION FORCED", "ALLOW_SNAPSHOT_ISOLATION ON", "READ_COMMITTED_SNAPSHOT ON", "DELAYED_DURABILITY = FORCED",
        "TARGET_RECOVERY_TIME = 120 SECONDS", "TRUSTWORTHY ON", "DB_CHAINING ON", "CONTAINMENT = PARTIAL", "ENCRYPTION ON",
        "COMPATIBILITY_LEVEL = 100", "QUERY_STORE = OFF", "DATE_CORRELATION_OPTIMIZATION ON", "ACCELERATED_DATABASE_RECOVERY = ON",
    ];

    /// <summary>Everything of a database that a login could have added to: objects, principals, members, permissions, triggers, notifications.</summary>
    private const string Catalog =
        "SELECT CONCAT(N'object ', s.name, N'.', o.name, N' ', o.type COLLATE DATABASE_DEFAULT) FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id WHERE o.is_ms_shipped = 0 " +
        "UNION ALL SELECT CONCAT(N'principal ', name, N' ', type COLLATE DATABASE_DEFAULT) FROM sys.database_principals WHERE is_fixed_role = 0 AND principal_id > 4 " +
        "UNION ALL SELECT CONCAT(N'member ', USER_NAME(member_principal_id), N' of ', USER_NAME(role_principal_id)) FROM sys.database_role_members " +
        "UNION ALL SELECT CONCAT(N'permission ', state COLLATE DATABASE_DEFAULT, N' ', permission_name COLLATE DATABASE_DEFAULT, N' ', class, N' ', USER_NAME(grantee_principal_id)) FROM sys.database_permissions WHERE class <> 1 OR major_id >= 0 " +
        "UNION ALL SELECT CONCAT(N'trigger ', name, N' ', is_disabled) FROM sys.triggers " +
        "UNION ALL SELECT CONCAT(N'notification ', name) FROM sys.event_notifications";

    private static async Task<IReadOnlyList<string>> RowsAsync(IEngineSession session, string sql) =>
        [.. (await session.QueryAsync(sql, CancellationToken.None)).Select(r => string.Join(" | ", r.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))))];

    private static Task<IReadOnlyList<string>> FiredAsync(IEngineSession sa, string database) =>
        RowsAsync(sa, $"SELECT Source, Event, Login, UserName FROM [{database}].dbo.Fired ORDER BY Id");

    private static async Task<string> AttemptAsync(SqlConnection connection, string sql, bool reopen = true)
    {
        try
        {
            if (reopen && connection.State != System.Data.ConnectionState.Open)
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
        string.Join("; ", await RowsAsync(sa,
            "SELECT state_desc, user_access_desc, is_read_only, recovery_model_desc, is_broker_enabled, page_verify_option_desc, " +
            "compatibility_level, containment, is_trustworthy_on, is_db_chaining_on, SUSER_SNAME(owner_sid), collation_name " +
            $"FROM sys.databases WHERE name = N'{database}'"));

    private async Task<SqlConnection> LoginAsync(AgentBranch agent)
    {
        var connection = new SqlConnection(ConnectionString(agent, "master"));
        await connection.OpenAsync();
        return connection;
    }

    private async Task<long> DatabasesAsync(string name)
    {
        await using var sa = await SaAsync();
        return Convert.ToInt64(await sa.ScalarAsync($"SELECT COUNT(*) FROM sys.databases WHERE name = N'{name}'", CancellationToken.None), CultureInfo.InvariantCulture);
    }

    private async Task<string[]> CatalogAsync(string database, string without)
    {
        await using var sa = await SaAsync();
        await sa.ExecuteAsync($"USE [{database}];", CancellationToken.None);
        var rows = (await RowsAsync(sa, Catalog)).Where(r => !r.Contains(without, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        await sa.ExecuteAsync("USE master;", CancellationToken.None);
        return rows;
    }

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
        string[] own = ["name", "physical_database_name", "database_id", "create_date", "service_broker_guid", "log_reuse_wait", "log_reuse_wait_desc"];
        return Enumerable.Range(0, reader.FieldCount).Where(i => !own.Contains(reader.GetName(i)))
            .ToDictionary(reader.GetName, i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "");
    }

    /// <summary>The setup must refuse for <paramref name="cause"/> and leave no database.</summary>
    private async Task<SqlBranchException> RefusedAsync(AgentBranchSetup setup, AgentBranch agent, params AgentRefusalCause[] cause)
    {
        var failure = await SetupFailureAsync(setup, agent, cause);
        Assert.Equal(0, await DatabasesAsync(agent.Name));
        return failure;
    }

    private async Task<SqlBranchException> SetupFailureAsync(AgentBranchSetup setup, AgentBranch agent, params AgentRefusalCause[] cause)
    {
        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => RunSetupAsync(setup, agent));
        output.WriteLine($"{agent.Manifest.Name}: {failure.Message}");
        Assert.NotNull(failure.Refusal);
        Assert.Contains(failure.Refusal.Cause, cause);
        return failure;
    }

    private static void AssertCleanupNamedLogin(SqlBranchException refusal, params string[] logins)
    {
        var cleanup = refusal.Message.Split("The cleanup failed too: ", 2, StringSplitOptions.None);
        Assert.Equal(2, cleanup.Length);
        Assert.Contains("within 30 seconds and is left.", cleanup[1], StringComparison.Ordinal);
        var named = cleanup[1].Split("Sessions of these logins were in it: ", 2, StringSplitOptions.None);
        Assert.Equal(2, named.Length);
        var reported = named[1].Split(". Stop the program", 2, StringSplitOptions.None)[0];
        Assert.Contains(logins, login => reported.Contains($"'{login}'", StringComparison.Ordinal));
    }

    private AgentDatabaseRemover Remover() => new(new SqlClientEngineConnector(), World.Endpoint, World.Password);

    private Task RemoveDatabaseAsync(AgentBranch agent, TimeSpan? limit = null) => Remover().RemoveAsync(
        agent.Name, BranchDatabases.PrimaryPath(agent.Name, agent.Manifest), new RemovalDeadline(TimeProvider.System, limit ?? RemovalDeadline.Default), CancellationToken.None);

    private Task KillAsync(object? session) => fixture.SqlAsync($"KILL {Convert.ToString(session, CultureInfo.InvariantCulture)}");

    // ---- others while the setup runs ----

    /// <summary>
    /// With a <c>guest</c> that may connect, another login can read the read-only database, but gets in no more from the
    /// moment <c>sa</c> takes it until it is opened.
    /// </summary>
    [IntegrationFact]
    public async Task Another_agent_cannot_enter_a_branch_that_grants_connect_to_guest_while_it_is_set_up()
    {
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (target, _) = await DetachedBranchAsync(Target, "connectguest");
            var held = false;
            var stop = false;
            var entered = 0;
            var refused = new List<int>();
            var tries = Task.Run(async () =>
            {
                while (!Volatile.Read(ref stop))
                {
                    var before = Volatile.Read(ref held);
                    if (await TryEnterAsync(other, Target) is { } error)
                    {
                        refused.Add(error);
                    }
                    else if (before && Volatile.Read(ref held))
                    {
                        entered++;
                    }
                }
            });
            try
            {
                await RunSetupAsync(Setup(async (step, _, _) =>
                {
                    if (step == "take")
                    {
                        Volatile.Write(ref held, true);
                    }

                    if (step is "take" or "options")
                    {
                        await Task.Delay(1000, CancellationToken.None);
                    }

                    if (step == "access")
                    {
                        await Task.Delay(1000, CancellationToken.None);
                        Volatile.Write(ref held, false);
                    }
                }), target);
            }
            finally
            {
                Volatile.Write(ref stop, true);
                await tries;
            }

            output.WriteLine("refusals: " + string.Join(", ", refused.GroupBy(n => n).Select(g => $"{g.Key} x {g.Count()}")));
            Assert.Equal(0, entered);
            Assert.Contains(refused, n => n != 911);
            Assert.Null(await TryEnterAsync(other, Target));
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>A <c>guest</c> in <c>db_owner</c> gets into the read-only database, changes nothing, and no branch comes of it.</summary>
    [IntegrationFact]
    public async Task Another_agent_can_change_nothing_in_a_branch_of_an_image_that_has_guest_in_db_owner()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var second = await CreateAgentAsync("agent-second", "plain");
            var (agent, _) = await DetachedBranchAsync(Target, "guestowner");
            var entered = string.Empty;
            var succeeded = new List<string>();
            var failure = await RefusedAsync(Setup(async (step, _, _) =>
            {
                if (step != "attach")
                {
                    return;
                }

                await using var intruder = await LoginAsync(other);
                entered = await AttemptAsync(intruder, $"USE [{Target}]");
                foreach (var statement in (string[])[$"CREATE USER planter FOR LOGIN [{second.Login}]", .. IntruderSteps])
                {
                    var result = await AttemptAsync(intruder, statement);
                    output.WriteLine($"intruder: {statement[..Math.Min(60, statement.Length)]} -> {result}");
                    if (result == "done")
                    {
                        succeeded.Add(statement);
                    }
                }

                await AttemptAsync(intruder, "USE master");
            }), agent, AgentRefusalCause.ImageAccess, AgentRefusalCause.Interrupted);

            Assert.Equal("done", entered);
            Assert.DoesNotContain(succeeded, s => s.StartsWith("CREATE", StringComparison.Ordinal) || s.StartsWith("GRANT", StringComparison.Ordinal) ||
                s.StartsWith("EXEC", StringComparison.Ordinal) || s.StartsWith("ALTER ROLE", StringComparison.Ordinal) || s.Contains("READ_WRITE", StringComparison.Ordinal));
            Assert.Contains("guest", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    /// <summary>
    /// Two other logins try from before the attach until after <c>MULTI_USER</c>, inside the database and from <c>master</c>
    /// by its name. With <c>guest</c> in <c>db_owner</c> the setup refuses; with a connecting <c>guest</c> it finishes.
    /// </summary>
    [IntegrationFact]
    public async Task Intruders_in_a_loop_from_before_the_attach_change_nothing()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var done = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var outcomes = new List<string>();
        var changed = new List<string>();
        var unexercised = new List<string>();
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

            // The single slot, going offline, renaming and dropping only take the branch away; the removal test covers them.
            string[] inside = [.. IntruderSteps.Where(s => !s.Contains("SINGLE_USER", StringComparison.Ordinal)), "INSERT dbo.Item (Id) VALUES (1)", $"CREATE USER planter FOR LOGIN [{second.Login}]", "ALTER ROLE db_owner ADD MEMBER planter"];
            string[] outside =
            [
                $"ALTER DATABASE [{Target}] SET READ_WRITE WITH ROLLBACK IMMEDIATE", $"ALTER DATABASE [{Target}] SET MULTI_USER WITH ROLLBACK IMMEDIATE",
                $"ALTER DATABASE [{Target}] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE",
            ];
            foreach (var image in new[] { "guestowner", "connectguest" })
            {
                var anyEntry = false;
                for (var round = 0; round < 5; round++)
                {
                    var (agent, _) = await DetachedBranchAsync(Target, image);
                    var stop = false;
                    var entered = 0;
                    var tries = Task.WhenAll(new[] { other, second, other, second }.Select(login => Task.Run(async () =>
                    {
                        await using var intruder = await LoginAsync(login);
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

                            if (await AttemptAsync(intruder, $"USE [{Target}]") != "done")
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
                    SqlBranchException? refusal = null;
                    try
                    {
                        await RunSetupAsync(Setup(async (step, _, _) =>
                        {
                            if (step is "attach" or "access")
                            {
                                await Task.Delay(1000, CancellationToken.None);
                            }
                        }), agent);
                        await Task.Delay(1000, CancellationToken.None);
                    }
                    catch (SqlBranchException ex)
                    {
                        refusal = ex;
                        outcome = "refused: " + ex.Message.ReplaceLineEndings(" ");
                        output.WriteLine($"{image} {round}: {outcome}");
                    }
                    finally
                    {
                        Volatile.Write(ref stop, true);
                        await tries;
                    }

                    anyEntry |= entered > 0;
                    if (image == "guestowner")
                    {
                        var cause = refusal?.Refusal?.Cause;
                        Assert.True(cause is AgentRefusalCause.ImageAccess or AgentRefusalCause.Interrupted,
                            $"{image} round {round}: expected ImageAccess or Interrupted, got {cause}. {outcome}");
                    }

                    if (refusal is null)
                    {
                        var after = await CatalogAsync(Target, agent.User);
                        var difference = after.Except(expected[image]).Concat(expected[image].Except(after)).ToArray();
                        await using var sa = await SaAsync();
                        var rows = Convert.ToInt32(await sa.ScalarAsync($"SELECT COUNT(*) FROM [{Target}].dbo.Item", CancellationToken.None), CultureInfo.InvariantCulture);
                        if (difference.Length > 0 || rows != 0)
                        {
                            changed.Add($"{image} round {round}: {string.Join("; ", difference)}, rows {rows}");
                        }
                    }
                    else if (await DatabasesAsync(Target) != 0)
                    {
                        Assert.Equal("guestowner", image);
                        AssertCleanupNamedLogin(refusal, other.Login, second.Login);

                        await RemoveDatabaseAsync(agent);
                        Assert.Equal(0, await DatabasesAsync(Target));
                    }

                    outcomes.Add($"{image} {round}: {outcome} (entries {entered})");
                    await RemoveAsync(Target);
                }

                if (!anyEntry)
                {
                    unexercised.Add(image);
                }
            }

            output.WriteLine("rounds: " + string.Join(" / ", outcomes));
            output.WriteLine("statements that succeeded: " + string.Join("; ", done.Select(d => $"{d.Key} x {d.Value}")));
            Assert.Empty(changed);
            Assert.All(outcomes.Where(o => o.StartsWith("connectguest", StringComparison.Ordinal)), o => Assert.Contains(": finished", o, StringComparison.Ordinal));
            Assert.DoesNotContain(done.Keys, k => k.Contains(": CREATE", StringComparison.Ordinal) || k.Contains(": GRANT", StringComparison.Ordinal) ||
                k.Contains(": EXEC", StringComparison.Ordinal) || k.Contains(": INSERT", StringComparison.Ordinal) || k.Contains(": ALTER ROLE", StringComparison.Ordinal) ||
                k.Contains("READ_WRITE", StringComparison.Ordinal));
            Assert.True(unexercised.Count == 0,
                $"The intruder entry case was not exercised for {string.Join(", ", unexercised)}: neither '{other.Login}' nor '{second.Login}' entered in any round.");
        }
        finally
        {
            await RemoveAsync(Target);
            await Kit.DropBranchAsync("agent-as-is");
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    /// <summary>A login that only connects as <c>guest</c> can change no setting of the database while it is being set up.</summary>
    [IntegrationFact]
    public async Task A_connecting_guest_changes_no_setting_and_the_branch_is_like_an_ordinary_one()
    {
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            await Kit.CreateAsync("agent-as-is", "connectguest");
            var expected = await DatabaseRowAsync("agent-as-is");
            var (agent, _) = await DetachedBranchAsync(Target, "connectguest");
            var accepted = new List<string>();
            await RunSetupAsync(Setup(async (step, _, _) =>
            {
                if (step != "attach")
                {
                    return;
                }

                await using var intruder = await LoginAsync(other);
                foreach (var setting in Settings)
                {
                    if (await AttemptAsync(intruder, $"ALTER DATABASE [{Target}] SET {setting}") == "done")
                    {
                        accepted.Add(setting);
                    }
                }
            }), agent);

            var after = await DatabaseRowAsync(Target);
            Assert.Empty(accepted);
            Assert.Empty(expected.Where(e => after[e.Key] != e.Value).Select(e => $"{e.Key}: {e.Value} -> {after[e.Key]}"));
        }
        finally
        {
            await RemoveAsync(Target);
            await Kit.DropBranchAsync("agent-as-is");
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>A running request with an open transaction is ended and rolled back when <c>sa</c> takes the database.</summary>
    [IntegrationFact]
    public async Task A_running_request_of_an_intruder_is_ended_when_sa_takes_the_database()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (agent, _) = await DetachedBranchAsync(Target, "guestowner");
            await using var intruder = await LoginAsync(other);
            Task running = Task.CompletedTask;
            var ended = string.Empty;
            await RefusedAsync(Setup(async (step, _, _) =>
            {
                if (step == "attach")
                {
                    await BranchKit.ExecuteAsync(intruder, $"USE [{Target}]");
                    running = BranchKit.ExecuteAsync(intruder, "BEGIN TRANSACTION; WAITFOR DELAY '00:00:30'; COMMIT;");
                    await Task.Delay(1000, CancellationToken.None);
                    Assert.False(running.IsCompleted);
                }

                if (step == "take")
                {
                    ended = (await Assert.ThrowsAnyAsync<Exception>(() => running)).Message.Split('\n')[0];
                    Assert.NotNull(await TryEnterAsync(other, Target));
                }
            }), agent, AgentRefusalCause.ImageAccess);
            output.WriteLine("the intruder's request ended: " + ended);
            Assert.NotEmpty(ended);
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    // ---- lost connections ----

    /// <summary>
    /// The connection that prepares the database is ended at each step while another login keeps trying to get in and to
    /// insert, with <c>INSERT</c> granted to <c>public</c>. No branch is handed out. Only a loss right after the attach may
    /// leave the database, when cleanup names the login that blocked it; it is removed once that login stops. Whoever got in had no more than <c>public</c>.
    /// </summary>
    [IntegrationFact]
    public async Task Losing_the_sa_connection_at_any_step_hands_out_nothing()
    {
        await EnsureImageAsync("publicinsert", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest", "GRANT INSERT ON dbo.Item TO public");
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            (string Image, string Step)[] cases =
            [
                ("publicinsert", "attach"), ("publicinsert", "take"), ("publicinsert", "chmod"), ("publicinsert", "writable"),
                ("publicinsert", "halfway"), ("guestowner", "attach"), ("guestowner", "take"),
            ];
            foreach (var (image, lost) in cases)
            {
                var name = $"{image}, lost at {lost}";
                var (agent, _) = await DetachedBranchAsync(Target, image);
                var spid = 0;
                var killer = Task.CompletedTask;
                var created = new List<string>();
                var stop = false;
                var intruder = Task.Run(async () =>
                {
                    await using var connection = await LoginAsync(other);
                    while (!Volatile.Read(ref stop))
                    {
                        if (await AttemptAsync(connection, $"USE [{Target}]") == "done")
                        {
                            if (await AttemptAsync(connection, "CREATE TABLE dbo.Planted (Id int)") == "done")
                            {
                                created.Add(name);
                            }

                            await AttemptAsync(connection, "INSERT dbo.Item (Id) VALUES (1)");
                            await AttemptAsync(connection, "USE master");
                        }
                    }
                });
                var setup = Setup(
                    async (step, session, cancellationToken) =>
                    {
                        if (step == "attach")
                        {
                            spid = Convert.ToInt32(await session.ScalarAsync("SELECT @@SPID", cancellationToken), CultureInfo.InvariantCulture);
                        }

                        if (image == "guestowner" && step is "attach" or "take")
                        {
                            var modes = await Kit.InPoolAsync($"stat -c %a {string.Join(' ', agent.Paths)}");
                            Assert.All(modes.Split('\n'), m => Assert.Equal("440", m));
                        }

                        if (step == lost)
                        {
                            await KillAsync(spid);
                        }

                        if (lost == "halfway" && step == "options")
                        {
                            killer = Task.Run(async () =>
                            {
                                await Task.Delay(1500, CancellationToken.None);
                                await KillAsync(spid);
                            }, CancellationToken.None);
                        }
                    },
                    lost == "halfway" ? s => [.. s.Take(3), "WAITFOR DELAY '00:00:30';", .. s.Skip(3)] : null,
                    async (script, cancellationToken) =>
                    {
                        var result = await ScriptAsync(script, cancellationToken);
                        if (lost == "chmod" && script.StartsWith("chmod 640", StringComparison.Ordinal))
                        {
                            await KillAsync(spid);
                        }

                        return result;
                    });
                bool databaseLeft;
                try
                {
                    var failure = await SetupFailureAsync(setup, agent, AgentRefusalCause.Interrupted, AgentRefusalCause.ImageAccess);
                    databaseLeft = await DatabasesAsync(Target) != 0;
                    if (databaseLeft)
                    {
                        // Later the database is single-user, and the removal must end whoever holds it.
                        Assert.Equal("attach", lost);
                        AssertCleanupNamedLogin(failure, other.Login);
                    }

                    await killer;
                }
                finally
                {
                    Volatile.Write(ref stop, true);
                    await intruder;
                }

                Assert.Empty(created);
                if (databaseLeft)
                {
                    await RemoveDatabaseAsync(agent);
                    Assert.Equal(0, await DatabasesAsync(Target));
                }

                await RemoveAsync(Target);
            }
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    // ---- images that are refused ----

    [IntegrationFact]
    public async Task The_setup_refuses_every_guest_with_more_than_connect_and_an_owner_like_public()
    {
        (string Image, string Grant, string Named)[] cases =
        [
            ("guestsecurity", "ALTER ROLE db_securityadmin ADD MEMBER guest", "db_securityadmin"),
            ("guestwriter", "ALTER ROLE db_datawriter ADD MEMBER guest", "db_datawriter"),
            ("guestinsert", "GRANT INSERT TO guest", "INSERT"),
            ("guestalter", "GRANT ALTER TO guest", "ALTER"),
            ("publiccontrol", "GRANT CONTROL TO public", "CONTROL"),
            ("publiccreate", "GRANT CREATE TABLE TO public", "CREATE TABLE"),
            ("publicimpersonate", "CREATE USER helper WITHOUT LOGIN; GRANT IMPERSONATE ON USER::helper TO public", "IMPERSONATE"),
            ("nestedowner", "CREATE ROLE r1; ALTER ROLE db_owner ADD MEMBER r1; ALTER ROLE r1 ADD MEMBER guest", "r1"),
        ];
        try
        {
            foreach (var (image, grant, named) in cases)
            {
                await EnsureImageAsync(image, "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest", grant);
                var (agent, _) = await DetachedBranchAsync(Target, image);
                var failure = await RefusedAsync(Setup(), agent, AgentRefusalCause.ImageAccess);
                Assert.Contains(failure.Refusal!.Findings, f => f.Name == named);
                await RemoveAsync(Target);
            }

            await EnsureImageAsync("closed", "CREATE TABLE dbo.Item (Id int NOT NULL)", "DENY CONNECT TO public");
            var (closed, _) = await DetachedBranchAsync(Target, "closed");
            Assert.Contains("CONNECT", (await RefusedAsync(Setup(), closed, AgentRefusalCause.ConnectDenied)).Message, StringComparison.Ordinal);
        }
        finally
        {
            await RemoveAsync(Target);
        }
    }

    /// <summary>An image made from a backup of an agent's branch holds a user of that agent's login, until the login is gone.</summary>
    [IntegrationFact]
    public async Task An_image_made_from_a_live_agents_branch_is_refused_until_that_branch_is_removed()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            await fixture.SqlAsync($"BACKUP DATABASE [agent-other] TO DISK = N'/tmp/fromagent.bak' WITH INIT");
            var bak = await fixture.TakeFromEngineAsync("fromagent.bak");
            var built = World.RunCli("image", "build", "fromagent", "--from-bak", bak, "--format", "json");
            Assert.True(built.Exit == 0, built.Out + built.Err);

            var (agent, _) = await DetachedBranchAsync(Target, "fromagent");
            var failure = await RefusedAsync(Setup(), agent, AgentRefusalCause.ImageAccess);
            var finding = Assert.Single(failure.Refusal!.Findings);
            Assert.Equal((AgentFindingKind.UserOfLogin, other.User, other.Login), (finding.Kind, finding.Name, finding.Login));
            await RemoveAsync(Target);

            await RemoveAsync("agent-other");
            var (again, _) = await DetachedBranchAsync(Target, "fromagent");
            await RunSetupAsync(Setup(), again);
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    // ---- the image's own code ----

    [IntegrationFact]
    public async Task An_image_with_its_own_triggers_keeps_them_as_they_were_and_none_fires_during_the_setup()
    {
        const string events = "CREATE_TABLE, CREATE_USER, ADD_ROLE_MEMBER, GRANT_DATABASE, DENY_DATABASE, CREATE_TRIGGER, ALTER_TRIGGER";
        await EnsureImageAsync(
            "audited", FiredTable, LoggingTrigger("t_audit", events), LoggingTrigger("t_off", events), "DISABLE TRIGGER t_off ON DATABASE",
            "CREATE TRIGGER [a]]b] ON DATABASE FOR CREATE_USER, ADD_ROLE_MEMBER AS ROLLBACK");
        const string state = "SELECT name, is_disabled FROM [agent-target].sys.triggers WHERE parent_class = 0 ORDER BY name";
        try
        {
            // How many rows the image itself holds: a branch that no setup touched.
            await Kit.CreateAsync("agent-as-is", "audited");
            await using var sa = await SaAsync();
            var asIs = (await FiredAsync(sa, "agent-as-is")).Count;

            var agent = await CreateAgentAsync(Target, "audited");
            Assert.Equal(["a]b | False", "t_audit | False", "t_off | True"], (await RowsAsync(sa, state)).Order(StringComparer.Ordinal));
            Assert.Equal(asIs, (await FiredAsync(sa, agent.Name)).Count);

            // Positive control: the trigger works for the agent's own statements.
            await using var own = new SqlConnection(ConnectionString(agent, agent.Name));
            await own.OpenAsync();
            await BranchKit.ExecuteAsync(own, "CREATE TABLE dbo.Mine (Id int)");
            Assert.Equal(asIs + 1, (await FiredAsync(sa, agent.Name)).Count);
        }
        finally
        {
            await RemoveAsync(Target);
            await Kit.DropBranchAsync("agent-as-is");
        }
    }

    /// <summary>
    /// An image with a trigger on every DDL event and an event notification: nothing of it runs as <c>sa</c> or as a
    /// sysadmin, also with the broker turned on right after the attach, when the image's notification can run.
    /// </summary>
    [IntegrationFact]
    public async Task Stored_code_of_the_image_does_not_run_as_sa()
    {
        await EnsureImageAsync("noisy", [FiredTable, LoggingTrigger("t_all", "DDL_DATABASE_LEVEL_EVENTS"), .. EventNotificationCode]);
        try
        {
            await Kit.CreateAsync("agent-as-is", "noisy");
            await using var sa = await SaAsync();
            var asIs = (await FiredAsync(sa, "agent-as-is")).Count;
            foreach (var broker in new[] { false, true })
            {
                var (agent, _) = await DetachedBranchAsync(Target, "noisy");
                await RunSetupAsync(Setup(async (step, _, _) =>
                {
                    if (broker && step == "attach")
                    {
                        await fixture.SqlAsync($"ALTER DATABASE [{Target}] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE");
                    }
                }), agent);
                await Task.Delay(5000, CancellationToken.None);
                var rows = (await FiredAsync(sa, agent.Name)).Skip(asIs).ToArray();
                output.WriteLine($"broker {broker}: rows after the setup: {string.Join("; ", rows)}");
                Assert.DoesNotContain(rows, r => r.Contains("t_all", StringComparison.Ordinal) || r.Contains("sysadmin=1", StringComparison.Ordinal));
                if (!broker)
                {
                    Assert.Empty(rows);
                }

                await RemoveAsync(Target);
            }
        }
        finally
        {
            await RemoveAsync(Target);
            await Kit.DropBranchAsync("agent-as-is");
        }
    }

    /// <summary>
    /// A <c>guest</c> owner cannot plant an event notification or a trigger in the read-only database, nor hide its
    /// membership from the check.
    /// </summary>
    [IntegrationFact]
    public async Task An_intruder_cannot_plant_code_or_hide_the_membership_before_the_check()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var second = await CreateAgentAsync("agent-second", "plain");
            var (agent, _) = await DetachedBranchAsync(Target, "guestowner");
            var planted = new List<string>();
            var failure = await RefusedAsync(Setup(async (step, _, _) =>
            {
                if (step != "attach")
                {
                    return;
                }

                await using var intruder = await LoginAsync(other);
                await AttemptAsync(intruder, $"ALTER DATABASE [{Target}] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE");
                await AttemptAsync(intruder, $"USE [{Target}]");
                string[] plant =
                [
                    "ALTER DATABASE CURRENT SET MULTI_USER", $"CREATE USER planter FOR LOGIN [{second.Login}]", FiredTable, .. EventNotificationCode,
                    "CREATE TRIGGER planted ON DATABASE FOR CREATE_TABLE AS PRINT 1", "GRANT CONTROL TO public", "ALTER ROLE db_owner DROP MEMBER guest",
                ];
                foreach (var statement in plant)
                {
                    if (await AttemptAsync(intruder, $"EXEC sys.sp_executesql N'{statement.Replace("'", "''", StringComparison.Ordinal)}'") == "done")
                    {
                        planted.Add(statement);
                    }
                }

                await AttemptAsync(intruder, "USE master");
            }), agent, AgentRefusalCause.ImageAccess, AgentRefusalCause.Interrupted);
            Assert.DoesNotContain(planted, s => !s.StartsWith("ALTER DATABASE", StringComparison.Ordinal));
            Assert.Contains("guest", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    // ---- removal of a database that someone holds ----

    /// <summary>
    /// A login that reconnects without a pause to a database that is not single-user blocks its removal: it gives up in
    /// time, names the login and leaves everything, and works once the program has stopped.
    /// </summary>
    [IntegrationFact]
    public async Task A_login_that_keeps_reconnecting_blocks_the_removal_until_it_stops()
    {
        await EnsureImageAsync("connectguest", "CREATE TABLE dbo.Item (Id int NOT NULL)", "GRANT CONNECT TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var agent = await CreateAgentAsync(Target, "connectguest");
            var files = await Kit.InPoolAsync($"cd /pool/branches/{Target} && find . -type f | sort");
            await using var holder = await LoginAsync(other);
            var stop = false;
            var keep = KeepEnteringAsync(holder, Target, () => Volatile.Read(ref stop));
            SqlBranchException failure;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await Task.Delay(500);
                watch.Restart();
                failure = await Assert.ThrowsAsync<SqlBranchException>(() => RemoveDatabaseAsync(agent));
                watch.Stop();
            }
            finally
            {
                Volatile.Write(ref stop, true);
                await keep;
            }

            output.WriteLine($"gave up after {watch.ElapsedMilliseconds} ms: {failure.Message}");
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(40));
            Assert.Contains($"'{other.Login}'", failure.Message, StringComparison.Ordinal);
            await using (var sa = await SaAsync())
            {
                Assert.StartsWith("ONLINE | MULTI_USER", await StateAsync(sa, Target), StringComparison.Ordinal);
            }

            Assert.Equal(files, await Kit.InPoolAsync($"cd /pool/branches/{Target} && find . -type f | sort"));

            // The program has stopped, and its connection is closed.
            await holder.CloseAsync();
            await RemoveDatabaseAsync(agent);
            Assert.Equal(0, await DatabasesAsync(Target));
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>A holder, and whatever was done to the database, do not stop its removal.</summary>
    [IntegrationTheory]
    [InlineData("single-user holder")]
    [InlineData("idle connection and open transaction")]
    [InlineData("OFFLINE")]
    [InlineData("EMERGENCY")]
    [InlineData("renamed")]
    [InlineData("dropped")]
    public async Task The_database_is_removed_whatever_was_done_to_it(string damage)
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        const string Renamed = "agent-renamed";
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (agent, files) = await DetachedBranchAsync(Target, "guestowner");
            await fixture.SqlAsync(AgentAccess.AttachStatement(Target, files));
            await using var holder = await LoginAsync(other);
            Assert.Equal("done", await AttemptAsync(holder, $"USE [{Target}]"));
            var stop = false;
            var keep = Task.CompletedTask;
            switch (damage)
            {
                case "single-user holder":
                    // Takes the single slot and takes it again whenever it is ended.
                    Assert.Equal("done", await AttemptAsync(holder, $"ALTER DATABASE [{Target}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE"));
                    keep = KeepEnteringAsync(holder, Target, () => Volatile.Read(ref stop));
                    break;
                case "idle connection and open transaction":
                    Assert.Equal("done", await AttemptAsync(holder, "BEGIN TRANSACTION; INSERT dbo.Item VALUES (1)"));
                    break;
                case "OFFLINE":
                    Assert.Equal("done", await AttemptAsync(holder, $"USE master; ALTER DATABASE [{Target}] SET OFFLINE WITH ROLLBACK IMMEDIATE"));
                    break;
                case "EMERGENCY":
                    Assert.Equal("done", await AttemptAsync(holder, $"USE master; ALTER DATABASE [{Target}] SET EMERGENCY WITH ROLLBACK IMMEDIATE"));
                    await holder.CloseAsync();
                    await holder.OpenAsync();
                    Assert.Equal("done", await AttemptAsync(holder, $"USE [{Target}]"));
                    break;
                case "renamed":
                    await holder.CloseAsync();
                    await fixture.SqlAsync($"ALTER DATABASE [{Target}] MODIFY NAME = [{Renamed}]");
                    await holder.OpenAsync();
                    Assert.Equal("done", await AttemptAsync(holder, $"USE [{Renamed}]"));
                    break;
                default:
                    Assert.Equal("done", await AttemptAsync(holder, $"USE master; DROP DATABASE [{Target}]"));
                    break;
            }

            try
            {
                await using (var sa = await SaAsync())
                {
                    output.WriteLine($"{damage}: {await StateAsync(sa, damage == "renamed" ? Renamed : Target)}");
                }

                await RemoveDatabaseAsync(agent);
            }
            finally
            {
                Volatile.Write(ref stop, true);
                await keep;
            }

            Assert.Equal(0, await DatabasesAsync(Target));
            Assert.Equal(0, await DatabasesAsync(Renamed));
            // The other login's own branch still answers.
            await using var own = new SqlConnection(ConnectionString(other, "agent-other"));
            await own.OpenAsync();
            Assert.Equal(0, await BranchKit.CountAsync(own, "SELECT COUNT(*) FROM dbo.Item"));
        }
        finally
        {
            await fixture.SqlAsync($"IF DB_ID(N'{Renamed}') IS NOT NULL DROP DATABASE [{Renamed}]");
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>
    /// The take is cancelled at its limit on a real engine, and nothing is handed out. Four reconnecting logins with the
    /// owner's rights make the take last about three seconds, and the clock of this test gives it one.
    /// </summary>
    [IntegrationFact]
    public async Task A_take_that_outlasts_its_limit_is_given_up()
    {
        await EnsureImageAsync("guestowner", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (agent, _) = await DetachedBranchAsync(Target, "guestowner");
            var stop = false;
            var keep = Task.CompletedTask;
            var setup = new AgentBranchSetup(new SqlClientEngineConnector(), World.Endpoint, World.Password, ScriptAsync, new ShortTake())
            {
                AfterStep = async (step, _, _) =>
                {
                    if (step == "attach")
                    {
                        keep = Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
                        {
                            await using var intruder = await LoginAsync(other);
                            await KeepEnteringAsync(intruder, Target, () => Volatile.Read(ref stop));
                        }));
                        await Task.Delay(500, CancellationToken.None);
                    }
                },
            };
            SqlBranchException failure;
            try
            {
                failure = await Assert.ThrowsAsync<SqlBranchException>(() => RunSetupAsync(setup, agent));
            }
            finally
            {
                Volatile.Write(ref stop, true);
                await keep;
            }

            output.WriteLine(failure.Message);
            Assert.Contains("could not take the new database for itself", failure.Message, StringComparison.Ordinal);
            Assert.Equal(AgentRefusalCause.Interrupted, failure.Refusal!.Cause);
            // The cleanup may have been blocked by the same logins; now they are gone.
            await RemoveDatabaseAsync(agent);
            Assert.Equal(0, await DatabasesAsync(Target));
        }
        finally
        {
            await RemoveAsync(Target);
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>The system clock, except that a limit of <see cref="AgentBranchSetup.TakeLimit"/> ends after one second.</summary>
    private sealed class ShortTake : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == AgentBranchSetup.TakeLimit ? TimeSpan.FromSeconds(1) : dueTime, period);
    }

    /// <summary>A database that only has a file in the folder stops the removal: nothing is dropped.</summary>
    [IntegrationFact]
    public async Task Another_database_with_a_file_in_the_folder_stops_the_removal()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var agent = await CreateAgentAsync(Target, "plain");
            var extra = $"{BranchPaths.Data(Target)}/stranger.ndf";
            await fixture.SqlAsync("CREATE DATABASE [stranger]", $"ALTER DATABASE [stranger] ADD FILE (NAME = extra, FILENAME = N'{extra}')");

            var failure = await Assert.ThrowsAsync<SqlBranchException>(() => RemoveDatabaseAsync(agent));
            Assert.Contains("'stranger'", failure.Message, StringComparison.Ordinal);
            Assert.Equal(1, await DatabasesAsync(Target));
            Assert.Equal(1, await DatabasesAsync("stranger"));
        }
        finally
        {
            await fixture.SqlAsync("IF DB_ID(N'stranger') IS NOT NULL DROP DATABASE [stranger]");
            await RemoveAsync(Target);
        }
    }

    /// <summary>A large open transaction outlasts the limit, shortened to 500 ms for this test. The next removal works.</summary>
    [IntegrationFact]
    public async Task A_large_rollback_outlasts_the_limit_and_the_next_removal_finishes()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var agent = await CreateAgentAsync(Target, "plain");
            var settings = new SqlConnectionStringBuilder(ConnectionString(agent, Target)) { ConnectRetryCount = 0 };
            await using var own = new SqlConnection(settings.ConnectionString);
            await own.OpenAsync();
            await BranchKit.ExecuteAsync(own,
                "CREATE TABLE dbo.Big (Id int IDENTITY PRIMARY KEY, Filler char(2000) NOT NULL); BEGIN TRANSACTION; " +
                "INSERT dbo.Big (Filler) SELECT TOP (300000) 'x' FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;");

            var failure = await Assert.ThrowsAsync<SqlBranchException>(() => RemoveDatabaseAsync(agent, TimeSpan.FromMilliseconds(500)));
            output.WriteLine(failure.Message);
            // The removal statement's SqlClient error carries the server's rollback message.
            var sqlFailure = Assert.IsType<EngineSqlException>(failure.InnerException);
            Assert.Contains("Nonqualified transactions are being rolled back", sqlFailure.Message, StringComparison.Ordinal);
            Assert.Equal(1, await DatabasesAsync(Target));

            Assert.NotEqual("done", await AttemptAsync(own, "COMMIT;", reopen: false));
            await using (var sa = await SaAsync())
            {
                var rows = Convert.ToInt64(await sa.ScalarAsync($"SELECT COUNT_BIG(*) FROM [{Target}].dbo.Big", CancellationToken.None), CultureInfo.InvariantCulture);
                Assert.Equal(0, rows);
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            await RemoveDatabaseAsync(agent);
            output.WriteLine($"removed after {watch.ElapsedMilliseconds} ms");
            Assert.Equal(0, await DatabasesAsync(Target));
        }
        finally
        {
            await RemoveAsync(Target);
        }
    }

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

    /// <summary>The pool of these tests honours file modes, and the probe says so.</summary>
    [IntegrationFact]
    public async Task The_mode_probe_accepts_the_managed_pool()
    {
        await Kit.InPoolAsync("mkdir -p /pool/branches");
        var probe = await ScriptAsync(AgentBranchSetup.ModeProbeScript("/pool/branches"), CancellationToken.None);
        output.WriteLine(probe.StdOut);
        AgentBranchSetup.RequireModesHonoured(probe);
    }
}
