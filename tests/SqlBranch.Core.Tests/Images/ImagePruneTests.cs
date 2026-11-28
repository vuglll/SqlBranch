using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>F4 task 8.1: retention, the pin table, adoption, the skips and the batched reads of <c>image prune</c>.</summary>
public sealed class ImagePruneTests
{
    private static string Shop(string stamp) => PruneWorld.Id("shop", stamp);

    private static string Crm(string stamp) => PruneWorld.Id("crm", stamp);

    private static PruneWorld ShopWithFour()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Fourth), [Shop(PruneWorld.First), Shop(PruneWorld.Second), Shop(PruneWorld.Third), Shop(PruneWorld.Fourth)]);
        return world;
    }

    [Fact]
    public void Referenced_versions_beyond_retention()
    {
        var world = ShopWithFour();
        world.AddImage("crm", Crm(PruneWorld.First), [Crm(PruneWorld.First)]);
        world.Pool.AddBranch("dev1", "shop");
        world.Pool.SetBase("dev1", Shop(PruneWorld.First), true);

        var run = world.Prune("2");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.Second)], run.Removed);
        Assert.Empty(run.Skipped);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Third), Shop(PruneWorld.Fourth)], world.ListedVersions("shop"));
        Assert.Equal(Shop(PruneWorld.Fourth), world.CatalogOf("shop").Current);
        Assert.Equal([Crm(PruneWorld.First)], world.ListedVersions("crm"));
        Assert.DoesNotContain(world.VersionFolders, v => v.Id == Shop(PruneWorld.Second));
        Assert.Contains(world.VersionFolders, v => v.Id == Shop(PruneWorld.Third));

        var again = world.Prune("2");

        Assert.True(again.Exit == 0, again.Out + again.Err);
        Assert.Empty(again.Removed);
    }

    [Fact]
    public void Pin_table_keeps_known_bases_only()
    {
        var world = ShopWithFour();
        world.Pool.AddBranch("known", "shop");
        world.Pool.SetBase("known", Shop(PruneWorld.Second), true);
        world.Pool.AddBranch("removed-before-upgrade", "shop");
        world.Pool.SetBase("removed-before-upgrade", null, true);
        world.Pool.AddBranch("unknown", "shop");
        world.Pool.SetBase("unknown", null, false);
        world.Pool.AddBranch("elsewhere", "crm");
        world.Pool.SetBase("elsewhere", Shop(PruneWorld.Third), true);

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        // A record pins a version of the image it names, not of another one that happens to share an ID.
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Third)], run.Removed);
        Assert.Equal([Shop(PruneWorld.Second), Shop(PruneWorld.Fourth)], world.ListedVersions("shop"));
    }

    [Fact]
    public void Branch_record_written_by_an_older_client()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.AddBranch("dev8", "shop", new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Empty(run.Removed);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        var record = world.Pool.RecordOf("dev8");
        Assert.Equal(Shop(PruneWorld.First), record.ImageVersion);
        Assert.True(record.BaseKnown);
    }

    [Fact]
    public void Legacy_record_older_than_the_first_version_keeps_nothing()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.AddBranch("old1", "shop", DateTimeOffset.UnixEpoch);

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        var record = world.Pool.RecordOf("old1");
        Assert.False(record.BaseKnown);
        Assert.Null(record.ImageVersion);
    }

    [Fact]
    public void Nightly_build_running_during_prune()
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.Second), [Crm(PruneWorld.First), Crm(PruneWorld.Second)]);
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.World.Connector.HeldLocks.Add(EngineLocks.Image("shop"));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Crm(PruneWorld.First)], run.Removed);
        Assert.Equal([("shop", (string?)null, "image_busy")], run.Skipped);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.DoesNotContain(world.Deletes, d => d.Script.Contains("/pool/images/shop/", StringComparison.Ordinal));
    }

    [Fact]
    public void Reset_running_during_prune()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.World.Connector.HeldSharedLocks.Add(CatalogLocks.Catalog("shop"));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Empty(run.Removed);
        Assert.Equal([("shop", (string?)null, "catalog_busy")], run.Skipped);
        Assert.Empty(world.Deletes);
        Assert.Equal(0, world.CatalogWrites("shop"));

        world.World.Connector.HeldSharedLocks.Clear();
        var after = world.Prune();

        Assert.True(after.Exit == 0, after.Out + after.Err);
        Assert.Equal([Shop(PruneWorld.First)], after.Removed);
    }

    [Fact]
    public void Unreadable_catalog_during_prune()
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.Second), [Crm(PruneWorld.First), Crm(PruneWorld.Second)]);
        world.Pool.Images["crm"] = world.Pool.Images["crm"] with { CatalogBase64 = Convert.ToBase64String("{"u8) };

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Contains(("crm", (string?)null, "catalog_unreadable"), run.Skipped);
        Assert.Empty(run.Removed);
        Assert.Empty(world.Deletes);
        Assert.Empty(world.Pool.Writes);
    }

    [Fact]
    public void Unknown_reference()
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.Second), [Crm(PruneWorld.First), Crm(PruneWorld.Second)]);
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.Records["x1"] = "{ not json";

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("branch 'x1'", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("sqlbranch branch rm x1", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(run.Removed);
        Assert.Equal([Crm(PruneWorld.First), Crm(PruneWorld.Second)], world.ListedVersions("crm"));
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.Empty(world.Deletes);
        Assert.Empty(world.Pool.Writes);
        Assert.Equal(0, world.BranchReads);
    }

    [Fact]
    public void A_record_without_an_image_name_is_unreadable_too()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.AddBranch("x2", "../crm");

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Contains("sqlbranch branch rm x2", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(run.Removed);
    }

    [Fact]
    public void A_batch_that_dropped_a_record_stops_the_run()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.AddBranch("dev1", "shop");
        world.Pool.SetBase("dev1", Shop(PruneWorld.Second), true);
        world.BranchCountOverride = 2;

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Empty(run.Removed);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.Empty(world.Deletes);
    }

    [Fact]
    public void Branch_record_becomes_unreadable_during_prune()
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.Second), [Crm(PruneWorld.First), Crm(PruneWorld.Second)]);
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.AddBranch("x1", "crm");
        world.Pool.SetBase("x1", Crm(PruneWorld.Second), true);
        // Read 0 is crm's hold, read 1 is shop's: the record breaks between them.
        world.BeforeBranchRead = read =>
        {
            if (read == 1)
            {
                world.Pool.Records["x1"] = "{ not json";
            }
        };

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("sqlbranch branch rm x1", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal([Crm(PruneWorld.First)], run.Removed);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.DoesNotContain(world.Deletes, d => d.Script.Contains("/pool/images/shop/", StringComparison.Ordinal));
        Assert.Equal(2, world.BranchReads);
    }

    [Fact]
    public void Prune_adopts_a_legacy_name()
    {
        var world = new PruneWorld();
        world.Pool.AddImage("crm");
        world.Pool.AddBranch("c1", "crm", new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero));
        world.World.Clock = new PruneWorld.FixedClock(new DateTimeOffset(2026, 12, 2, 2, 0, 0, TimeSpan.Zero));
        const string adopted = "crm@20261202T020000000Z";

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Empty(run.Removed);
        Assert.Empty(run.Skipped);
        var versions = JsonDocument.Parse(world.Run("image", "list", "--versions", "--format", "json").Out).RootElement.GetProperty("versions").EnumerateArray().ToList();
        Assert.Equal(adopted, Assert.Single(versions).GetProperty("version").GetString());
        var branches = JsonDocument.Parse(world.Run("branch", "list", "--format", "json").Out).RootElement.GetProperty("branches").EnumerateArray().ToList();
        Assert.Equal(adopted, Assert.Single(branches).GetProperty("imageVersion").GetString());
        Assert.Equal(adopted, world.Pool.RecordOf("c1").ImageVersion);
    }

    [Fact]
    public void Prune_meets_a_busy_legacy_image()
    {
        var world = new PruneWorld();
        world.Pool.AddImage("crm");
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.World.Connector.HeldLocks.Add(EngineLocks.Image("crm"));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        Assert.Equal([("crm", (string?)null, "image_busy")], run.Skipped);
        Assert.Null(world.Pool.CatalogOf("crm"));
        Assert.DoesNotContain(world.Pool.Writes, w => w.EndsWith(":crm", StringComparison.Ordinal));
    }

    [Fact]
    public void A_busy_branch_lock_needed_for_adoption_skips_the_name_without_waiting()
    {
        var world = new PruneWorld();
        world.Pool.AddImage("crm");
        world.Pool.AddBranch("c1", "crm");
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.World.Connector.HeldLocks.Add(EngineLocks.Branch("c1"));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        Assert.Equal([("crm", (string?)null, "image_busy")], run.Skipped);
        Assert.Null(world.Pool.CatalogOf("crm"));
        Assert.Null(world.Pool.RecordOf("c1").BaseKnown);
        Assert.DoesNotContain(EngineLocks.Image("crm"), world.World.Connector.TakenLocks);
    }

    [Fact]
    public void Nothing_to_prune()
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.First), [Crm(PruneWorld.First)]);
        world.AddImage("shop", Shop(PruneWorld.First), [Shop(PruneWorld.First)]);

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal(1, run.Root.GetProperty("schemaVersion").GetInt32());
        Assert.Empty(run.Removed);
        Assert.Empty(run.Skipped);
        Assert.Empty(world.Deletes);
        Assert.Equal(0, world.BranchReads);
    }

    [Fact]
    public void A_name_with_nothing_to_prune_is_still_skipped_while_a_reset_runs()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.First), [Shop(PruneWorld.First)]);
        world.World.Connector.HeldSharedLocks.Add(CatalogLocks.Catalog("shop"));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([("shop", (string?)null, "catalog_busy")], run.Skipped);
        Assert.Equal(0, world.BranchReads);
    }

    [Theory]
    [InlineData("\"imageVersion\": 5")]
    [InlineData("\"imageVersion\": {}")]
    [InlineData("\"baseKnown\": \"yes\"")]
    public void A_record_that_create_would_reject_stops_the_run(string field)
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.Pool.Records["x1"] = "{\"image\":\"shop\",\"cloneMode\":\"thin\",\"createdAt\":\"2026-11-20T00:00:00+00:00\",\"labels\":{}," + field + "}";

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("sqlbranch branch rm x1", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(run.Removed);
        Assert.Empty(world.Deletes);
    }

    [Fact]
    public void A_legacy_record_with_a_bad_date_arriving_after_the_first_scan_stops_the_run()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.BeforeBranchRead = _ => world.Pool.Records["late"] = "{\"image\":\"shop\",\"cloneMode\":\"thin\",\"createdAt\":\"not a date\",\"labels\":{}}";

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("sqlbranch branch rm late", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(run.Removed);
        Assert.Empty(world.Deletes);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
    }

    [Theory]
    [InlineData("2147483647")]
    public void The_largest_count_is_accepted(string keep)
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);

        var run = world.Prune(keep);

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Empty(run.Removed);
    }

    [Fact]
    public void Leading_zeros_are_accepted()
    {
        var world = new PruneWorld();
        string[] ids = [.. Enumerable.Range(1, 8).Select(day => Shop($"2026120{day}T020000000Z"))];
        world.AddImage("shop", ids[^1], ids);

        var run = world.Prune("007");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([ids[0]], run.Removed);
        Assert.Equal(ids[1..], world.ListedVersions("shop"));
    }

    [Fact]
    public void Prune_with_the_engine_stopped()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        world.World.WithEngine(running: false);

        var run = world.Pool.Run("image", "prune", "--keep", "1", "--format", "json");

        Assert.Equal(3, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("engine_stopped", error.GetProperty("code").GetString());
        Assert.Contains("sqlbranch engine start", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(world.Deletes);
        Assert.Empty(world.Pool.Writes);
    }

    [Fact]
    public void Prune_before_init()
    {
        var world = new CliWorld();

        var run = world.Run("image", "prune", "--keep", "1", "--format", "json");

        Assert.Equal(3, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        Assert.Equal("not_initialized", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public void Branch_records_are_read_in_one_batch_per_hold(int records)
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.Second), [Crm(PruneWorld.First), Crm(PruneWorld.Second)]);
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)]);
        for (var i = 0; i < records; i++)
        {
            var name = $"b{i:D4}";
            world.Pool.AddBranch(name, i % 2 == 0 ? "crm" : "shop");
            world.Pool.SetBase(name, i % 2 == 0 ? Crm(PruneWorld.Second) : Shop(PruneWorld.Second), true);
        }

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Crm(PruneWorld.First), Shop(PruneWorld.First)], run.Removed);
        // The initial scan is one listing script; each of the two names read the records once under its hold.
        Assert.Equal(1, world.Scripts.Count(s => s == ImageCatalog.ListingWithBranchBatchScript));
        Assert.Equal(2, world.BranchReads);
        Assert.Equal(2, world.Scripts.Count(s => s == ImageCatalog.BranchBatchScript));
        // No process per record: nothing reads a single branch.json, and the unbatched listing never runs.
        Assert.DoesNotContain(world.Scripts, s => s.Contains("SQLBRANCH_RECORD=", StringComparison.Ordinal));
        Assert.DoesNotContain(world.Scripts, s => s == ImageCatalog.ListingScript);
        Assert.DoesNotContain(world.Scripts, s => s.Contains("branch.json", StringComparison.Ordinal) && s != ImageCatalog.ListingWithBranchBatchScript && s != ImageCatalog.BranchBatchScript);
    }
}
