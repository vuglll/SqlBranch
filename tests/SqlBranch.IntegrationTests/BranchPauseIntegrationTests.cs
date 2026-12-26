using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using SqlBranch.Core;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>One engine of the given SQL Server version for the tests of the pause.</summary>
public abstract class PauseFixture(string engineImage) : IAsyncLifetime
{
    public EngineWorld? World { get; private set; }

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable(IntegrationFactAttribute.EnableVariable) != "1")
        {
            return;
        }

        World = new EngineWorld("4GB");
        World.Environment["SQLBRANCH_ENGINE_IMAGE"] = engineImage;
        var init = World.RunCli("init");
        Assert.True(init.Exit == 0, init.Out + init.Err);
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (World is not null)
        {
            await World.DisposeAsync();
        }
    }
}

public sealed class PauseFixture2022() : PauseFixture(EngineWorld.EngineImage);

public sealed class PauseFixture2025() : PauseFixture("mcr.microsoft.com/mssql/server:2025-latest");

[Trait("Category", "Integration")]
public sealed class BranchPause2022IntegrationTests(PauseFixture2022 fixture, ITestOutputHelper output)
    : BranchPauseIntegrationTests(fixture, output), IClassFixture<PauseFixture2022>;

[Trait("Category", "Integration")]
public sealed class BranchPause2025IntegrationTests(PauseFixture2025 fixture, ITestOutputHelper output)
    : BranchPauseIntegrationTests(fixture, output), IClassFixture<PauseFixture2025>;

/// <summary>
/// The pause of a snapshot (design D2) on a real engine, without the command: tasks 1.5 to 1.7 of
/// <c>add-branch-snapshots</c>. Every database, trigger and pause is made on the test's own engine.
/// </summary>
public abstract class BranchPauseIntegrationTests(PauseFixture fixture, ITestOutputHelper output)
{
    /// <summary>How long a step that has to happen may take before the test gives up; no result is judged by it.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);

    private EngineWorld World => fixture.World!;

