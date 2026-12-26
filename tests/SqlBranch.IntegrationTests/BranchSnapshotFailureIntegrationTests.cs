using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class BranchSnapshotFailure2022IntegrationTests(SnapshotFixture2022 fixture, ITestOutputHelper output)
    : BranchSnapshotFailureIntegrationTests(fixture, output), IClassFixture<SnapshotFixture2022>;

[Trait("Category", "Integration")]
public sealed class BranchSnapshotFailure2025IntegrationTests(SnapshotFixture2025 fixture, ITestOutputHelper output)
    : BranchSnapshotFailureIntegrationTests(fixture, output), IClassFixture<SnapshotFixture2025>;

/// <summary>
/// A snapshot that is cut off in the middle of its copy (task 2.7). The harness holds the copy at a gate in the engine
/// container, so each test acts while the branch is paused and does not depend on how long a copy takes.
/// </summary>
public abstract class BranchSnapshotFailureIntegrationTests(SnapshotFixture fixture, ITestOutputHelper output)
    : IAsyncLifetime, IAsyncDisposable
{
    private readonly SnapshotKit _kit = new(fixture, output);

    private EngineWorld World => _kit.World;

    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        await _kit.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [IntegrationFact]
    public async Task A_killed_client_leaves_the_branch_writable_at_once_and_a_build_folder()
    {
        var dev = await _kit.BranchAsync();
        var image = _kit.NewImage();
        await using var writer = await _kit.Kit.ConnectAsync(dev);
        using var client = StartGated(dev, image, out var gate, interruptible: false);
        await UntilGateAsync(gate, client);

        var clock = Stopwatch.StartNew();
        client.KillClientOnly();
        await BranchKit.ExecuteAsync(writer, "INSERT dbo.Item (Id, Name) VALUES (101, N'after the kill')").WaitAsync(TimeSpan.FromSeconds(10));
        output.WriteLine($"A row was inserted {clock.Elapsed.TotalSeconds:0.00} s after the kill.");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{clock.Elapsed}");

        Assert.False(_kit.Listed(image));
        await UntilAsync(() =>
        {
            var status = World.RunCli("status", "--format", "json");
            output.WriteLine(status.Out);
            return Task.FromResult(status.Exit == 1 && status.Out.Contains("\"build_folder\"", StringComparison.Ordinal));
        });
        await _kit.AssertUsableAsync(dev);
        await RemoveLeftoversAsync(gate);
    }

    [IntegrationFact]
    public async Task Engine_stop_during_the_copy_needs_no_repair_of_the_branch() =>
        await EngineEndsDuringTheCopyAsync(
            () =>
            {
                var stop = World.RunCli("engine", "stop");
                Assert.True(stop.Exit == 0, stop.Out + stop.Err);
                return Task.CompletedTask;
            },
            checkDatabases: false);

    /// <summary>Also <c>DBCC CHECKDB</c> afterwards: whether databases come back clean after an engine died during a pause.</summary>
    [IntegrationFact]
    public async Task A_killed_engine_during_the_copy_needs_no_repair_of_the_branch() =>
        await EngineEndsDuringTheCopyAsync(
            async () =>
            {
                // Only this world's own engine.
                var kill = await EngineWorld.DockerAsync("kill", World.EngineName);
                Assert.True(kill.ExitCode == 0, kill.StdErr);
            },
            checkDatabases: true);

    [IntegrationFact]
    public async Task Ctrl_C_during_the_copy_cancels_and_leaves_nothing()
    {
        var dev = await _kit.BranchAsync();
        var image = _kit.NewImage();
        using var client = StartGated(dev, image, out var gate, interruptible: true);
        await UntilGateAsync(gate, client);

        client.Interrupt();

        await AssertCancelledAsync(client, dev, image);
    }

    [IntegrationThinFact]
    public async Task Ctrl_C_stops_a_copy_that_is_running()
    {
        if (!EngineWorld.PlainRequested)
        {
            throw new SkipTestException("A thin clone is over at once; the copy that runs long enough is in copy mode.");
        }

        var dev = await _kit.BranchAsync();
        await _kit.SqlAsync("master",
            $"ALTER DATABASE [{dev}] ADD FILE (NAME = N'big', FILENAME = N'/pool/branches/{dev}/data/big.ndf', SIZE = 2000MB)");
        var image = _kit.NewImage();
        using var client = World.StartCliInterruptible("branch", "snapshot", dev, "--as", image, "--format", "json");
        await UntilAsync(async () =>
        {
            Assert.False(client.HasExited, "The command ended before its copy was seen.");
            return await _kit.Kit.InPoolAsync("ls /pool/build/*/big.ndf 2>/dev/null") != string.Empty;
        });

        client.Interrupt();

        await AssertCancelledAsync(client, dev, image);
        Assert.Equal("0", await _kit.Kit.InPoolAsync(
            "n=0; for f in /proc/[0-9]*/cmdline; do case \"$(tr '\\000' ' ' < $f 2>/dev/null)\" in 'cp '*|'timeout '*) n=$((n+1));; esac; done; echo $n"));
    }

    private async Task AssertCancelledAsync(CliProcess client, string dev, string image)
    {
        var ended = await client.WaitAsync(TimeSpan.FromMinutes(3));
        output.WriteLine(ended.Out + ended.Err);
        Assert.Equal(1, ended.Exit);
        Assert.Equal("operation_failed", BranchKit.ErrorCode(ended.Out));
        Assert.Contains("cancelled", BranchKit.ErrorMessage(ended.Out), StringComparison.Ordinal);
        await _kit.AssertUsableAsync(dev);
        Assert.False(_kit.Listed(image));
        _kit.Kit.AssertStatusIsClean();
    }

    private async Task EngineEndsDuringTheCopyAsync(Func<Task> end, bool checkDatabases)
    {
        var dev = await _kit.BranchAsync();
        var other = checkDatabases ? await _kit.BranchAsync() : null;
        await _kit.SqlAsync(dev, "INSERT dbo.Item (Id, Name) VALUES (101, N'durable')");
        var image = _kit.NewImage();
        using var client = StartGated(dev, image, out var gate, interruptible: false);
        await UntilGateAsync(gate, client);

        await end();

        var ended = await client.WaitAsync(TimeSpan.FromMinutes(3));
        output.WriteLine($"The client exited {ended.Exit}: {ended.Out}{ended.Err}");
        Assert.Equal(1, ended.Exit);
        var start = World.RunCli("engine", "start");
        Assert.True(start.Exit == 0, start.Out + start.Err);
        SqlConnection.ClearAllPools();
        await UntilAsync(async () =>
            await _kit.TextAsync("master", $"SELECT state_desc FROM sys.databases WHERE name = N'{dev}'") == "ONLINE");
        Assert.Equal(1, await _kit.CountAsync(dev, "SELECT COUNT(*) FROM dbo.Item WHERE Id = 101"));
        await _kit.AssertUsableAsync(dev);
        Assert.False(_kit.Listed(image));
        if (other is not null)
        {
            var version = await _kit.TextAsync("master", "SELECT CONVERT(nvarchar(50), SERVERPROPERTY('ProductVersion'))");
            output.WriteLine($"Engine {version}, after it was killed during the pause:");
            await _kit.CheckDbAsync(dev);
            await _kit.CheckDbAsync(other);
        }

        await RemoveLeftoversAsync(gate);
    }

    private CliProcess StartGated(string dev, string image, out string gate, bool interruptible)
    {
        gate = $"/tmp/gate-{image}";
        var overrides = new Dictionary<string, string> { ["SQLBRANCH_HARNESS_COPY_GATE"] = gate };
        string[] command = ["branch", "snapshot", dev, "--as", image, "--format", "json"];
        return interruptible ? World.StartCliInterruptible(overrides, command) : World.StartCli(overrides, command);
    }

    private async Task UntilGateAsync(string gate, CliProcess client) =>
        await UntilAsync(async () =>
        {
            Assert.False(client.HasExited, "The command ended before its copy.");
            return await _kit.Kit.InPoolAsync($"ls '{gate}.ready' 2>/dev/null") == gate + ".ready";
        });

    /// <summary>Lets a waiting copy of a dead command go on, and removes the build folder it left in this world's pool.</summary>
    private async Task RemoveLeftoversAsync(string gate)
    {
        await _kit.Kit.InPoolAsync($"touch '{gate}'");
        await UntilAsync(async () => await _kit.Kit.InPoolAsync(
            "n=0; for f in /proc/[0-9]*/cmdline; do case \"$(tr '\\000' ' ' < $f 2>/dev/null)\" in 'cp '*|'timeout '*) n=$((n+1));; esac; done; echo $n") == "0");
        await _kit.Kit.InPoolAsync("rm -rf /pool/build/*");
        _kit.Kit.AssertStatusIsClean();
    }

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < deadline, "The awaited state did not come.");
            await Task.Delay(200);
        }
    }
}
