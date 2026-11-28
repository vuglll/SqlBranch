using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class CatalogLockIntegrationTests(ImageEngineFixture fixture, ITestOutputHelper output) : IClassFixture<ImageEngineFixture>
{
    private const string Image = "lockshop";
    private static readonly string Catalog = CatalogLocks.Catalog(Image);
    private BranchKit Kit => new(fixture, output);
    private EngineWorld World => fixture.World!;

    [IntegrationFact]
    public async Task Create_and_reset_proceed_with_a_shared_catalog_lock_and_writer_reservation_held()
    {
        var version = await EnsureImageAsync();
        const string branch = "lock-shared";
        try
        {
            await using var holder = await ConnectAsync();
            Assert.True(await EngineLocks.TryTakeAsync(holder, EngineLocks.Image(Image), CancellationToken.None));
            Assert.True(await EngineLocks.TryTakeSharedAsync(holder, Catalog, CancellationToken.None));

            var created = await Kit.CreateAsync(branch, Image);
            Assert.Equal(version, created.GetProperty("imageVersion").GetString());
            var reset = World.RunCli("branch", "reset", branch, "--format", "json");
            Assert.True(reset.Exit == 0, reset.Out + reset.Err);
            Assert.Equal(version, BranchKit.Parse(reset.Out).GetProperty("branch").GetProperty("imageVersion").GetString());
        }
        finally
        {
            await Kit.DropBranchAsync(branch);
        }
    }

    [IntegrationFact]
    public async Task Create_retries_a_brief_exclusive_catalog_hold_and_succeeds()
    {
        var version = await EnsureImageAsync();
        const string branch = "lock-brief";
        var clock = new FirstPollClock();
        try
        {
            Task<(int Exit, string Out, string Err, TimeSpan Elapsed)> create;
            await using (var holder = await ConnectAsync())
            {
                Assert.True(await EngineLocks.TryTakeAsync(holder, Catalog, CancellationToken.None));
                create = Task.Run(() => World.RunCliAt(clock, "branch", "create", branch, "--from", Image, "--format", "json"));
                // Release after the first failed SQL lock attempt, even if setup on the client was slow.
                await Task.WhenAny(create, clock.FirstPoll.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            }

            var run = await create;
            Assert.True(run.Exit == 0, run.Out + run.Err);
            Assert.True(clock.FirstPoll.Task.IsCompletedSuccessfully, "Create never met the held catalog lock.");
            Assert.Equal(version, BranchKit.Parse(run.Out).GetProperty("branch").GetProperty("imageVersion").GetString());
        }
        finally
        {
            await Kit.DropBranchAsync(branch);
        }
    }

    [IntegrationFact]
    public async Task Create_exits_catalog_busy_when_an_exclusive_hold_outlasts_the_retry()
    {
        await EnsureImageAsync();
        const string branch = "lock-long";
        try
        {
            await using var holder = await ConnectAsync();
            Assert.True(await EngineLocks.TryTakeAsync(holder, Catalog, CancellationToken.None));

            var run = World.RunCli("branch", "create", branch, "--from", Image, "--format", "json");

            Assert.Equal(1, run.Exit);
            Assert.Equal("catalog_busy", BranchKit.ErrorCode(run.Out));
            Assert.Contains(Image, BranchKit.ErrorMessage(run.Out), StringComparison.Ordinal);
            Assert.True(run.Elapsed >= TimeSpan.FromSeconds(30), $"Returned after {run.Elapsed}.");
            Assert.Equal("", await Kit.InPoolAsync($"test ! -e /pool/branches/{branch} || echo branch-created"));
        }
        finally
        {
            await Kit.DropBranchAsync(branch);
        }
    }

    [IntegrationFact]
    public async Task Export_holds_its_version_through_the_stream_and_releases_it()
    {
        var version = await EnsureImageAsync();
        var resource = CatalogLocks.Export(version);
        var destination = Path.Combine(fixture.ClientFolder, "lockshop.sbimg");
        var pool = await World.FindPoolAsync();
        await using var observer = await ConnectAsync();
        Assert.False(await EngineLocks.IsHeldWithoutTakingAsync(observer, resource, CancellationToken.None));
        var observed = false;
        var exporter = new ImageExporter(World.Runtime, new SqlClientEngineConnector(), World.Redactor, World.EngineName)
        {
            AfterFlushToDisk = () =>
            {
                Assert.True(EngineLocks.IsHeldWithoutTakingAsync(observer, resource, CancellationToken.None).GetAwaiter().GetResult());
                Assert.False(EngineLocks.IsHeldWithoutTakingAsync(observer, Catalog, CancellationToken.None).GetAwaiter().GetResult());
                observed = true;
            },
        };

        await exporter.ExportAsync(pool, Image, destination, force: false, World.Port, CancellationToken.None);

        Assert.True(observed);
        Assert.True(await EngineLocks.TryTakeAsync(observer, resource, CancellationToken.None));
    }

    private async Task<string> EnsureImageAsync()
    {
        var status = World.RunCli("status", "--format", "json");
        Assert.True(status.Exit == 0, status.Out + status.Err);
        if (BranchKit.Parse(status.Out).GetProperty("poolFormat").GetInt32() == 1)
        {
            var upgrade = World.RunCli("pool", "upgrade", "--yes", "--format", "json");
            Assert.True(upgrade.Exit == 0, upgrade.Out + upgrade.Err);
        }

        await Kit.EnsureImageAsync(Image);
        var list = World.RunCli("image", "list", "--format", "json");
        Assert.True(list.Exit == 0, list.Out + list.Err);
        var image = BranchKit.Parse(list.Out).GetProperty("images").EnumerateArray().Single(i => i.GetProperty("name").GetString() == Image);
        return Assert.IsType<string>(image.GetProperty("version").GetString());
    }

    private Task<IEngineSession> ConnectAsync() =>
        new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);

    private sealed class FirstPollClock : TimeProvider
    {
        public TaskCompletionSource FirstPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FirstPoll.TrySetResult();
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }
}