    [IntegrationFact]
    public async Task A_copy_under_the_pause_counts_and_leaves_the_database_writable()
    {
        await using var database = await Database.CreateAsync(this);

        var clock = Stopwatch.StartNew();
        await PauseAsync(database, new ActionCopy(async () => Assert.Equal(1, await PausedAsync(database))));

        output.WriteLine($"held after {clock.Elapsed.TotalSeconds:0.00} s");
        Assert.Equal(0, await PausedAsync(database));
        await database.WriteAsync();

        // The lines each snapshot leaves in the engine's error log, as docs/engine.md shows them.
        var lines = (await World.Runtime.ExecAsync(World.EngineName,
            ["sh", "-c", "grep -B1 'sqlbranch pause held' /var/opt/mssql/log/errorlog | tail -2"], CancellationToken.None)).StdOut;
        output.WriteLine(lines);
        Assert.Contains("Error: 50000, Severity: 20, State: 1.", lines, StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task A_pause_that_exists_already_is_left_alone_and_named()
    {
        await using var database = await Database.CreateAsync(this);
        await using var other = await ConnectAsync("master");
        var session = await ScalarAsync(other, "SELECT @@SPID");
        await ExecuteAsync(other, $"ALTER DATABASE [{database.Name}] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY)");
        try
        {
            var clock = Stopwatch.StartNew();
            var error = await PauseFailsAsync(database, new ActionCopy(), TimeSpan.FromMinutes(2));

            output.WriteLine($"refused after {clock.Elapsed.TotalSeconds:0.00} s: {error.Message}");
            Assert.Contains($"already paused by session {session}", error.Message, StringComparison.Ordinal);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The command does not wait for the limit.");
            Assert.Equal(session, await ScalarAsync(other, $"SELECT suspend_session_id FROM sys.dm_server_suspend_status WHERE db_id = DB_ID(N'{database.Name}')"));
        }
        finally
        {
            await ExecuteAsync(other, $"ALTER DATABASE [{database.Name}] SET SUSPEND_FOR_SNAPSHOT_BACKUP = OFF");
        }
    }

    [IntegrationFact]
    public async Task A_pause_ended_and_replaced_by_another_session_discards_the_copy()
    {
        await using var database = await Database.CreateAsync(this);
        await using var other = await ConnectAsync("master");
        var session = await ScalarAsync(other, "SELECT @@SPID");
        try
        {
            var error = await PauseFailsAsync(database, new ActionCopy(async () =>
            {
                await ExecuteAsync(other, $"ALTER DATABASE [{database.Name}] SET SUSPEND_FOR_SNAPSHOT_BACKUP = OFF");
                await ExecuteAsync(other, $"ALTER DATABASE [{database.Name}] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY)");
            }));

            Assert.Contains("was ended by another session", error.Message, StringComparison.Ordinal);
            Assert.Equal(session, await ScalarAsync(other, $"SELECT suspend_session_id FROM sys.dm_server_suspend_status WHERE db_id = DB_ID(N'{database.Name}')"));
        }
        finally
        {
            await ExecuteAsync(other, $"IF EXISTS (SELECT 1 FROM sys.dm_server_suspend_status WHERE db_id = DB_ID(N'{database.Name}') AND suspend_session_id = @@SPID) " +
                $"ALTER DATABASE [{database.Name}] SET SUSPEND_FOR_SNAPSHOT_BACKUP = OFF");
        }
    }

    [IntegrationFact]
    public async Task A_running_backup_refuses_the_pause_and_goes_on()
    {
        await using var database = await Database.CreateAsync(this);
        await using var setup = await ConnectAsync(database.Name);
        await ExecuteAsync(setup, "CREATE TABLE dbo.big (pad char(8000) NOT NULL);");
        await ExecuteAsync(setup, "INSERT dbo.big (pad) SELECT TOP (50000) 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
        await using var backup = await ConnectAsync("master");
        var session = await ScalarAsync(backup, "SELECT @@SPID");
        var running = ExecuteAsync(backup,
            $"BACKUP DATABASE [{database.Name}] TO DISK = N'/var/opt/mssql/data/{database.Name}.bak' WITH COPY_ONLY, INIT, NO_COMPRESSION, MAXTRANSFERSIZE = 65536, BUFFERCOUNT = 1");
        await UntilAsync(async () => await RunningBackupAsync(session) == 1, "the backup to run");

        var error = await PauseFailsAsync(database, new ActionCopy());

        output.WriteLine($"{error.Message}; backup still running: {!running.IsCompleted}");
        Assert.Equal(
            $"SQL Server refused to pause branch {database.Name} (error 5069). A backup or another ALTER DATABASE of it is probably running.",
            error.Message);
        Assert.False(running.IsCompleted, "The backup ended before the pause was refused, so this run proves nothing.");
        await running;
        await World.Runtime.ExecAsync(World.EngineName, ["rm", "-f", $"/var/opt/mssql/data/{database.Name}.bak"], CancellationToken.None);
    }

    [IntegrationFact]
    public async Task A_killed_client_leaves_the_database_writable()
    {
        await using var database = await Database.CreateAsync(this);
        using var client = World.StartCli("pause-probe", database.Name, "120", "600");
        await UntilPausedAsync(database, client);
        var write = database.WriteAsync();
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(write.IsCompleted, "The write waits while the branch is paused.");

        var clock = Stopwatch.StartNew();
        client.KillClientOnly();
        await write.WaitAsync(Patience);

        output.WriteLine($"write finished {clock.Elapsed.TotalSeconds:0.00} s after the client was killed");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
        Assert.Equal(0, await PausedAsync(database));
    }

    [IntegrationFact]
    public async Task A_stopped_client_does_not_keep_the_pause_past_the_limit()
    {
        const int limit = 20;
        await using var database = await Database.CreateAsync(this);
        using var client = World.StartCliStoppable("pause-probe", database.Name, limit.ToString(CultureInfo.InvariantCulture), "600");
        await UntilPausedAsync(database, client);
        var clock = Stopwatch.StartNew();
        client.Signal("STOP");
        try
        {
            var write = database.WriteAsync();
            await write.WaitAsync(Patience);

            output.WriteLine($"SIGSTOP, limit {limit} s: the write finished {clock.Elapsed.TotalSeconds:0.00} s after the pause was seen");
            Assert.True(clock.Elapsed <= TimeSpan.FromSeconds(limit + 10), $"{clock.Elapsed} is more than the limit plus 10 s.");
            Assert.Equal(0, await PausedAsync(database));
        }
        finally
        {
            client.Signal("CONT");
        }

        var ended = await client.WaitAsync(Patience);
        output.WriteLine(ended.Out + ended.Err);
        Assert.Equal(1, ended.Exit);
        Assert.Contains("copy limit", ended.Out, StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task A_trigger_error_with_percent_signs_ends_the_pause()
    {
        await using var database = await Database.CreateAsync(this);
        await using var trigger = await ServerTrigger.CreateAsync(this, database, "RAISERROR(N'100%% bad %%s %%d here', 16, 1)", "ALTER_DATABASE");

        await using var main = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);
        var before = await CountAsync("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = N'sqlbranch'");

        var error = await PauseFailsAsync(database, new ActionCopy());

        output.WriteLine(error.Message);
        Assert.Contains("100% bad %s %d here", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await PausedAsync(database));
        await UntilAsync(
            async () => await CountAsync("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = N'sqlbranch'") == before,
            "the sessions of the attempt to be gone");
        await database.WriteAsync().WaitAsync(Patience);
    }

    [IntegrationFact]
    public async Task A_blocking_trigger_is_ended_by_a_running_client()
    {
        const int limit = 10;
        await using var database = await Database.CreateAsync(this);
        await using var trigger = await ServerTrigger.CreateBlockingAsync(this, database);

        var pause = PauseFailsAsync(database, new ActionCopy(), TimeSpan.FromSeconds(limit));
        await UntilAsync(async () => await PausedAsync(database) == 1, "the pause");
        var clock = Stopwatch.StartNew();
        var session = await PauseSessionAsync(database);
        await database.WriteAsync().WaitAsync(Patience);

        output.WriteLine($"blocking trigger, limit {limit} s, running client: the write finished {clock.Elapsed.TotalSeconds:0.00} s after the pause was seen");
        Assert.True(clock.Elapsed <= TimeSpan.FromSeconds(limit + 15), $"{clock.Elapsed} is more than the limit plus 15 s.");
        var error = await pause.WaitAsync(Patience);
        output.WriteLine(error.Message);
        Assert.Contains("did not end in time", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await PausedAsync(database));
        await UntilGoneAsync(session);
    }

    [IntegrationFact]
    public async Task A_blocking_trigger_is_ended_by_a_stopped_client_that_goes_on()
    {
        const int limit = 10;
        await using var database = await Database.CreateAsync(this);
        await using var trigger = await ServerTrigger.CreateBlockingAsync(this, database);
        using var client = World.StartCliStoppable("pause-probe", database.Name, limit.ToString(CultureInfo.InvariantCulture), "600");
        await UntilPausedAsync(database, client);
        var clock = Stopwatch.StartNew();
        var session = await PauseSessionAsync(database);
        client.Signal("STOP");
        Task write;
        try
        {
            write = database.WriteAsync();
            await Task.Delay(TimeSpan.FromSeconds(limit + 20));
            Assert.False(write.IsCompleted, "Nothing but the client ends this pause.");
            Assert.Equal(1, await PausedAsync(database));

            await trigger.DisableAsync();
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.False(write.IsCompleted, "Disabling the trigger does not free the branch.");
            Assert.Equal(1, await PausedAsync(database));
        }
        finally
        {
            client.Signal("CONT");
        }

        await write.WaitAsync(Patience);
        output.WriteLine($"blocking trigger, client stopped for {limit + 20} s: the write finished {clock.Elapsed.TotalSeconds:0.00} s after the pause was seen");
        var ended = await client.WaitAsync(Patience);
        output.WriteLine(ended.Out + ended.Err);
        Assert.Equal(1, ended.Exit);
        Assert.Contains("did not end in time", ended.Out, StringComparison.Ordinal);
        Assert.Equal(0, await PausedAsync(database));
        await UntilGoneAsync(session);
    }

    [IntegrationFact]
    public async Task Engine_stop_and_start_free_a_branch_a_blocking_trigger_holds_for_a_stopped_client()
    {
        await using var database = await Database.CreateAsync(this);
        await using var trigger = await ServerTrigger.CreateBlockingAsync(this, database);
        using var client = World.StartCliStoppable("pause-probe", database.Name, "10", "600");
        await UntilPausedAsync(database, client);
        client.Signal("STOP");
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Assert.Equal(1, await PausedAsync(database));

            var clock = Stopwatch.StartNew();
            var stop = World.RunCli("engine", "stop");
            Assert.True(stop.Exit == 0, stop.Out + stop.Err);
            var start = World.RunCli("engine", "start");
            Assert.True(start.Exit == 0, start.Out + start.Err);

            output.WriteLine($"engine stop and start took {clock.Elapsed.TotalSeconds:0.0} s (stop {stop.Elapsed.TotalSeconds:0.0} s)");
            SqlConnection.ClearAllPools();
            await UntilAsync(async () => await StateAsync(database) == "ONLINE", "the database to be online");
            Assert.Equal(0, await PausedAsync(database));
            await database.WriteAsync().WaitAsync(Patience);
        }
        finally
        {
            client.KillClientOnly();
        }
    }

    [IntegrationTheory]
    [InlineData("ALTER_DATABASE")]
    [InlineData("DDL_EVENTS")]
    [InlineData("DDL_DATABASE_EVENTS")]
    [InlineData("DDL_SERVER_LEVEL_EVENTS")]
    public async Task An_enabled_server_trigger_is_refused_and_a_disabled_one_is_not(string events)
    {
        await using var database = await Database.CreateAsync(this);
        await using var trigger = await ServerTrigger.CreateAsync(this, database, "PRINT 1", events);
        await using var session = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);

        var error = await Assert.ThrowsAsync<SqlBranchException>(() => PauseTriggers.RefuseAsync(session, database.Name, CancellationToken.None));
        Assert.Equal(ErrorCodes.UnsupportedFeature, error.Code);
        Assert.Contains(trigger.Name, error.Message, StringComparison.Ordinal);

        await session.ExecuteAsync($"DISABLE TRIGGER [{trigger.Name}] ON ALL SERVER", CancellationToken.None);
        await PauseTriggers.RefuseAsync(session, database.Name, CancellationToken.None);
    }

    [IntegrationTheory]
    [InlineData("ALTER_DATABASE", false)]
    [InlineData("ALTER_DATABASE", true)]
    [InlineData("DDL_SERVER_LEVEL_EVENTS", false)]
    [InlineData("DDL_SERVER_LEVEL_EVENTS", true)]
    public async Task An_event_notification_with_its_queue_in_the_branch_is_refused(string events, bool byGuid)
    {
        await using var database = await Database.CreateAsync(this);
        await using var notification = await EventNotification.CreateAsync(this, database, events, byGuid);
        await using var session = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);

        var error = await Assert.ThrowsAsync<SqlBranchException>(() => PauseTriggers.RefuseAsync(session, database.Name, CancellationToken.None));

        output.WriteLine(error.Message);
        Assert.Equal(ErrorCodes.UnsupportedFeature, error.Code);
        Assert.Contains(notification.Name, error.Message, StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task An_event_notification_for_an_unrelated_event_is_allowed()
    {
        await using var database = await Database.CreateAsync(this);
        await using var notification = await EventNotification.CreateAsync(this, database, "CREATE_LOGIN");
        await using var session = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);

        await PauseTriggers.RefuseAsync(session, database.Name, CancellationToken.None);

        await PauseAsync(database, new ActionCopy());
        await database.WriteAsync();
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_event_notification_with_its_queue_elsewhere_is_allowed(bool byGuid)
    {
        await using var database = await Database.CreateAsync(this);
        await using var other = await Database.CreateAsync(this);
        await using var notification = await EventNotification.CreateAsync(this, other, byGuid: byGuid);
        await using var session = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);
        await PauseTriggers.RefuseAsync(session, database.Name, CancellationToken.None);

        await PauseAsync(database, new ActionCopy());

        await database.WriteAsync();
        await UntilAsync(async () => await notification.ReceivedAsync() > 0, "the notification to arrive");
    }

    [IntegrationFact]
    public async Task An_event_notification_to_a_copy_with_the_same_broker_id_is_not_this_databases()
    {
        await using var holder = await Database.CreateAsync(this);
        // The queue and its service come before the copy, so the copy holds them too.
        await using var notification = await EventNotification.CreateAsync(this, holder, byGuid: true);
        await using var copy = new Database(this, $"pause_{Guid.NewGuid().ToString("N")[..8]}");
        await using var master = await ConnectAsync("master");
        var file = $"/var/opt/mssql/data/{copy.Name}";
        await ExecuteAsync(master, $"BACKUP DATABASE [{holder.Name}] TO DISK = N'{file}.bak' WITH INIT");
        await ExecuteAsync(master,
            $"RESTORE DATABASE [{copy.Name}] FROM DISK = N'{file}.bak' WITH MOVE N'{holder.Name}' TO N'{file}.mdf', " +
            $"MOVE N'{holder.Name}_log' TO N'{file}_log.ldf'");
        await ExecuteAsync(master, $"ALTER DATABASE [{copy.Name}] SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE");
        Assert.Equal(2, await CountAsync(
            $"SELECT COUNT(*) FROM sys.databases WHERE service_broker_guid = (SELECT service_broker_guid FROM sys.databases WHERE name = N'{holder.Name}')"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM [{copy.Name}].sys.service_queues WHERE name = N'events'"));
        await using var session = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);

        await Assert.ThrowsAsync<SqlBranchException>(() => PauseTriggers.RefuseAsync(session, holder.Name, CancellationToken.None));
        await PauseTriggers.RefuseAsync(session, copy.Name, CancellationToken.None);
        await PauseAsync(copy, new ActionCopy());

        await copy.WriteAsync().WaitAsync(Patience);
        await UntilAsync(async () => await notification.ReceivedAsync() > 0, "the notification to arrive");
    }

    /// <summary>
    /// The pause connection breaks while the client lives and the trigger holds the pause statement. The engine does not
    /// notice, so the session and its pause stay until the client's <c>KILL</c>.
    /// </summary>
    [IntegrationFact]
    public async Task A_pause_connection_that_breaks_under_a_blocking_trigger_is_followed_by_a_kill()
    {
        await using var database = await Database.CreateAsync(this);
        await using var trigger = await ServerTrigger.CreateBlockingAsync(this, database);
        await using var proxy = new CuttableProxy(World.Port);
        var connector = new ProxiedPauseConnector(proxy.Port);
        var write = Task.CompletedTask;
        var session = default((int Id, string LoginTime));
        var clock = new Stopwatch();
        var copy = new ActionCopy(async () =>
        {
            session = await PauseSessionAsync(database);
            write = database.WriteAsync();
            clock.Start();
            proxy.Cut();
            // The copy would outlast the test's patience: only the broken connection can end this attempt.
            await Task.Delay(TimeSpan.FromMinutes(5));
        });

        await using var main = await connector.ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);
        var error = await Assert.ThrowsAsync<SqlBranchException>(() => new BranchPause(connector, TimeProvider.System)
            .RunAsync(main, World.Endpoint, World.Password,
                new PauseRequest(database.Name, Guid.NewGuid().ToString("N")[..8], 0, CloneMode.Thin, TimeSpan.FromSeconds(60)),
                copy, _ => Task.FromResult(false), CancellationToken.None)).WaitAsync(Patience);

        Assert.Contains("Run the command again.", error.Message, StringComparison.Ordinal);
        await write.WaitAsync(Patience);
        output.WriteLine($"{error.Message} The write finished {clock.Elapsed.TotalSeconds:0.00} s after the cut.");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"{clock.Elapsed}");
        Assert.Equal(0, await PausedAsync(database));
        await UntilGoneAsync(session);
    }

    /// <summary>
    /// What such a notification does when it is created after the check: delivery has to write to the paused database, so
    /// the pause statement does not return and the client has to end its session, as for a blocking trigger.
    /// </summary>
    [IntegrationFact]
    public async Task An_event_notification_queued_in_the_paused_database_blocks_the_pause_until_the_client_ends_it()
    {
        await using var database = await Database.CreateAsync(this);
        await using var notification = await EventNotification.CreateAsync(this, database);

        var error = await PauseFailsAsync(database, new ActionCopy(async () =>
        {
            await using var master = await ConnectAsync("master");
            await using var command = new SqlCommand(
                "SELECT CONCAT(r.command, N' ', r.status, N' ', r.wait_type) FROM sys.dm_exec_requests r " +
                "CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t " +
                "WHERE r.session_id <> @@SPID AND t.text LIKE N'%sqlbranch pause%';", master);
            output.WriteLine($"the pause batch during the copy: {await command.ExecuteScalarAsync()}");
        }), TimeSpan.FromSeconds(10));

        output.WriteLine(error.Message);
        Assert.Contains("did not end in time", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await PausedAsync(database));
        await database.WriteAsync().WaitAsync(Patience);
    }

    private Task PauseAsync(Database database, ActionCopy copy, TimeSpan? limit = null) => RunPauseAsync(database, copy, limit);

    private async Task<SqlBranchException> PauseFailsAsync(Database database, ActionCopy copy, TimeSpan? limit = null) =>
        await Assert.ThrowsAsync<SqlBranchException>(() => RunPauseAsync(database, copy, limit));

    private async Task RunPauseAsync(Database database, ActionCopy copy, TimeSpan? limit)
    {
        var connector = new SqlClientEngineConnector();
        await using var main = await connector.ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);
        await new BranchPause(connector, TimeProvider.System).RunAsync(main, World.Endpoint, World.Password,
            new PauseRequest(database.Name, Guid.NewGuid().ToString("N")[..8], 0, CloneMode.Thin, limit),
            copy, _ => Task.FromResult(false), CancellationToken.None);
    }

