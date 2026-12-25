using System.Text.Json;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Configuration;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

public sealed partial class ImageBuildTests
{
    private const string FirstShop = "shop@20261201T020000000Z";
    private const string NextShop = "shop@20261202T020000000Z";

    private Format2Pool.ImageFiles ReplacementPool(DateTimeOffset now)
    {
        Format2Pool.Apply(_world);
        _world.Clock = new SetClock(now);
        _world.Connector.OnTakeLock = name => _timeline.Add("lock: " + name);
        return _versionFiles = new Format2Pool.ImageFiles();
    }

    private static ImageManifest OldManifest(string name) =>
        ArchiveCrafter.Manifest(name, new ImageFile("old", "old.mdf", "data", 42),
            new ImageFile("old_log", "old.ldf", "log", 12));

    private static ImageCatalogFile ReadCatalog(Format2Pool.ImageFiles files, string name) =>
        ImageCatalogFile.TryParse(files.Text[ImageCatalogFile.Path(name)])!;

    private void HappensInOrder(params string[] steps)
    {
        var previous = -1;
        foreach (var step in steps)
        {
            var found = _timeline.FindIndex(previous + 1, line => line.Contains(step, StringComparison.Ordinal));
            Assert.True(found > previous, $"Expected '{step}' after index {previous}.");
            previous = found;
        }
    }

    [Fact]
    public void Publish_a_replacement()
    {
        var files = ReplacementPool(Noon.AddDays(1));
        files.AddVersion(OldManifest("shop"), FirstShop);
        var oldManifest = files.Text[ImagePaths.Manifest("shop")];

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        Assert.Equal(NextShop, run.Json.GetProperty("image").GetProperty("version").GetString());
        Assert.Equal(oldManifest, files.Text[ImagePaths.Manifest("shop")]);
        var target = $"/pool/images/shop/versions/{NextShop}";
        Assert.Equal("shop", ImageManifest.FromJson(files.Text[target + "/manifest.json"]).Name);
        var catalog = ReadCatalog(files, "shop");
        Assert.Equal(NextShop, catalog.Current);
        Assert.Equal([new(FirstShop, "."), new(NextShop, $"versions/{NextShop}")], catalog.Versions);
        HappensInOrder("lock: sqlbranch:image:shop", "lock: sqlbranch:image-holder:shop:build",
            "SQLBRANCH_CATALOGFILE=", "RESTORE DATABASE", "rm -f -- \"$1\" /sqlbranch-staging/", "chmod 444 '/pool/build/",
            "/sealed/manifest.json'", "lock: sqlbranch:catalog:shop",
            "SQLBRANCH_CATALOGFILE=", "SQLBRANCH_LASTID=", ".ids/shop.new", $"'{target}' && sync",
            "mv -f '/pool/images/shop/catalog.json.new' '/pool/images/shop/catalog.json'", "rm -rf '/pool/build/");
        Assert.Contains("sqlbranch:catalog:shop", _world.Connector.ReleasedLocks);
    }

    [Fact]
    public void Create_after_publication()
    {
        var files = ReplacementPool(Noon.AddDays(1));
        files.AddVersion(OldManifest("shop"), FirstShop);
        var branches = BranchPool(files);
        Assert.Equal(0, branches.Run("branch", "create", "dev1", "--from", "shop").Exit);

        Assert.Equal(0, Build("--replace").Exit);
        var created = branches.Run("branch", "create", "dev2", "--from", "shop", "--format", "json");

        Assert.Equal(0, created.Exit);
        Assert.Equal(FirstShop, branches.RecordOf("dev1").ImageVersion);
        Assert.Equal(NextShop, branches.RecordOf("dev2").ImageVersion);
        Assert.Equal(NextShop, JsonDocument.Parse(created.Out).RootElement.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.True(branches.IndexOf($"/versions/{NextShop}/manifest.json") <
            branches.IndexOf($"/versions/{NextShop}/data/"));
        Assert.True(branches.IndexOf($"/versions/{NextShop}/data/") < branches.IndexOf("CREATE DATABASE [dev2]"));
    }

    [Fact]
    public void First_night()
    {
        var files = ReplacementPool(Noon);
        using var tree = new TempTree();
        File.WriteAllText(Path.Combine(tree.Root, "01.sql"), "SELECT 1;");
        _world.Connector.QueryHandler = sql => sql.Contains("user_access_desc FROM", StringComparison.Ordinal)
            ? [["ONLINE", false, "MULTI_USER"]] : [];

        var run = _world.Run("image", "build", "shop", "--from-scripts", tree.Root, "--replace", "--format", "json");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        var catalog = ReadCatalog(files, "shop");
        Assert.Equal(FirstShop, catalog.Current);
        Assert.Equal(new ImageVersionRef(FirstShop, "."), Assert.Single(catalog.Versions));
        Assert.Equal("shop", ImageManifest.FromJson(files.Text[ImagePaths.Manifest("shop")]).Name);
    }

    [Fact]
    public void Replace_a_legacy_image()
    {
        var files = ReplacementPool(Noon);
        var clock = (SetClock)_world.Clock!;
        var legacy = OldManifest("crm").ToJson();
        files.Text[ImagePaths.Manifest("crm")] = legacy;
        const string adopted = "crm@20261201T020000000Z";
        const string current = "crm@20261202T020000000Z";
        var branches = BranchPool(files);
        var copy = _world.Runtime.OnCopy!;
        _world.Runtime.OnCopy = (from, to) =>
        {
            copy(from, to);
            var created = branches.Run("branch", "create", "c1", "--from", "crm");
            Assert.True(created.Exit == 0, created.Out + created.Err);
            Assert.Equal(adopted, branches.RecordOf("c1").ImageVersion);
            clock.Now = Noon.AddDays(1);
        };

        var run = _world.Run("image", "build", "crm", "--from-bak", "shop.bak", "--replace", "--format", "json");

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal(legacy, files.Text[ImagePaths.Manifest("crm")]);
        var catalog = ReadCatalog(files, "crm");
        Assert.Equal(current, catalog.Current);
        Assert.Equal([new(adopted, "."), new(current, $"versions/{current}")], catalog.Versions);
        HappensInOrder("mv -f '/pool/images/crm/catalog.json.new'", "cp:", "RESTORE DATABASE",
            $"'/pool/images/crm/versions/{current}' && sync", "mv -f '/pool/images/crm/catalog.json.new'");

        var reset = branches.Run("branch", "reset", "c1", "--format", "json");
        Assert.True(reset.Exit == 0, reset.Out + reset.Err);
        Assert.Equal(adopted, branches.RecordOf("c1").ImageVersion);
        Assert.True(branches.Ran("/pool/images/crm/data/old.mdf"));
    }

    [Fact]
    public void An_unreadable_catalog_stages_nothing()
    {
        var files = ReplacementPool(Noon);
        files.Text[ImageCatalogFile.Path("shop")] = "{broken";

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains("sqlbranch image rm shop", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("/pool/build/"));
        Assert.False(Ran("RESTORE "));
        Assert.False(Ran(".ids/shop"));
        Assert.Equal("{broken", Assert.Single(files.Text).Value);
    }

    private static BranchWorld BranchPool(Format2Pool.ImageFiles files)
    {
        var branches = new BranchWorld();
        Format2Pool.Apply(branches.World);
        var fallback = branches.World.Runtime.ExecHandler;
        branches.World.Runtime.ExecHandler = (name, command) =>
            (command.Count >= 3 ? files.Apply(command[2]) : null) ?? fallback(name, command);
        return branches;
    }
}
