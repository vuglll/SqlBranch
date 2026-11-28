using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>F4 tasks 8.2 and 8.3: export locks, unlisting before deletion, the first version's files and the failures.</summary>
public sealed class ImagePruneDeletionTests
{
    private static string Shop(string stamp) => PruneWorld.Id("shop", stamp);

    private static string Crm(string stamp) => PruneWorld.Id("crm", stamp);

    private static PruneWorld ShopWithTwo(params string[] files)
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)], files);
        return world;
    }

    [Fact]
    public void Export_still_reading_an_older_version()
    {
        var world = ShopWithTwo();
        world.World.Connector.HeldSharedLocks.Add(CatalogLocks.Export(Shop(PruneWorld.First)));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Empty(run.Removed);
        Assert.Equal([("shop", (string?)Shop(PruneWorld.First), "export_in_progress")], run.Skipped);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.Empty(world.Deletes);
        Assert.Equal(0, world.CatalogWrites("shop"));

        world.World.Connector.HeldSharedLocks.Clear();
        var later = world.Prune();

        Assert.True(later.Exit == 0, later.Out + later.Err);
        Assert.Equal([Shop(PruneWorld.First)], later.Removed);
        Assert.Empty(later.Skipped);
    }

    [Fact]
    public void An_export_lock_protects_only_its_own_version()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Third), [Shop(PruneWorld.First), Shop(PruneWorld.Second), Shop(PruneWorld.Third)]);
        world.World.Connector.HeldSharedLocks.Add(CatalogLocks.Export(Shop(PruneWorld.Second)));

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        Assert.Equal([("shop", (string?)Shop(PruneWorld.Second), "export_in_progress")], run.Skipped);
        Assert.Equal([Shop(PruneWorld.Second), Shop(PruneWorld.Third)], world.ListedVersions("shop"));
        Assert.Contains(world.VersionFolders, v => v.Id == Shop(PruneWorld.Second));
    }

    [Fact]
    public void Retirement_fails_before_deletion()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Third), [Shop(PruneWorld.First), Shop(PruneWorld.Second), Shop(PruneWorld.Third)]);
        world.Pool.FailWrite = script => script.Contains("catalog.json.new", StringComparison.Ordinal) ? "write: no space left on device" : null;

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("stay listed", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(run.Removed);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second), Shop(PruneWorld.Third)], world.ListedVersions("shop"));
        Assert.Equal(Shop(PruneWorld.Third), world.CatalogOf("shop").Current);
        Assert.Empty(world.Deletes);
        Assert.Equal([PruneWorld.EntryKind.Regular, PruneWorld.EntryKind.Regular], world.DataOf("shop").Values);
    }

    [Fact]
    public void Deletion_fails_after_retirement()
    {
        var world = ShopWithTwo();
        world.Pool.AddBranch("dev1", "shop");
        world.Pool.SetBase("dev1", Shop(PruneWorld.Second), true);
        var record = world.Pool.Records["dev1"];
        world.FailDelete = script => script.StartsWith("rm -f '/pool/images/shop/data/", StringComparison.Ordinal) ? "rm: Read-only file system" : null;

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("/pool/images/shop/data", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        Assert.Equal([Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.Equal(Shop(PruneWorld.Second), world.CatalogOf("shop").Current);
        Assert.Equal(2, world.DataOf("shop").Count);
        var status = world.Run("status", "--format", "json");
        Assert.Equal(1, status.Exit);
        Assert.Contains("pruned_version", status.Out, StringComparison.Ordinal);
        Assert.Contains("/pool/images/shop", status.Out, StringComparison.Ordinal);

        world.FailDelete = null;
        var retry = world.Prune();

        Assert.True(retry.Exit == 0, retry.Out + retry.Err);
        Assert.Empty(retry.Removed);
        Assert.Empty(world.DataOf("shop"));
        Assert.False(world.Pool.Images["shop"].HasManifest);
        Assert.Equal(record, world.Pool.Records["dev1"]);
        var clean = world.Run("status", "--format", "json");
        Assert.True(clean.Exit == 0, clean.Out + clean.Err);
    }

    [Fact]
    public void Deleting_the_manifest_comes_last()
    {
        var world = ShopWithTwo();
        world.FailDelete = script => script.StartsWith("rm -f '/pool/images/shop/manifest.json'", StringComparison.Ordinal) ? "rm: busy" : null;

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        Assert.Empty(world.DataOf("shop"));
        Assert.True(world.Pool.Images["shop"].HasManifest);
    }

    [Fact]
    public void Manifest_names_a_file_outside_data()
    {
        var world = ShopWithTwo("shop.mdf", "../../crm/data/crm.mdf");

        var run = world.Prune();

        AssertViolation(world, run, "../../crm/data/crm.mdf");
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("/etc/passwd")]
    [InlineData("a/b.mdf")]
    [InlineData("a\\b.mdf")]
    public void Manifest_names_that_are_not_plain_file_names(string file)
    {
        var world = ShopWithTwo("shop.mdf", file);

        var run = world.Prune();

        AssertViolation(world, run, file);
        Assert.DoesNotContain(world.Scripts, s => s.Contains("SQLBRANCH_PRUNEBAD=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Manifest_names_a_link_or_non_regular_file(bool link)
    {
        var world = ShopWithTwo("shop.mdf");
        world.DataOf("shop")["shop.mdf"] = link ? PruneWorld.EntryKind.Link : PruneWorld.EntryKind.Directory;

        var run = world.Prune();

        AssertViolation(world, run, "shop.mdf");
    }

    [Fact]
    public void A_named_file_an_earlier_attempt_already_deleted_is_not_a_violation()
    {
        var world = ShopWithTwo("shop.mdf");
        world.DataOf("shop").Remove("shop.mdf");

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.First)], run.Removed);
        Assert.False(world.Pool.Images["shop"].HasManifest);
    }

    [Fact]
    public void Data_folder_is_a_link()
    {
        var world = ShopWithTwo("shop.mdf");
        world.DataIsLink.Add("shop");

        AssertViolation(world, world.Prune(), "data");
    }

    [Fact]
    public void Manifest_violation_after_an_earlier_name_was_pruned()
    {
        var world = new PruneWorld();
        world.AddImage("crm", Crm(PruneWorld.Second), [Crm(PruneWorld.First), Crm(PruneWorld.Second)]);
        world.AddImage("shop", Shop(PruneWorld.Second), [Shop(PruneWorld.First), Shop(PruneWorld.Second)], "shop.mdf", "../../crm/data/crm.mdf");
        world.AddImage("zeta", PruneWorld.Id("zeta", PruneWorld.Second), [PruneWorld.Id("zeta", PruneWorld.First), PruneWorld.Id("zeta", PruneWorld.Second)]);

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("'shop'", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("../../crm/data/crm.mdf", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal([Crm(PruneWorld.First)], run.Removed);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.Equal([PruneWorld.Id("zeta", PruneWorld.First), PruneWorld.Id("zeta", PruneWorld.Second)], world.ListedVersions("zeta"));
        Assert.DoesNotContain(world.Deletes, d => d.Script.Contains("/pool/images/shop/", StringComparison.Ordinal) || d.Script.Contains("/pool/images/zeta/", StringComparison.Ordinal));
    }

    [Fact]
    public void Leftover_folders_are_deleted_after_the_catalog_lock_with_the_reservation_held()
    {
        var world = new PruneWorld();
        world.AddImage("shop", Shop(PruneWorld.Third), [Shop(PruneWorld.First), Shop(PruneWorld.Second), Shop(PruneWorld.Third)]);
        // A folder an earlier run unlisted and could not delete, besides the one this run unlists.
        world.VersionFolders.Add(("shop", Shop("20261130T020000000Z")));
        var releases = new List<string>();
        world.World.Connector.OnReleaseLock = releases.Add;

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], run.Removed);
        var folderDeletes = world.Deletes.Where(d => d.Script.StartsWith("rm -rf '/pool/images/shop/versions/", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, folderDeletes.Count);
        foreach (var (_, locks) in folderDeletes)
        {
            Assert.Contains(EngineLocks.Image("shop"), locks);
            Assert.DoesNotContain(CatalogLocks.Catalog("shop"), locks);
        }

        // The catalog lock is given back first, the reservation last.
        Assert.True(releases.IndexOf(CatalogLocks.Catalog("shop")) >= 0 && releases.IndexOf(CatalogLocks.Catalog("shop")) < releases.IndexOf(EngineLocks.Image("shop")));
        Assert.Equal([("shop", Shop(PruneWorld.Third))], world.VersionFolders);
    }

    [Fact]
    public void Deleting_a_first_version_and_its_retry_touch_only_the_named_files()
    {
        var world = ShopWithTwo("shop.mdf", "shop_log.ldf");
        world.DataOf("shop")["notes.txt"] = PruneWorld.EntryKind.Regular;
        world.FailDelete = script => script.StartsWith("rm -f '/pool/images/shop/manifest.json'", StringComparison.Ordinal) ? "rm: busy" : null;

        var first = world.Prune();
        world.FailDelete = null;
        var retry = world.Prune();

        Assert.Equal(1, first.Exit);
        Assert.True(retry.Exit == 0, retry.Out + retry.Err);
        Assert.Equal(["notes.txt"], world.DataOf("shop").Keys);
        Assert.False(world.Pool.Images["shop"].HasManifest);
        var named = new[] { "/pool/images/shop/data/shop.mdf", "/pool/images/shop/data/shop_log.ldf", "/pool/images/shop/manifest.json" };
        foreach (var (script, _) in world.Deletes)
        {
            Assert.DoesNotContain("catalog.json", script, StringComparison.Ordinal);
            Assert.DoesNotContain("versions", script, StringComparison.Ordinal);
            Assert.DoesNotContain(".ids", script, StringComparison.Ordinal);
            Assert.DoesNotContain("notes.txt", script, StringComparison.Ordinal);
            Assert.DoesNotContain("rm -rf", script, StringComparison.Ordinal);
            Assert.DoesNotContain(" -r", script, StringComparison.Ordinal);
            Assert.DoesNotContain("find ", script, StringComparison.Ordinal);
            Assert.True(script.StartsWith("if [ -d '/pool/images/shop/data' ]", StringComparison.Ordinal) || named.Any(n => script.Contains($"'{n}'", StringComparison.Ordinal)), script);
        }

        // The data folder holds a file the manifest does not name, so it stays.
        Assert.Contains(world.Scripts, s => s.StartsWith("if [ -d '/pool/images/shop/data' ] && [ -z ", StringComparison.Ordinal));
        Assert.DoesNotContain("shop", world.DataGone);
    }

    [Fact]
    public void An_empty_data_folder_goes_with_the_first_version()
    {
        var world = ShopWithTwo();

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Contains("shop", world.DataGone);
        Assert.False(world.Pool.Images["shop"].HasManifest);
        var order = world.Deletes.Select(d => d.Script).ToList();
        Assert.StartsWith("rm -f '/pool/images/shop/data/", order[0], StringComparison.Ordinal);
        Assert.StartsWith("if [ -d ", order[1], StringComparison.Ordinal);
        Assert.Equal("rm -f '/pool/images/shop/manifest.json'", order[2]);
    }

    [Fact]
    public void A_leftover_first_version_is_finished_by_the_next_prune_only()
    {
        var world = ShopWithTwo();
        Unlist(world);

        var run = world.Prune();

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Empty(run.Removed);
        Assert.Empty(world.DataOf("shop"));
        Assert.False(world.Pool.Images["shop"].HasManifest);
        Assert.Equal([Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.DoesNotContain(world.Deletes, d => d.Script.Contains("catalog.json", StringComparison.Ordinal) || d.Script.Contains("versions", StringComparison.Ordinal));
    }

    [Fact]
    public void A_leftover_first_version_is_checked_like_any_other()
    {
        var world = ShopWithTwo("shop.mdf", "../../crm/data/crm.mdf");
        Unlist(world);

        var run = world.Prune();

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("../../crm/data/crm.mdf", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(world.Deletes);
        Assert.True(world.Pool.Images["shop"].HasManifest);
    }

    private static void Unlist(PruneWorld world)
    {
        var second = Shop(PruneWorld.Second);
        world.Pool.Images["shop"] = world.Pool.Images["shop"] with
        {
            CatalogBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new ImageCatalogFile("shop", second, [new ImageVersionRef(second, $"versions/{second}")]).ToJson())),
        };
    }

    private static void AssertViolation(PruneWorld world, PruneWorld.PruneOutcome run, string file)
    {
        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", run.ErrorCode);
        Assert.Contains("'shop'", run.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(file, run.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(run.Removed);
        Assert.Equal([Shop(PruneWorld.First), Shop(PruneWorld.Second)], world.ListedVersions("shop"));
        Assert.Equal(0, world.CatalogWrites("shop"));
        Assert.Empty(world.Deletes);
        Assert.True(world.Pool.Images["shop"].HasManifest);
    }
}