    private async Task<SqlConnection> ConnectAsync(string database)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"127.0.0.1,{World.Port.ToString(CultureInfo.InvariantCulture)}",
            InitialCatalog = database,
            UserID = "sa",
            Password = World.Password,
            TrustServerCertificate = true,
            Pooling = false,
            CommandTimeout = 600,
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<string> TextAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    private async Task<int> CountAsync(string sql)
    {
        await using var master = await ConnectAsync("master");
        return await ScalarAsync(master, sql);
    }

    private Task<int> PausedAsync(Database database) =>
        CountAsync($"SELECT COUNT(*) FROM sys.dm_server_suspend_status WHERE db_id = DB_ID(N'{database.Name}')");

    private Task<int> RunningBackupAsync(int session) =>
        CountAsync($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {session} AND command LIKE N'BACKUP%'");

    /// <summary>The session that holds the pause, as session id and login time: SQL Server uses ids again.</summary>
    private async Task<(int Id, string LoginTime)> PauseSessionAsync(Database database)
    {
        await using var master = await ConnectAsync("master");
        await using var command = new SqlCommand(
            "SELECT s.session_id, CONVERT(varchar(27), s.login_time, 121) FROM sys.dm_server_suspend_status p " +
            $"JOIN sys.dm_exec_sessions s ON s.session_id = p.suspend_session_id WHERE p.db_id = DB_ID(N'{database.Name}')", master);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "No session holds the pause.");
        return (Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(1));
    }

