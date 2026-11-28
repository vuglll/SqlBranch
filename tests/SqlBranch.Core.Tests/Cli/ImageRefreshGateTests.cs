using System.Text;
using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Configuration;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

public sealed class ImageRefreshGateTests
{
    [Fact]
    public void Prune_on_a_format_1_pool()
    {
        var pool = Pool();
        AssertFormat1Refusal(pool.Run("image", "prune", "--keep", "1", "--format", "json"));
        AssertUnchanged(pool);
    }

    [Fact]
    public void Bad_count_beats_the_format_check()
    {
        var pool = Pool();
        var message = AssertError(pool.Run("image", "prune", "--keep", "0", "--format", "json"), 2, "usage_error");
        Assert.Contains("--keep requires one integer from 1 to 2147483647", message, StringComparison.Ordinal);
        Assert.Empty(pool.World.Runtime.Calls);
    }

    [Fact]
    public void Stopped_engine_beats_the_format_check()
    {
        var pool = Pool();
        pool.World.WithEngine(running: false);
        var message = AssertError(pool.Run("branch", "reset", "dev1", "--latest", "--format", "json"), 3, "engine_stopped");
        Assert.Contains("sqlbranch engine start", message, StringComparison.Ordinal);
        Assert.Empty(pool.World.Runtime.Runs);
    }

    [Fact]
    public void Versions_on_a_format_1_pool()
    {
        var pool = Pool();
        AssertFormat1Refusal(pool.Run("image", "list", "--versions", "--format", "json"));
        AssertUnchanged(pool);
    }

