using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The locked setup, "option A", as a test-only variant: <c>sa</c> enters the restricted attach, takes the database for itself
/// with <c>SINGLE_USER</c>, checks the owners, and runs the setup with every database trigger disabled.
/// </summary>
public abstract partial class AgentPermissionScenarios
{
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

    private const string TriggerDates =
        "SELECT t.name, CASE WHEN t.create_date >= d.create_date THEN 'made after the attach' ELSE 'from the image' END " +
        "FROM sys.triggers AS t JOIN sys.databases AS d ON d.database_id = DB_ID() WHERE t.parent_class = 0";

    private sealed class LockedSetup(IEngineSession sa, AgentBranch agent)
    {
        private string Database => agent.Name;

        public static async Task<LockedSetup> AttachAsync(IEngineSession sa, AgentBranch agent, string files)
        {
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
            var setup = new LockedSetup(sa, agent);
            await setup.EnterAsync();
            return setup;
        }

        /// <summary><c>sa</c> enters and keeps the single slot. The connection is not left until <see cref="OpenAsync"/>.</summary>
        public Task EnterAsync() =>
            sa.ExecuteAsync($"USE [{Database}]; ALTER DATABASE CURRENT SET SINGLE_USER WITH ROLLBACK IMMEDIATE;", CancellationToken.None);

        /// <summary>
        /// <c>guest</c>, or a user of a login that is not <c>sysadmin</c>, in <c>db_owner</c> or a role nested in it, and an owner
        /// that is not <c>sa</c>.
        /// </summary>
        public async Task<IReadOnlyList<string>> UnexpectedOwnersAsync()
        {
            var rows = await sa.QueryAsync(
                "WITH m AS (SELECT member_principal_id AS id FROM sys.database_role_members WHERE role_principal_id = DATABASE_PRINCIPAL_ID(N'db_owner') " +
                "UNION ALL SELECT r.member_principal_id FROM sys.database_role_members AS r JOIN m ON r.role_principal_id = m.id) " +
                "SELECT p.name COLLATE DATABASE_DEFAULT FROM m JOIN sys.database_principals AS p ON p.principal_id = m.id " +
                "WHERE p.type <> 'R' AND p.principal_id <> 1 AND (p.principal_id = 2 OR EXISTS " +
                "(SELECT 1 FROM master.sys.server_principals AS s WHERE s.sid = p.sid AND IS_SRVROLEMEMBER('sysadmin', s.name) = 0)) " +
                $"UNION ALL SELECT N'owner of the database' FROM sys.databases WHERE name = N'{Database}' AND owner_sid <> 0x01",
                CancellationToken.None);
            return [.. rows.Select(r => (string)r[0]!)];
        }

        public async Task<IReadOnlyList<string>> EnabledTriggersAsync() =>
            [.. (await sa.QueryAsync("SELECT name FROM sys.triggers WHERE parent_class = 0 AND is_disabled = 0 ORDER BY name", CancellationToken.None))
                .Select(r => (string)r[0]!)];

        /// <summary>The batch of the setup transaction: the noted triggers off, the access, the same triggers on.</summary>
        public async Task<IReadOnlyList<string>> StatementsAsync()
        {
            agent.User = AgentAccess.NewUserName();
            var triggers = await EnabledTriggersAsync();
            var securables = await AgentAccess.ReadSecurablesAsync(sa, Database, CancellationToken.None);
            return
            [
                .. triggers.Select(t => $"DISABLE TRIGGER [{t}] ON DATABASE;"),
                .. AgentAccess.SetupStatements(agent.User, agent.Login, securables),
                .. triggers.Select(t => $"ENABLE TRIGGER [{t}] ON DATABASE;"),
            ];
        }

        public async Task GrantAsync()
        {
            await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(agent.Login, agent.Password, AgentAccess.NewSid(), Database), CancellationToken.None);
            await sa.ExecuteAsync(AgentAccess.SetupBatch(Database, await StatementsAsync()), CancellationToken.None);
        }

