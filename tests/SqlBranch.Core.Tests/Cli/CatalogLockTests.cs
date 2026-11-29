using System.Text;
using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

public sealed class CatalogLockTests
{
    private const string First = "shop@20261201T020000000Z";
    private const string Second = "shop@20261202T020000000Z";
    private static readonly string Catalog = CatalogLocks.Catalog("shop");

    private readonly UpgradeWorld _pool = new();
    private readonly AdvancingClock _clock = new();

    public CatalogLockTests()
    {
        _pool.World.Clock = _clock;
        Format2Pool.Apply(_pool.World);
        _pool.AddImage("shop");
        Publish(First);
    }

    private void Publish(string version)
    {
        var first = new ImageVersionRef(First, ".");
        var versions = version == First ? new[] { first } : [first, new ImageVersionRef(version, $"versions/{version}")];
        var catalog = new ImageCatalogFile("shop", version, versions);
        _pool.Images["shop"] = _pool.Images["shop"] with { CatalogBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(catalog.ToJson())) };
    }

    [Fact]
    public void Hold_ends_within_the_retry_and_create_selects_the_new_current_version()
    {
        var connector = _pool.World.Connector;
        connector.HeldLocks.Add(Catalog);
        _clock.OnDelay = () =>
        {
            if (_clock.Elapsed == TimeSpan.FromSeconds(2))
            {
                Publish(Second);
                connector.HeldLocks.Remove(Catalog);
            }
        };
        _pool.FailWrite = script =>
        {
            if (script.Contains("branch.json", StringComparison.Ordinal))
            {
                Assert.Contains(Catalog, connector.HeldLocks);
            }
            return null;
        };

        var run = _pool.Run("branch", "create", "dev9", "--from", "shop", "--format", "json");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal(Second, _pool.RecordOf("dev9").ImageVersion);
        Assert.Contains(_pool.Scripts, script => script.Contains($"versions/{Second}/data/", StringComparison.Ordinal));
        Assert.Equal(8, _clock.Delays.Count);
        Assert.All(_clock.Delays, delay => Assert.Equal(TimeSpan.FromMilliseconds(250), delay));
        Assert.DoesNotContain(Catalog, connector.HeldLocks);
        AssertAllRequestsAreNonWaiting();
    }

    [Fact]
    public void Hold_outlasts_the_retry_and_reset_changes_nothing()
    {
        var connector = _pool.World.Connector;
        _pool.AddBranch("dev1");
        connector.Databases["dev1"] = ["/pool/branches/dev1/data/Shop.mdf"];
        var before = _pool.Records["dev1"];
        connector.HeldLocks.Add(Catalog);

        var run = _pool.Run("branch", "reset", "dev1", "--format", "json");

        Assert.Equal(1, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("catalog_busy", error.GetProperty("code").GetString());
        Assert.Contains("shop", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), _clock.Elapsed);
        Assert.Equal(120, _clock.Delays.Count);
        Assert.Equal(before, _pool.Records["dev1"]);
        Assert.Empty(_pool.Writes);
        Assert.DoesNotContain(connector.Statements, s => s.Contains("DROP DATABASE", StringComparison.Ordinal));
        AssertAllRequestsAreNonWaiting();
    }

    [Fact]
    public void Create_and_reset_use_the_current_base_while_the_writer_reservation_is_held()
    {
        var connector = _pool.World.Connector;
        var reservation = EngineLocks.Image("shop");
        connector.HeldLocks.Add(reservation);
        _pool.FailWrite = script =>
        {
            if (script.Contains("branch.json", StringComparison.Ordinal))
            {
                Assert.Contains(reservation, connector.HeldLocks);
                Assert.Contains(Catalog, connector.HeldLocks);
            }
            return null;
        };

        var create = _pool.Run("branch", "create", "dev1", "--from", "shop");
        Assert.True(create.Exit == 0, create.Out + create.Err);
        var reset = _pool.Run("branch", "reset", "dev1");
        Assert.True(reset.Exit == 0, reset.Out + reset.Err);

        Assert.Equal(First, _pool.RecordOf("dev1").ImageVersion);
        Assert.Equal([Catalog, Catalog], connector.TakenLocks.Where(r => r != EngineLocks.Branch("dev1")));
        Assert.Contains(reservation, connector.HeldLocks);
        Assert.Empty(_clock.Delays);
    }

    [Fact]
    public async Task Exclusive_wait_obeys_its_deadline_and_starts_a_fresh_deadline_per_phase()
    {
        var connector = _pool.World.Connector;
        await using var session = await connector.ConnectAsync(EngineEndpoint.Loopback(14330), UpgradeWorld.Sentinel, CancellationToken.None);
        var locks = new CatalogLocks(_clock);
        var progress = new List<TimeSpan>();
        var callbacks = 0;
        var timeout = TimeSpan.FromMinutes(2);
        var hold = TimeSpan.FromSeconds(90);
        void Report(string line)
        {
            Assert.Contains("shop", line, StringComparison.Ordinal);
            progress.Add(_clock.Elapsed);
        }
        Task<int> PhaseAsync() => locks.WithExclusiveAsync(session, "shop", timeout, Report, _ =>
        {
            callbacks++;
            Assert.Contains(Catalog, connector.HeldLocks);
            return Task.FromResult(callbacks);
        }, CancellationToken.None);

        var start = _clock.Elapsed;
        connector.HeldSharedLocks.Add(Catalog);
        _clock.OnDelay = () =>
        {
            if (_clock.Elapsed - start == hold)
            {
                connector.HeldSharedLocks.Remove(Catalog);
            }
        };
        Assert.Equal(1, await PhaseAsync());
        Assert.DoesNotContain(Catalog, connector.HeldLocks);
        Assert.Equal(hold, _clock.Elapsed);

        _clock.Advance(TimeSpan.FromHours(3));
        start = _clock.Elapsed;
        connector.HeldSharedLocks.Add(Catalog);
        Assert.Equal(2, await PhaseAsync());
        Assert.Equal(start + hold, _clock.Elapsed);

        start = _clock.Elapsed;
        connector.HeldSharedLocks.Add(Catalog);
        _clock.OnDelay = null;
        var error = await Assert.ThrowsAsync<SqlBranchException>(PhaseAsync);
        Assert.Equal(ErrorCodes.CatalogBusy, error.Code);
        Assert.Equal(start + timeout, _clock.Elapsed);
        Assert.Equal(2, callbacks);
        Assert.Equal(
            new[] { TimeSpan.Zero, TimeSpan.FromHours(3) + hold, start }.SelectMany(
                (phase, index) => Enumerable.Range(0, index == 2 ? 4 : 3).Select(i => phase + TimeSpan.FromSeconds(i * 30))),
            progress);
        AssertAllRequestsAreNonWaiting();
    }

    [Fact]
    public async Task Create_arriving_during_exclusive_polling_uses_the_old_current_version()
    {
        var connector = _pool.World.Connector;
        await using var writer = await connector.ConnectAsync(EngineEndpoint.Loopback(14330), UpgradeWorld.Sentinel, CancellationToken.None);
        Assert.True(await EngineLocks.TryTakeAsync(writer, EngineLocks.Image("shop"), CancellationToken.None));
        connector.HeldSharedLocks.Add(Catalog);
        _clock.OnDelay = () =>
        {
            Assert.Equal(TimeSpan.FromMilliseconds(250), _clock.Elapsed);
            var run = _pool.Run("branch", "create", "dev9", "--from", "shop");
            Assert.True(run.Exit == 0, run.Out + run.Err);
            Assert.Equal(First, _pool.RecordOf("dev9").ImageVersion);
            connector.HeldSharedLocks.Remove(Catalog);
        };

        var result = await new CatalogLocks(_clock).WithExclusiveAsync(writer, "shop", TimeSpan.FromMinutes(1), null, _ =>
        {
            Assert.Contains(Catalog, connector.HeldLocks);
            Assert.Equal(First, _pool.RecordOf("dev9").ImageVersion);
            Publish(Second);
            return Task.FromResult(Second);
        }, CancellationToken.None);

        Assert.Equal(Second, result);
        Assert.DoesNotContain(Catalog, connector.HeldLocks);
        Assert.Contains(EngineLocks.Image("shop"), connector.HeldLocks);
        AssertAllRequestsAreNonWaiting();
    }

    [Fact]
    public async Task Exclusive_lock_is_released_even_when_the_callback_fails()
    {
        var connector = _pool.World.Connector;
        await using var session = await connector.ConnectAsync(EngineEndpoint.Loopback(14330), UpgradeWorld.Sentinel, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CatalogLocks(_clock).WithExclusiveAsync<int>(session, "shop", TimeSpan.FromMinutes(1), null,
                _ => throw new InvalidOperationException("rename failed"), CancellationToken.None));

        Assert.Contains(Catalog, connector.ReleasedLocks);
        Assert.DoesNotContain(Catalog, connector.HeldLocks);
    }

    [Theory]
    [InlineData("build", "a build")]
    [InlineData("import", "an import")]
    [InlineData("prune", "a prune")]
    [InlineData("removal", "a removal")]
    [InlineData(null, "another operation")]
    public async Task Busy_removal_names_the_holder_using_probes_only(string? kind, string description)
    {
        var connector = _pool.World.Connector;
        await using var writer = await connector.ConnectAsync(EngineEndpoint.Loopback(14330), UpgradeWorld.Sentinel, CancellationToken.None);
        Assert.True(await EngineLocks.TryTakeAsync(writer, EngineLocks.Image("shop"), CancellationToken.None));
        if (kind is not null)
        {
            await ImageWriterLocks.MarkAsync(writer, "shop", Enum.Parse<ImageWriterKind>(kind, ignoreCase: true), CancellationToken.None);
            Assert.Equal("sqlbranch:image-holder:shop:" + kind, connector.TakenLocks.Last());
            Assert.Equal(EngineLocks.TakeSharedSql, connector.Statements.Last());
        }
        var taken = connector.TakenLocks.ToArray();

        var run = _pool.Run("image", "rm", "shop", "--format", "json");

        Assert.Equal(1, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("catalog_busy", error.GetProperty("code").GetString());
        Assert.Contains($"{description} of 'shop' is running", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(taken, connector.TakenLocks);
        Assert.All(connector.ProbedLocks, marker => Assert.StartsWith("sqlbranch:image-holder:shop:", marker, StringComparison.Ordinal));
        Assert.Equal(kind is null ? 4 : (int)Enum.Parse<ImageWriterKind>(kind, ignoreCase: true) + 1, connector.ProbedLocks.Count);
        Assert.Contains("shop", _pool.Images.Keys);
        Assert.Empty(_pool.Writes);
        AssertAllRequestsAreNonWaiting();
    }

    private void AssertAllRequestsAreNonWaiting() =>
        Assert.All(_pool.World.Connector.Statements.Where(s => s.Contains("sp_getapplock", StringComparison.Ordinal)),
            sql => Assert.Contains("@LockTimeout = 0", sql, StringComparison.Ordinal));
}