    /// <summary>Waits until that session is gone, also as a sleeping one that only holds its connection.</summary>
    private Task UntilGoneAsync((int Id, string LoginTime) session) => UntilAsync(
        async () => await CountAsync(
            $"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = {session.Id} AND CONVERT(varchar(27), login_time, 121) = '{session.LoginTime}'") == 0,
        "the pause session to be gone");

    private async Task<string> StateAsync(Database database)
    {
        try
        {
            await using var master = await ConnectAsync("master");
            await using var command = new SqlCommand($"SELECT state_desc FROM sys.databases WHERE name = N'{database.Name}'", master);
            return (string?)await command.ExecuteScalarAsync() ?? "";
        }
        catch (SqlException)
        {
            return "";
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < Patience, $"Gave up waiting for {what}.");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private async Task UntilPausedAsync(Database database, CliProcess client) => await UntilAsync(async () =>
    {
        if (client.HasExited)
        {
            var ended = await client.WaitAsync(Patience);
            Assert.Fail($"The client ended before the pause: {ended.Exit} {ended.Out}{ended.Err}");
        }

        return await PausedAsync(database) == 1;
    }, "the client to pause the database");

    private sealed class ActionCopy(Func<Task>? during = null) : IPauseCopy
    {
        public async Task<int> RunAsync(CancellationToken cancellationToken)
        {
            if (during is not null)
            {
                await during();
            }

            return 0;
        }

        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>The real connector, with the pause connection alone going through another port.</summary>
    private sealed class ProxiedPauseConnector(int port) : IEngineConnector
    {
        private readonly SqlClientEngineConnector _inner = new();

        public Task<IEngineSession> ConnectAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            _inner.ConnectAsync(endpoint, password, cancellationToken);

        public Task<IEngineSession> ConnectLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
            _inner.ConnectLoginAsync(endpoint, login, password, database, cancellationToken);

        public Task<IEnginePauseSession> ConnectPauseAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            _inner.ConnectPauseAsync(EngineEndpoint.Loopback(port), password, cancellationToken);
    }

    /// <summary>Forwards TCP connections to the engine until it is cut, which closes both ends of each.</summary>
    private sealed class CuttableProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentBag<TcpClient> _sockets = [];
        private readonly Task _accepting;

        public CuttableProxy(int target)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync(target);
        }

        public int Port { get; }

        public void Cut()
        {
            foreach (var socket in _sockets)
            {
                socket.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _accepting;
            Cut();
        }

        private async Task AcceptAsync(int target)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    var engine = new TcpClient();
                    await engine.ConnectAsync(IPAddress.Loopback, target);
                    _sockets.Add(client);
                    _sockets.Add(engine);
                    _ = ForwardAsync(client.GetStream(), engine.GetStream());
                    _ = ForwardAsync(engine.GetStream(), client.GetStream());
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // The listener was stopped.
            }
        }