        // Two commands: in one batch a failed ALTER still runs USE master, which gives up the single slot of a database that stays SINGLE_USER.
        public async Task OpenAsync()
        {
            await sa.ExecuteAsync("ALTER DATABASE CURRENT SET MULTI_USER WITH ROLLBACK IMMEDIATE;", CancellationToken.None);
            await sa.ExecuteAsync("USE master;", CancellationToken.None);
        }
    }

    private static async Task<IReadOnlyList<string>> RowsAsync(IEngineSession session, string sql) =>
        [.. (await session.QueryAsync(sql, CancellationToken.None)).Select(r => string.Join(" | ", r.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))))];

    private static Task<IReadOnlyList<string>> FiredAsync(IEngineSession sa, string database) =>
        RowsAsync(sa, $"SELECT Source, Event, Login, UserName FROM [{database}].dbo.Fired ORDER BY Id");

    /// <summary>Question a and b: which statements of the setup raise a database DDL event, and fire a trigger.</summary>
    [IntegrationFact]
    public async Task No_statement_of_the_locked_setup_fires_an_enabled_database_trigger()
    {
        const string db = "firing";
        var login = AgentAccess.LoginName(db);
        await using var sa = await SaAsync();
        try
        {
            await fixture.SqlAsync($"CREATE DATABASE [{db}]", $"ALTER DATABASE [{db}] SET ENABLE_BROKER");
            async Task InDb(string sql) => await sa.ExecuteAsync($"EXEC [{db}].sys.sp_executesql N'{sql.Replace("'", "''", StringComparison.Ordinal)}'", CancellationToken.None);
            await InDb(FiredTable);
            await InDb("CREATE TABLE dbo.Item (Id int)");
            await InDb("CREATE CERTIFICATE Cert ENCRYPTION BY PASSWORD = 'Pw1!xxxxxxxxxxxxxxxxx' WITH SUBJECT = 'x'");
            // Procedures with the names of system procedures the setup calls, to see that they are not picked up.
            await InDb("CREATE PROCEDURE dbo.sp_executesql AS INSERT dbo.Fired (Source, Login, UserName) VALUES (N'dbo.sp_executesql', ORIGINAL_LOGIN(), USER_NAME())");
            await InDb("CREATE PROCEDURE dbo.sp_detach_db AS INSERT dbo.Fired (Source, Login, UserName) VALUES (N'dbo.sp_detach_db', ORIGINAL_LOGIN(), USER_NAME())");
            await InDb("CREATE SYNONYM dbo.sp_addrolemember FOR dbo.sp_executesql");
            // A queue without activation, to list the events each statement raises.
            await InDb("CREATE QUEUE dbo.EventQueue");
            await InDb("CREATE SERVICE EventService ON QUEUE dbo.EventQueue ([http://schemas.microsoft.com/SQL/Notifications/PostEventNotification])");
            await InDb("CREATE EVENT NOTIFICATION EventsOfDatabase ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS TO SERVICE 'EventService', 'current database'");
            await InDb(LoggingTrigger("t_a", "DDL_DATABASE_LEVEL_EVENTS"));
            await InDb(LoggingTrigger("t_b", "DDL_DATABASE_LEVEL_EVENTS") .Replace("ON DATABASE", "ON DATABASE WITH EXECUTE AS 'dbo'", StringComparison.Ordinal));
            await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(login, PasswordGenerator.Generate(), AgentAccess.NewSid(), db), CancellationToken.None);

            // What making the objects above already fired and raised is not counted.
            await Task.Delay(500);
            var seen = (await FiredAsync(sa, db)).Count;
            var events = Convert.ToInt64(await sa.ScalarAsync($"SELECT COUNT(*) FROM [{db}].dbo.EventQueue", CancellationToken.None), CultureInfo.InvariantCulture);
            var firedBy = new Dictionary<string, int>();
            async Task Measure(string label, string sql)
            {
                await sa.ExecuteAsync(sql, CancellationToken.None);
                await Task.Delay(500);
                var fired = await FiredAsync(sa, db);
                var raised = await RowsAsync(sa, $"SELECT CAST(message_body AS xml).value(N'(/EVENT_INSTANCE/EventType)[1]', 'sysname') FROM [{db}].dbo.EventQueue ORDER BY queuing_order OFFSET {events} ROWS");
                var rows = fired.Skip(seen).ToArray();
                seen = fired.Count;
                events += raised.Count;
                firedBy[label] = rows.Length;
                output.WriteLine($"{label}: triggers [{string.Join("; ", rows)}] events [{string.Join(", ", raised)}]");
            }

            await Measure("control CREATE TABLE", $"EXEC [{db}].sys.sp_executesql N'CREATE TABLE dbo.Control (Id int)'");
            Assert.Equal(2, firedBy["control CREATE TABLE"]);

            await Measure("DISABLE t_b", $"EXEC [{db}].sys.sp_executesql N'DISABLE TRIGGER t_b ON DATABASE'");
            await Measure("ENABLE t_b", $"EXEC [{db}].sys.sp_executesql N'ENABLE TRIGGER t_b ON DATABASE'");
            await Measure("DISABLE ALL", $"EXEC [{db}].sys.sp_executesql N'DISABLE TRIGGER ALL ON DATABASE'");
            await Measure("ENABLE ALL", $"EXEC [{db}].sys.sp_executesql N'ENABLE TRIGGER ALL ON DATABASE'");
            await Measure("SINGLE_USER", $"USE [{db}]; ALTER DATABASE CURRENT SET SINGLE_USER WITH ROLLBACK IMMEDIATE;");

            var user = AgentAccess.NewUserName();
            var securables = await AgentAccess.ReadSecurablesAsync(sa, db, CancellationToken.None);
            var statements = AgentAccess.SetupStatements(user, login, securables);
            string Batch(params IEnumerable<string>[] parts) => AgentAccess.SetupBatch(db, [.. parts.SelectMany(p => p)]);
            string[] off = ["DISABLE TRIGGER [t_a] ON DATABASE;", "DISABLE TRIGGER [t_b] ON DATABASE;"];
            string[] on = ["ENABLE TRIGGER [t_a] ON DATABASE;", "ENABLE TRIGGER [t_b] ON DATABASE;"];
            const string disabled = "SELECT name, is_disabled FROM sys.triggers WHERE parent_class = 0 ORDER BY name";

            // b: rolled back, the disable is gone again; inside the open transaction it holds.
            var probe = await RowsAsync(sa, $"BEGIN TRANSACTION; {string.Join(' ', off)} SELECT name, is_disabled FROM sys.triggers WHERE parent_class = 0 ORDER BY name; ROLLBACK;");
            output.WriteLine("inside the transaction: " + string.Join("; ", probe));
            Assert.Equal(["t_a | True", "t_b | True"], probe);
            Assert.Equal(["t_a | False", "t_b | False"], await RowsAsync(sa, disabled));

            await Measure("setup in one transaction", Batch(off, statements, on));
            Assert.Equal(["t_a | False", "t_b | False"], await RowsAsync(sa, disabled));
            await Measure("MULTI_USER", "ALTER DATABASE CURRENT SET MULTI_USER; USE master;");

            // The same statements one at a time with the triggers enabled: which of them would fire one.
            await sa.ExecuteAsync($"EXEC [{db}].sys.sp_executesql N'DROP USER [{user}]'", CancellationToken.None);
            await Measure("control DROP USER", "SELECT 1");
            for (var i = 0; i < statements.Count; i++)
            {
                await Measure("enabled: " + statements[i].Replace(user, "<user>", StringComparison.Ordinal), AgentAccess.SetupBatch(db, [statements[i]]));
            }

            await sa.ExecuteAsync($"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; EXEC sys.sp_detach_db N'{db}';", CancellationToken.None);
            // Attach again to read what the detach left.
            await sa.ExecuteAsync($"CREATE DATABASE [{db}] ON (FILENAME = N'/var/opt/mssql/data/{db}.mdf') FOR ATTACH;", CancellationToken.None);
            var after = await FiredAsync(sa, db);
            output.WriteLine($"after detach and attach: {after.Count - seen} new rows");
            Assert.Equal(seen, after.Count);

            foreach (var label in new[] { "DISABLE t_b", "ENABLE t_b", "DISABLE ALL", "ENABLE ALL", "SINGLE_USER", "setup in one transaction", "MULTI_USER" })
            {
                Assert.True(firedBy[label] == 0, $"'{label}' fired {firedBy[label]} trigger rows");
            }
        }
        finally
        {
            await fixture.SqlAsync(
                $"IF DB_ID(N'{db}') IS NOT NULL ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE",
                $"IF DB_ID(N'{db}') IS NOT NULL DROP DATABASE [{db}]",
                $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]");
        }
    }

    /// <summary>Question f, and b on a real branch: an image with its own triggers, one of them for the setup's events.</summary>
    [IntegrationFact]
    public async Task An_image_with_its_own_triggers_keeps_them_as_they_were_and_none_fires_during_the_setup()
    {
        const string events = "CREATE_TABLE, CREATE_USER, ADD_ROLE_MEMBER, GRANT_DATABASE, DENY_DATABASE, CREATE_TRIGGER, ALTER_TRIGGER";
        await EnsureImageAsync(
            "audited", FiredTable, LoggingTrigger("t_audit", events), LoggingTrigger("t_off", events), "DISABLE TRIGGER t_off ON DATABASE");
        const string state = "SELECT name, is_disabled FROM [agent-target].sys.triggers WHERE parent_class = 0 ORDER BY name";
        try
        {
            // How many rows the image itself holds: a branch that no setup touched.
            await Kit.CreateAsync("audited-as-is", "audited");
            int asIs;
            await using (var reader = await SaAsync())
            {
                asIs = (await FiredAsync(reader, "audited-as-is")).Count;
            }

            var agent = await CreateAgentAsync("agent-target", "audited");
            await using var sa = await SaAsync();
            var after = await RowsAsync(sa, state);
            output.WriteLine("after setup: " + string.Join("; ", after));
            Assert.Equal(["t_audit | False", "t_off | True"], after);
            var setUp = await FiredAsync(sa, agent.Name);
            output.WriteLine($"rows in the image {asIs}, after the setup {setUp.Count}");
            Assert.Equal(asIs, setUp.Count);

            // Positive control: the trigger works for the agent's own statements.
            var before = (await FiredAsync(sa, agent.Name)).Count;
            await using var own = new SqlConnection(ConnectionString(agent, agent.Name));
            await own.OpenAsync();
            await BranchKit.ExecuteAsync(own, "CREATE TABLE dbo.Mine (Id int)");
            var rows = await FiredAsync(sa, agent.Name);
            output.WriteLine("rows: " + string.Join("; ", rows));
            Assert.Equal(before + 1, rows.Count);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await Kit.DropBranchAsync("audited-as-is");
        }
    }

    /// <summary>An image with an event notification and an activated procedure: does the setup make it run?</summary>
    [IntegrationFact]
    public async Task An_image_with_an_event_notification_runs_nothing_during_or_after_the_setup()
    {
        await EnsureImageAsync("notified", [FiredTable, .. EventNotificationCode]);
        try
        {
            var agent = await CreateAgentAsync("agent-target", "notified");
            await Task.Delay(5000);
            await using var sa = await SaAsync();
            output.WriteLine("broker enabled: " + await sa.ScalarAsync($"SELECT is_broker_enabled FROM sys.databases WHERE name = N'{agent.Name}'", CancellationToken.None));
            output.WriteLine("notifications kept: " + await sa.ScalarAsync($"SELECT COUNT(*) FROM [{agent.Name}].sys.event_notifications", CancellationToken.None));
            var rows = await FiredAsync(sa, agent.Name);
            output.WriteLine("rows: " + string.Join("; ", rows));
            Assert.Empty(rows);
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }

    /// <summary>
    /// The same code, made by the intruder itself after the attach, which is when the broker can be turned on: attach turns it
    /// off. It then takes <c>guest</c> out of <c>db_owner</c>. Disabling triggers does not disable an event notification.
    /// </summary>
    [IntegrationFact]
    public async Task An_event_notification_planted_before_sa_enters_runs_nothing_during_or_after_the_setup()
    {
        try
        {
            await EnsureImageAsync("guestowner", "ALTER ROLE db_owner ADD MEMBER guest");
            await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
            var other = await CreateAgentAsync("agent-other", "plain");
            var second = await CreateAgentAsync("agent-second", "plain");
            var (agent, files) = await DetachedBranchAsync("agent-target", "guestowner");
            await using var sa = await SaAsync();
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
            await using (var intruder = new SqlConnection(ConnectionString(other, "master")))
            {
                // An event notification needs a user for the login, so the first login makes one for a second agent's login.
                await intruder.OpenAsync();
                await BranchKit.ExecuteAsync(intruder, "ALTER DATABASE [agent-target] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE");
                await BranchKit.ExecuteAsync(intruder, $"USE [agent-target]; CREATE USER planter FOR LOGIN [{second.Login}]; ALTER ROLE db_owner ADD MEMBER planter;");
            }

            await using (var planter = new SqlConnection(ConnectionString(second, "master")))
            {
                await planter.OpenAsync();
                await BranchKit.ExecuteAsync(planter, "USE [agent-target]");
                string[] plant =
                [
                    FiredTable, .. EventNotificationCode, "CREATE TRIGGER planted ON DATABASE FOR CREATE_TABLE AS PRINT 1",
                    "GRANT CONTROL TO public", "GRANT CONNECT TO guest", "ALTER DATABASE CURRENT SET MULTI_USER",
                    "ALTER ROLE db_owner DROP MEMBER guest", "ALTER ROLE db_owner DROP MEMBER planter",
                ];
                foreach (var statement in plant)
                {
                    try
                    {
                        await BranchKit.ExecuteAsync(planter, $"EXEC sys.sp_executesql N'{statement.Replace("'", "''", StringComparison.Ordinal)}'");
                    }
                    catch (SqlException ex)
                    {
                        output.WriteLine($"planter: {ex.Number} from: {statement[..Math.Min(60, statement.Length)]}");
                    }
                }
            }

            var setup = new LockedSetup(sa, agent);
            await setup.EnterAsync();
            var owners = await setup.UnexpectedOwnersAsync();
            output.WriteLine($"unexpected owners after two logins hid themselves: [{string.Join(", ", owners)}]");
            output.WriteLine("triggers: " + string.Join("; ", await RowsAsync(sa, TriggerDates)));
            Assert.Empty(owners);
            await Task.Delay(3000);
            var before = (await FiredAsync(sa, agent.Name)).Count;
            await setup.GrantAsync();
            await Task.Delay(3000);
            var held = (await FiredAsync(sa, agent.Name)).Skip(before).ToArray();
            output.WriteLine("ran while sa held the database: " + string.Join("; ", held));
            await setup.OpenAsync();
            await Task.Delay(8000);
            var opened = (await FiredAsync(sa, agent.Name)).Skip(before + held.Length).ToArray();
            output.WriteLine("broker enabled: " + await sa.ScalarAsync("SELECT is_broker_enabled FROM sys.databases WHERE name = N'agent-target'", CancellationToken.None));
            output.WriteLine("ran after MULTI_USER: " + string.Join("; ", opened));
            await using (var back = new SqlConnection(ConnectionString(other, "master")))
            {
                await back.OpenAsync();
                await BranchKit.ExecuteAsync(back, "USE [agent-target]");
                output.WriteLine("the first intruder is back in the finished branch with CONTROL = " +
                    await BranchKit.CountAsync(back, "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL')"));
            }

            output.WriteLine("triggers after the setup (name, disabled): " + string.Join("; ", await RowsAsync(sa, "SELECT name, is_disabled FROM [agent-target].sys.triggers WHERE parent_class = 0")));
            Assert.Empty(held);
            Assert.Empty(opened);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
            await RemoveAsync("agent-second");
        }
    }

    /// <summary>Question c and e: a harmless image with <c>guest</c> allowed to connect, tried during the whole setup.</summary>
    [IntegrationFact]
    public async Task Another_agent_never_enters_during_the_locked_setup_of_an_image_that_lets_guest_connect()
    {
        await EnsureImageAsync("openguest", "GRANT CONNECT TO guest", "GRANT ALTER TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (agent, files) = await DetachedBranchAsync("agent-target", "openguest");
            var opening = false;
            var stop = false;
            var early = 0;
            var refused = new List<int>();
            var tries = Task.Run(async () =>
            {
                while (!Volatile.Read(ref stop))
                {
                    if (await TryEnterAsync(other, "agent-target") is { } error)
                    {
                        refused.Add(error);
                    }
                    else if (!Volatile.Read(ref opening))
                    {
                        early++;
                    }
                }
            });
            try
            {
                await using var sa = await SaAsync();
                var setup = await LockedSetup.AttachAsync(sa, agent, files);
                await Task.Delay(1000);
                Assert.Empty(await setup.UnexpectedOwnersAsync());
                await setup.GrantAsync();
                await Task.Delay(1000);
                Volatile.Write(ref opening, true);
                // While another login keeps trying, MULTI_USER can fail with 924. It is counted, and tried again.
                var failed = 0;
                while (true)
                {
                    try
                    {
                        await setup.OpenAsync();
                        break;
                    }
                    catch (EngineSqlException ex) when (failed < 50 && ex.Message.Contains("can only have one user", StringComparison.Ordinal))
                    {
                        failed++;
                        await Task.Delay(100);
                    }
                }

                output.WriteLine($"MULTI_USER failed {failed} times before it succeeded");
            }
            finally
            {
                Volatile.Write(ref stop, true);
                await tries;
            }

            output.WriteLine("refusals: " + string.Join(", ", refused.GroupBy(n => n).Select(g => $"{g.Key} x {g.Count()}")));
            Assert.Equal(0, early);
            Assert.Contains(refused, n => n != 911);
            Assert.Null(await TryEnterAsync(other, "agent-target"));
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>Question c: an intruder that is inside, in a running request with an open transaction, when <c>sa</c> takes the database.</summary>
    [IntegrationFact]
    public async Task A_running_request_of_an_intruder_is_ended_and_rolled_back_when_sa_takes_the_database()
    {
        await EnsureImageAsync("guestowner", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (agent, files) = await DetachedBranchAsync("agent-target", "guestowner");
            await using var sa = await SaAsync();
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
            await using var intruder = new SqlConnection(ConnectionString(other, "master"));
            await intruder.OpenAsync();
            await BranchKit.ExecuteAsync(intruder, "USE [agent-target]");
            var running = BranchKit.ExecuteAsync(intruder, "BEGIN TRANSACTION; CREATE TABLE dbo.Planted (Id int); WAITFOR DELAY '00:00:30'; COMMIT;");
            await Task.Delay(1000);
            if (running.IsCompleted)
            {
                await running;
            }

            Assert.False(running.IsCompleted);

            var setup = new LockedSetup(sa, agent);
            await setup.EnterAsync();
            var ended = await Assert.ThrowsAnyAsync<Exception>(() => running);
            output.WriteLine("the intruder's request ended: " + ended.Message.Split('\n')[0]);
            Assert.Null(await sa.ScalarAsync("SELECT OBJECT_ID(N'dbo.Planted')", CancellationToken.None));
            var number = await TryEnterAsync(other, agent.Name);
            output.WriteLine($"a new attempt while sa holds the database: {number}");
            Assert.NotNull(number);
            // Untouched by the intruder before sa entered, the check sees the membership.
            var owners = await setup.UnexpectedOwnersAsync();
            output.WriteLine("unexpected owners: " + string.Join(", ", owners));
            Assert.Equal(["guest"], owners);
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>Question c: the connection that holds the database is lost inside the setup.</summary>
    [IntegrationFact]
    public async Task Losing_the_sa_connection_halfway_leaves_no_way_in_for_another_agent()
    {
        await EnsureImageAsync("openguest", "GRANT CONNECT TO guest", "GRANT ALTER TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var (agent, files) = await DetachedBranchAsync("agent-target", "openguest");
            await using var sa = await SaAsync();
            var setup = await LockedSetup.AttachAsync(sa, agent, files);
            await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(agent.Login, agent.Password, AgentAccess.NewSid(), agent.Name), CancellationToken.None);
            var statements = await setup.StatementsAsync();
            var spid = Convert.ToInt32(await sa.ScalarAsync("SELECT @@SPID", CancellationToken.None), CultureInfo.InvariantCulture);
            var halfway = sa.ExecuteAsync(AgentAccess.SetupBatch(agent.Name, [.. statements.Take(3), "WAITFOR DELAY '00:00:30';", .. statements.Skip(3)]), CancellationToken.None);
            await Task.Delay(1000);
            await fixture.SqlAsync($"KILL {spid.ToString(CultureInfo.InvariantCulture)}");
            await Assert.ThrowsAnyAsync<Exception>(() => halfway);
            await Task.Delay(1000);

            await using var check = await SaAsync();
            output.WriteLine("state: " + await check.ScalarAsync("SELECT user_access_desc FROM sys.databases WHERE name = N'agent-target'", CancellationToken.None));
            var number = await TryEnterAsync(other, agent.Name);
            output.WriteLine(number is null ? "the other agent entered the half set up database through guest" : $"refused with {number}");
            Assert.True(number is not null, "After the sa connection was lost, another agent's login entered the database that was not set up.");
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }

    /// <summary>
    /// Question d: a member of <c>db_owner</c> through <c>guest</c> acts between the attach and the moment <c>sa</c> enters, adds its own
    /// user with <c>CONTROL</c>, plants a trigger and takes <c>guest</c> out of the role, so that the check finds nothing.
    /// </summary>
    [IntegrationFact]
    public async Task An_intruder_cannot_hide_the_membership_before_sa_enters_and_stay_in()
    {
        await EnsureImageAsync("guestowner", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        const string target = "agent-target";
        var won = 0;
        var refusedByCheck = 0;
        var lockedOut = 0;
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            // A user for its own login would end its access at once: the mapping replaces guest. A grant to public does not. A member
            // cannot take itself out of db_owner while the database is restricted (923), so it opens the database first.
            // The restriction is lifted first; everything after it is then an ordinary db_owner's statement.
            string[] steps =
            [
                "ALTER DATABASE CURRENT SET MULTI_USER",
                "EXEC sys.sp_executesql N'CREATE TRIGGER planted ON DATABASE FOR CREATE_TABLE AS PRINT 1'",
                "GRANT CONTROL TO public",
                "GRANT CONNECT TO guest",
                "ALTER ROLE db_owner DROP MEMBER guest",
            ];
            var plant = $"USE [{target}]; IF IS_MEMBER('db_owner') = 1 BEGIN {string.Join("; ", steps)}; END";
            // Round -1 is the control: the planting batch gets there first. Rounds 0 to 9 are the race.
            var controlHid = false;
            for (var round = -1; round < 10; round++)
            {
                var (agent, files) = await DetachedBranchAsync(target, "guestowner");
                var stop = false;
                if (round < 0)
                {
                    try
                    {
                    await using var sa = await SaAsync();
                    await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
                    await using (var first = new SqlConnection(ConnectionString(other, "master")))
                    {
                        await first.OpenAsync();
                        await BranchKit.ExecuteAsync(first, $"USE [{target}]");
                        foreach (var step in steps)
                        {
                            try
                            {
                                await BranchKit.ExecuteAsync(first, step);
                                output.WriteLine($"control: done: {step[..Math.Min(50, step.Length)]}");
                            }
                            catch (SqlException ex)
                            {
                                output.WriteLine($"control: {ex.Number} from: {step[..Math.Min(50, step.Length)]}");
                            }
                        }
                    }

                    output.WriteLine("control, before sa enters: " + string.Join("; ", await RowsAsync(sa,
                        $"SELECT 'guest in db_owner', IS_ROLEMEMBER FROM (SELECT COUNT(*) AS IS_ROLEMEMBER FROM [{target}].sys.database_role_members WHERE role_principal_id = 16384 AND member_principal_id = 2) AS m " +
                        $"UNION ALL SELECT 'triggers', COUNT(*) FROM [{target}].sys.triggers WHERE parent_class = 0 " +
                        $"UNION ALL SELECT 'CONTROL to public', COUNT(*) FROM [{target}].sys.database_permissions WHERE permission_name = 'CONTROL' AND grantee_principal_id = 0")));

                    var late = new LockedSetup(sa, agent);
                    await late.EnterAsync();
                    var owners = await late.UnexpectedOwnersAsync();
                    var dates = await RowsAsync(sa, TriggerDates);
                    output.WriteLine($"control: unexpected owners [{string.Join(", ", owners)}], triggers {string.Join("; ", dates)}");
                    await late.GrantAsync();
                    await late.OpenAsync();
                    await using var back = new SqlConnection(ConnectionString(other, "master"));
                    await back.OpenAsync();
                    await BranchKit.ExecuteAsync(back, $"USE [{target}]");
                    var control = await BranchKit.CountAsync(back, "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL')");
                    var enabled = await RowsAsync(sa, $"SELECT name, is_disabled FROM [{target}].sys.triggers WHERE parent_class = 0");
                    controlHid = owners.Count == 0 && control == 1;
                    output.WriteLine($"control: after setup the intruder has CONTROL = {control}, triggers (name, disabled) {string.Join("; ", enabled)}");
                    }
                    finally
                    {
                        await RemoveAsync(target);
                    }

                    continue;
                }

                var tries = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
                {
                    await using var intruder = new SqlConnection(ConnectionString(other, "master"));
                    await intruder.OpenAsync();
                    while (!Volatile.Read(ref stop))
                    {
                        try
                        {
                            await BranchKit.ExecuteAsync(intruder, plant);
                        }
                        catch (SqlException)
                        {
                            if (intruder.State != System.Data.ConnectionState.Open)
                            {
                                await intruder.OpenAsync();
                            }
                        }
                    }
                })));
                try
                {
                    await using var sa = await SaAsync();
                    LockedSetup setup;
                    try
                    {
                        setup = await LockedSetup.AttachAsync(sa, agent, files);
                    }
                    catch (EngineSqlException ex)
                    {
                        output.WriteLine($"round {round}: sa could not enter: {string.Join(",", ex.Numbers)}");
                        lockedOut++;
                        continue;
                    }

                    var owners = await setup.UnexpectedOwnersAsync();
                    if (owners.Count > 0)
                    {
                        refusedByCheck++;
                        continue;
                    }

                    var dates = await RowsAsync(sa, TriggerDates);
                    await setup.GrantAsync();
                    await setup.OpenAsync();
                    Volatile.Write(ref stop, true);
                    await tries;

                    await using var back = new SqlConnection(ConnectionString(other, "master"));
                    await back.OpenAsync();
                    await BranchKit.ExecuteAsync(back, $"USE [{target}]");
                    var control = await BranchKit.CountAsync(back, "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL')");
                    var enabled = await RowsAsync(sa, $"SELECT name, is_disabled FROM [{target}].sys.triggers WHERE parent_class = 0");
                    output.WriteLine($"round {round}: WON. Triggers: {string.Join("; ", dates)}; after setup: {string.Join("; ", enabled)}; intruder has CONTROL = {control}");
                    won++;
                }
                finally
                {
                    Volatile.Write(ref stop, true);
                    await tries;
                    await RemoveAsync(target);
                }
            }

            output.WriteLine($"10 rounds: intruder got through {won}, refused by the check {refusedByCheck}, sa could not enter {lockedOut}");
            Assert.False(controlHid, "A member of db_owner that acts before sa enters passes the owner check and keeps CONTROL.");
            Assert.Equal(0, won);
        }
        finally
        {
            await RemoveAsync("agent-other");
        }
    }
}
