using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Pools;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class BranchPauseSurvival2022IntegrationTests(PauseFixture2022 fixture, ITestOutputHelper output)
    : BranchPauseSurvivalIntegrationTests(fixture, output), IClassFixture<PauseFixture2022>;

[Trait("Category", "Integration")]
public sealed class BranchPauseSurvival2025IntegrationTests(PauseFixture2025 fixture, ITestOutputHelper output)
    : BranchPauseSurvivalIntegrationTests(fixture, output), IClassFixture<PauseFixture2025>;

/// <summary>
/// A copy on a pool without reflink keeps a database paused for minutes, and tools such as management studios run
/// <c>xp_msver</c> when they connect. The engine must live through that. It has its own engine, because an engine that
/// dies here would take the other tests of a shared one with it.
/// </summary>
/// <remarks>
/// Under x86-64 emulation on a Mac the engine has exited with code 139 in this situation, about 6 to 10 minutes after
/// its start, when it loaded <c>dbghelp.dll</c>. So the pause lasts until the engine is well past that age.
/// Native x86-64 Linux passes. A failure on a Mac with code 139 is that known problem of the emulation.
/// </remarks>
public abstract class BranchPauseSurvivalIntegrationTests(PauseFixture fixture, ITestOutputHelper output)
{
    private static readonly TimeSpan EngineAge = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan ShortestPause = TimeSpan.FromSeconds(220);
    private static readonly TimeSpan BetweenCalls = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PauseLimit = TimeSpan.FromMinutes(20);

    /// <summary>The write waits for the whole pause, so its client must not give up before the pause can end.</summary>
    private static readonly int CommandTimeoutSeconds = (int)PauseLimit.TotalSeconds + 60;

    private EngineWorld World => fixture.World!;

    [IntegrationFact]
    public async Task The_engine_survives_xp_msver_during_a_normal_pause()
    {
        var database = $"survive_{Guid.NewGuid().ToString("N")[..8]}";
        await using var master = await ConnectAsync("master");
        await ExecuteAsync(master, $"CREATE DATABASE [{database}]");
        await ExecuteAsync(master, $"CREATE TABLE [{database}].dbo.t (id int identity PRIMARY KEY)");
        var write = Task.CompletedTask;
        await using var age = new SqlCommand("SELECT DATEDIFF(second, sqlserver_start_time, SYSDATETIME()) FROM sys.dm_os_sys_info", master);
        var left = EngineAge - TimeSpan.FromSeconds(Convert.ToInt32(await age.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        var length = left > ShortestPause ? left : ShortestPause;

        var connector = new SqlClientEngineConnector();
        await using var main = await connector.ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);
        await new BranchPause(connector, TimeProvider.System).RunAsync(main, World.Endpoint, World.Password,
            new PauseRequest(database, Guid.NewGuid().ToString("N")[..8], 0, CloneMode.Copy, PauseLimit),
            new SlowCopy(async () =>
            {
                var clock = Stopwatch.StartNew();
                write = WriteAsync(database);
                while (clock.Elapsed < length)
                {
                    await Task.Delay(BetweenCalls);
                    await using var tool = await ConnectAsync("master");
                    await ExecuteAsync(tool, "EXEC xp_msver");
                    output.WriteLine($"xp_msver answered {clock.Elapsed.TotalSeconds:0} s into the pause");
                }

                Assert.False(write.IsCompleted, $"The database was not paused all along. The write: {write.Status} {write.Exception?.InnerException?.Message}");
                await AssertDbghelpLoadedAsync();
            }), _ => Task.FromResult(false), CancellationToken.None);

        await write.WaitAsync(TimeSpan.FromMinutes(1));
        await WriteAsync(database);
        await using var after = await ConnectAsync("master");
        await ExecuteAsync(after, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE");
        await ExecuteAsync(after, $"DROP DATABASE [{database}]");
    }

    /// <summary>Without that load the pause missed the moment this test is about, and a pass would say nothing.</summary>
    private async Task AssertDbghelpLoadedAsync()
    {
        await using var connection = await ConnectAsync("master");
        await using var command = new SqlCommand("EXEC xp_readerrorlog 0, 1, N'dbghelp'", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "The engine did not load dbghelp.dll before the end of the pause.");
        output.WriteLine($"dbghelp.dll loaded at {reader.GetValue(0)}: {reader.GetValue(2)}");
    }

    private async Task WriteAsync(string database)
    {
        await using var connection = await ConnectAsync(database);
        await ExecuteAsync(connection, "INSERT dbo.t DEFAULT VALUES");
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
            CommandTimeout = CommandTimeoutSeconds,
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        await command.ExecuteNonQueryAsync();
    }

    private sealed class SlowCopy(Func<Task> copy) : IPauseCopy
    {
        public async Task<int> RunAsync(CancellationToken cancellationToken)
        {
            await copy();
            return 0;
        }

        public Task StopAsync() => Task.CompletedTask;
    }
}