    [Fact]
    public void Versions_during_an_unfinished_upgrade()
    {
        var pool = Pool();
        pool.AddImage("crm");
        Format2Pool.Apply(pool.World, UpgradeRecord.Running);
        const string crm = "crm@20261201T090000000Z";
        pool.Images["crm"] = pool.Images["crm"] with
        {
            CatalogBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Format2Pool.Catalog("crm", crm))),
            IdFile = crm,
        };

        var list = pool.Run("image", "list", "--versions", "--format", "json");
        Assert.True(list.Exit == 0, list.Out + list.Err);
        using var json = JsonDocument.Parse(list.Out);
        Assert.Collection(json.RootElement.GetProperty("versions").EnumerateArray(),
            row =>
            {
                Assert.Equal("crm", row.GetProperty("name").GetString());
                Assert.Equal(crm, row.GetProperty("version").GetString());
            },
            row =>
            {
                Assert.Equal("shop", row.GetProperty("name").GetString());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("version").ValueKind);
            });
        Assert.Empty(pool.World.Connector.Statements);

        var message = AssertError(pool.Run("image", "prune", "--keep", "1", "--format", "json"), 3, "pool_upgrade_required");
        Assert.Contains("sqlbranch pool upgrade --yes", message, StringComparison.Ordinal);
        AssertUnchanged(pool);
    }

    [Theory]
    [InlineData("thin", false)]
    [InlineData("thin", true)]
    [InlineData("copy", false)]
    [InlineData("copy", true)]
    public async Task Replacement_and_latest_during_an_unfinished_upgrade(string mode, bool afterLock)
    {
        using var tree = new TempTree();
        var archive = await WriteArchiveAsync(tree);
        string[][] commands =
        [
            ["image", "build", "shop", "--from-bak", "next.bak", "--replace"],
            ["image", "import", archive, "--replace"],
            ["branch", "reset", "dev1", "--latest"],
        ];

        foreach (var command in commands)
        {
            var pool = Pool();
            pool.World.Host.EngineProbe = mode;
            pool.World.Files[Path.GetFullPath("next.bak", pool.World.Services().WorkingDirectory)] = 100;
            pool.World.Files[archive] = new FileInfo(archive).Length;
            Format2Pool.Apply(pool.World, afterLock ? UpgradeRecord.Done : UpgradeRecord.Running);
            if (afterLock)
            {
                pool.World.Connector.OnTakeLock = resource =>
                {
                    if (resource == EngineLocks.Image("shop"))
                    {
                        Format2Pool.Apply(pool.World, UpgradeRecord.Running);
                    }
                };
            }

            var record = pool.Records["dev1"];
            var message = AssertError(pool.Run([.. command, "--format", "json"]), 3, "pool_upgrade_required");
            Assert.Contains("The pool upgrade did not finish.", message, StringComparison.Ordinal);
            Assert.Contains("sqlbranch pool upgrade --yes", message, StringComparison.Ordinal);
            Assert.Equal(record, pool.Records["dev1"]);
            Assert.Null(pool.CatalogOf("shop"));
            AssertUnchanged(pool);

            if (afterLock)
            {
                Assert.Contains(EngineLocks.Image("shop"), pool.World.Connector.TakenLocks);
                Assert.Contains(EngineCredentials.RereadScript, pool.Scripts);
            }
            else
            {
                Assert.Empty(pool.World.Connector.TakenLocks);
                Assert.DoesNotContain(EngineCredentials.RereadScript, pool.Scripts);
            }
            Assert.Empty(pool.World.Connector.HeldLocks);
        }
    }

    [Theory]
    [InlineData("thin")]
    [InlineData("copy")]
    public async Task Import_replacement_on_a_format_1_pool(string mode)
    {
        using var tree = new TempTree();
        var archive = await WriteArchiveAsync(tree);
        var pool = Pool();
        pool.World.Host.EngineProbe = mode;
        pool.World.Files[archive] = new FileInfo(archive).Length;

        AssertFormat1Refusal(pool.Run("image", "import", archive, "--replace", "--format", "json"));
        AssertUnchanged(pool);
    }

    private static UpgradeWorld Pool()
    {
        var pool = new UpgradeWorld();
        pool.AddImage("shop");
        pool.AddBranch("dev1");
        return pool;
    }

    private static async Task<string> WriteArchiveAsync(TempTree tree)
    {
        var path = Path.Combine(tree.Root, "shop.sbimg");
        var manifest = ArchiveCrafter.Manifest("shop", new ImageFile("Shop", "shop.mdf", "data", 1));
        await File.WriteAllBytesAsync(path, await ArchiveCrafter.ValidAsync(manifest, [1]));
        return path;
    }

    private static string AssertError((int Exit, string Out, string Err) run, int exit, string code)
    {
        Assert.True(run.Exit == exit, run.Out + run.Err);
        using var json = JsonDocument.Parse(run.Out);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        return error.GetProperty("message").GetString()!;
    }

    private static void AssertFormat1Refusal((int Exit, string Out, string Err) run)
    {
        var message = AssertError(run, 3, "pool_upgrade_required");
        Assert.Contains("sqlbranch pool upgrade --yes", message, StringComparison.Ordinal);
        Assert.Contains("SqlBranch 0.2.x tools cannot use an upgraded pool", message, StringComparison.Ordinal);
    }

    private static void AssertUnchanged(UpgradeWorld pool)
    {
        Assert.Empty(pool.Writes);
        Assert.Empty(pool.DeletedFiles);
        Assert.Empty(pool.World.Runtime.StreamExecs);
        Assert.Empty(pool.World.Runtime.Copies);
        Assert.All(pool.World.Runtime.Runs, run => Assert.All(run.Mounts, mount => Assert.True(mount.ReadOnly)));
        Assert.All(pool.World.Connector.Statements,
            sql => Assert.Contains(sql, new[] { EngineLocks.TakeSql, EngineLocks.TakeSharedSql, EngineLocks.ProbeSql }));
        Assert.All(pool.Scripts, script => Assert.True(
            script == EngineCredentials.RereadScript || script == ImageCatalog.ListingScript ||
            script.StartsWith("if [ -f '/pool/branches/dev1/branch.json' ]; then echo SQLBRANCH_RECORD=", StringComparison.Ordinal), script));
    }
}