        private static async Task ForwardAsync(Stream from, Stream to)
        {
            try
            {
                await from.CopyToAsync(to);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The connection was cut.
            }
        }
    }

    /// <summary>A database of the test's own with a table to write to; dropped at the end.</summary>
    private sealed class Database(BranchPauseIntegrationTests tests, string name) : IAsyncDisposable
    {
        public string Name { get; } = name;

        public static async Task<Database> CreateAsync(BranchPauseIntegrationTests tests)
        {
            var database = new Database(tests, "pause_" + DockerHost.NewId());
            await using var master = await tests.ConnectAsync("master");
            await ExecuteAsync(master, $"CREATE DATABASE [{database.Name}]");
            await using var inside = await tests.ConnectAsync(database.Name);
            await ExecuteAsync(inside, "CREATE TABLE dbo.t (id int IDENTITY PRIMARY KEY, at datetime2 NOT NULL DEFAULT sysutcdatetime());");
            await ExecuteAsync(inside, "CREATE TABLE dbo.audit (id int IDENTITY PRIMARY KEY);");
            return database;
        }

        public async Task WriteAsync()
        {
            await using var connection = await tests.ConnectAsync(Name);
            await ExecuteAsync(connection, "INSERT dbo.t DEFAULT VALUES");
        }

        public async ValueTask DisposeAsync()
        {
            SqlConnection.ClearAllPools();
            await using var master = await tests.ConnectAsync("master");
            await ExecuteAsync(master, $"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE");
            await ExecuteAsync(master, $"DROP DATABASE [{Name}]");
        }
    }

    /// <summary>A server event notification for <c>ALTER_DATABASE</c> with its queue in one database of the test.</summary>
    private sealed class EventNotification(BranchPauseIntegrationTests tests, string name, string queueDatabase) : IAsyncDisposable
    {
        public static async Task<EventNotification> CreateAsync(
            BranchPauseIntegrationTests tests, Database queueDatabase, string events = "ALTER_DATABASE", bool byGuid = false)
        {
            var notification = new EventNotification(tests, queueDatabase.Name + "_notify", queueDatabase.Name);
            await using var master = await tests.ConnectAsync("master");
            // Enabling the broker needs the database to itself, so it comes before the connection to it.
            await ExecuteAsync(master, $"ALTER DATABASE [{queueDatabase.Name}] SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE");
            await using var queue = await tests.ConnectAsync(queueDatabase.Name);
            await ExecuteAsync(queue, "CREATE QUEUE dbo.events;");
            await ExecuteAsync(queue, "CREATE SERVICE events_service ON QUEUE dbo.events ([http://schemas.microsoft.com/SQL/Notifications/PostEventNotification]);");
            var broker = byGuid
                ? await TextAsync(master, $"SELECT CONVERT(varchar(36), service_broker_guid) FROM sys.databases WHERE name = N'{queueDatabase.Name}'")
                : "current database";
            await ExecuteAsync(queue, $"CREATE EVENT NOTIFICATION [{notification.Name}] ON SERVER FOR {events} TO SERVICE 'events_service', '{broker}';");
            return notification;
        }

        public string Name { get; } = name;

        public async Task<int> ReceivedAsync()
        {
            await using var queue = await tests.ConnectAsync(queueDatabase);
            return await ScalarAsync(queue, "SELECT COUNT(*) FROM dbo.events");
        }

        public async ValueTask DisposeAsync()
        {
            await using var master = await tests.ConnectAsync("master");
            await ExecuteAsync(master, $"DROP EVENT NOTIFICATION [{Name}] ON SERVER");
        }
    }

    /// <summary>A server trigger that acts on statements about one database of the test; dropped before that database.</summary>
    private sealed class ServerTrigger(BranchPauseIntegrationTests tests, string name) : IAsyncDisposable
    {
        public string Name { get; } = name;

        public static async Task<ServerTrigger> CreateAsync(BranchPauseIntegrationTests tests, Database database, string action, string events)
        {
            var trigger = new ServerTrigger(tests, database.Name + "_trigger");
            await using var master = await tests.ConnectAsync("master");
            await ExecuteAsync(master,
                $"CREATE TRIGGER [{trigger.Name}] ON ALL SERVER FOR {events} AS " +
                $"IF EVENTDATA().value('(/EVENT_INSTANCE/DatabaseName)[1]', 'nvarchar(128)') = N'{database.Name}' {action}");
            return trigger;
        }

        /// <summary>The trigger writes to the database it runs for, which is paused: it waits for itself.</summary>
        public static Task<ServerTrigger> CreateBlockingAsync(BranchPauseIntegrationTests tests, Database database) =>
            CreateAsync(tests, database, $"INSERT [{database.Name}].dbo.audit DEFAULT VALUES", "ALTER_DATABASE");

        public async Task DisableAsync()
        {
            await using var master = await tests.ConnectAsync("master");
            await ExecuteAsync(master, $"DISABLE TRIGGER [{Name}] ON ALL SERVER");
        }

        public async ValueTask DisposeAsync()
        {
            SqlConnection.ClearAllPools();
            await using var master = await tests.ConnectAsync("master");
            await ExecuteAsync(master, $"DROP TRIGGER [{Name}] ON ALL SERVER");
        }
    }
}
