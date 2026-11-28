using System.Globalization;
using System.Text.Json;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Spike 1.1 of <c>add-image-refresh</c>: free bytes per phase and out-of-space behavior, on whatever pool the run has
/// (managed loop-xfs gives thin, <c>SQLBRANCH_IT_POOL_BACKEND=plain</c> gives copy; <c>SQLBRANCH_IT_POOL_FORMAT=2</c> is required).
/// Publication and prune are simulated with shell commands (design D5, D8) because <c>--replace</c> and <c>image prune</c> do not
/// exist yet.
/// </summary>
[Collection(CloudSourceGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ImageRefreshSpace11IntegrationTests(CloudSourceFixture fixture, ITestOutputHelper output)
{
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(400);

    [IntegrationFormat2Fact]
    public async Task Spike_1_1_phase_table_and_pool_exhaustion()
    {
        var world = fixture.World;
        var k = new SpikeKit(world, output);
        var mode = BranchKit.Parse(world.RunCli("status", "--format", "json").Out).GetProperty("pool").GetProperty("cloneMode").GetString();
        k.Log($"=== spike 1.1, clone mode {mode}, plain={world.IsPlain}, format request {EngineWorld.RequestedPoolFormat}");
        Assert.Equal(2, EngineWorld.RequestedPoolFormat);

        // The retained version: shop, from the small local backup, plus a branch pinned on it.
        var seed = world.RunCli("image", "build", "shop", "--from-bak", fixture.ShopBackup, "--format", "json");
        Assert.True(seed.Exit == 0, seed.Out + seed.Err);
        var catalog = JsonDocument.Parse(await k.OutAsync("cat /pool/images/shop/catalog.json")).RootElement;
        var id1 = catalog.GetProperty("current").GetString()!;
        var branch = world.RunCli("branch", "create", "b1", "--from", "shop", "--format", "json");
        Assert.True(branch.Exit == 0, branch.Out + branch.Err);
        var rows1 = await k.CountAsync("b1", "SELECT COUNT(*) FROM dbo.Item");
        var hashesV1 = await k.HashesAsync("/pool/images/shop");
        k.Log($"seed: shop {id1}, b1 rows {rows1}, free {SpikeKit.Mib(await k.FreeAsync())} MiB");

        // The new content: a database of about 160 MiB of data, local backup and the same backup as a Blob URL.
        var med = await fixture.Engine.MakeLargeBackupAsync("Med", 20000);
        await fixture.Azurite!.PutBlobAsync(CloudSourceFixture.BlobContainer, "med.bak", await File.ReadAllBytesAsync(med));
        var medBytes = new FileInfo(med).Length;
        k.Log($"Med backup {SpikeKit.Mib(medBytes)} MiB (compressed), restores to about 160 MiB of data files");

        // Phase table 1: local backup (stage, restore, seal).
        var local = await k.RunSampledAsync("build n-local from a local backup", Period, "image", "build", "n-local", "--from-bak", med, "--format", "json");
        Assert.True(local.Exit == 0, local.Out + local.Err);
        var urlBuild = await k.RunSampledAsync("build n-url from a Blob URL", Period, "image", "build", "n-url", "--from-bak", fixture.BlobUrl("med.bak"), "--format", "json");
        Assert.True(urlBuild.Exit == 0, urlBuild.Out + urlBuild.Err);

        // Script that grows the database: a post-script inserts about 160 MiB into the restored Shop database.
        var scripts = Directory.CreateDirectory(Path.Combine(fixture.Engine.ClientFolder, "grow")).FullName;
        await File.WriteAllTextAsync(Path.Combine(scripts, "grow.sql"),
            "CREATE TABLE dbo.Grow (v char(7000) NOT NULL);\nGO\nINSERT dbo.Grow SELECT TOP (20000) REPLICATE('y', 7000) FROM sys.all_objects a CROSS JOIN sys.all_objects b;\nGO\n");
        var grow = await k.RunSampledAsync("build n-grow from Shop backup plus a growing post-script", Period,
            "image", "build", "n-grow", "--from-bak", fixture.ShopBackup, "--post-script", Path.Combine(scripts, "grow.sql"), "--format", "json");
        Assert.True(grow.Exit == 0, grow.Out + grow.Err);

        // Publication, simulated: move n-local's folder into shop/versions/<id2> and rename the new catalog.
        var id2 = $"shop@{DateTime.UtcNow.AddHours(1):yyyyMMdd'T'HHmmssfff'Z'}";
        var catalog2 = $"{{\"format\":1,\"name\":\"shop\",\"current\":\"{id2}\",\"versions\":[{{\"id\":\"{id1}\",\"dir\":\".\"}},{{\"id\":\"{id2}\",\"dir\":\"versions/{id2}\"}}]}}";
        var beforePublish = await k.FreeAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await k.OutAsync(
            $"set -e; cd /pool/images; mkdir -p shop/versions; rm -f n-local/catalog.json; mv n-local shop/versions/{id2}; sed -i 's/\"name\": *\"n-local\"/\"name\": \"shop\"/' shop/versions/{id2}/manifest.json; sync shop/versions; " +
            $"printf %s '{catalog2}' > shop/catalog.json.new; sync shop/catalog.json.new; mv -f shop/catalog.json.new shop/catalog.json; sync shop; rm -f .ids/n-local");
        var afterPublish = await k.FreeAsync();
        k.Log($"[publication, simulated] {watch.ElapsedMilliseconds} ms, free before {SpikeKit.Mib(beforePublish)} MiB, after {SpikeKit.Mib(afterPublish)} MiB (delta {SpikeKit.Mib(beforePublish - afterPublish)} MiB)");
        Assert.Equal(hashesV1.Split('\n').Where(l => l.Contains("data/", StringComparison.Ordinal)).Order().ToArray(),
            (await k.HashesAsync("/pool/images/shop")).Split('\n').Where(l => l.Contains("data/", StringComparison.Ordinal)).Order().ToArray());
        var listRun = world.RunCli("image", "list", "--format", "json");
        var shopListed = JsonDocument.Parse(listRun.Out).RootElement.GetProperty("images").EnumerateArray().Where(i => i.GetProperty("name").GetString() == "shop").ToList();
        k.Log($"image list after the simulated publication: exit {listRun.Exit}, shop listed {shopListed.Count} time(s), version {(shopListed.Count == 1 ? shopListed[0].GetProperty("version").GetString() : "n/a")}");
        var statusRun = world.RunCli("status", "--format", "json");
        k.Log($"status after the simulated publication: exit {statusRun.Exit}, mismatches {BranchKit.Parse(statusRun.Out).GetProperty("mismatches").GetRawText()}");

        // Prune of the first version (dir "."), with b1 still pinned on it, then after b1 is removed.
        var beforePrune = await k.FreeAsync();
        var catalog3 = $"{{\"format\":1,\"name\":\"shop\",\"current\":\"{id2}\",\"versions\":[{{\"id\":\"{id2}\",\"dir\":\"versions/{id2}\"}}]}}";
        await k.OutAsync($"set -e; cd /pool/images/shop; printf %s '{catalog3}' > catalog.json.new; sync catalog.json.new; mv -f catalog.json.new catalog.json; sync .; rm -f data/*; rmdir data; rm -f manifest.json");
        var afterPrune = await k.FreeAsync();
        var rowsAfterPrune = await k.CountAsync("b1", "SELECT COUNT(*) FROM dbo.Item");
        k.Log($"[prune of first version, simulated, b1 still attached] free before {SpikeKit.Mib(beforePrune)} MiB, after {SpikeKit.Mib(afterPrune)} MiB (freed {SpikeKit.Mib(afterPrune - beforePrune)} MiB); b1 rows {rowsAfterPrune} (was {rows1})");
        Assert.Equal(rows1, rowsAfterPrune);
        var rm = world.RunCli("branch", "rm", "b1");
        Assert.True(rm.Exit == 0, rm.Out + rm.Err);
        k.Log($"[after branch rm b1] free {SpikeKit.Mib(await k.FreeAsync())} MiB (freed by removing the branch {SpikeKit.Mib(await k.FreeAsync() - afterPrune)} MiB)");

        if (world.IsPlain)
        {
            k.Log("exhaustion skipped here: this copy pool is a folder of the Mac's own disk, which a test must not fill; see the bounded copy pool test");
            world.RunCli("image", "rm", "n-url", "--force");
            world.RunCli("image", "rm", "n-grow", "--force");
            world.RunCli("image", "rm", "shop", "--force");
            await k.OutAsync("rm -rf /pool/images/shop /pool/images/.ids/shop /pool/images/n-local /pool/images/.ids/n-local /pool/images/.ids/n-url /pool/images/.ids/n-grow");
            File.Delete(med);
            return;
        }

        // Exhaustion. A fresh shop again so the retained version and a branch exist.
        world.RunCli("image", "rm", "n-url", "--force");
        world.RunCli("image", "rm", "n-grow", "--force");
        await k.OutAsync("rm -rf /pool/images/n-url /pool/images/n-grow /pool/images/.ids/n-url /pool/images/.ids/n-grow");
        var b2 = world.RunCli("branch", "create", "b2", "--from", "shop", "--format", "json");
        Assert.True(b2.Exit == 0, b2.Out + b2.Err);
        var rows2 = await k.CountAsync("b2", "SELECT COUNT(*) FROM dbo.Item");
        var hashes = await k.HashesAsync($"/pool/images/shop/versions/{id2}");

        async Task ReserveAsync(long leave)
        {
            var free = await k.FreeAsync();
            await k.OutAsync($"fallocate -l {(free - leave).ToString(CultureInfo.InvariantCulture)} /pool/test-reservation", root: true);
            k.Log($"  pool filled to {SpikeKit.Mib(await k.FreeAsync())} MiB free");
        }

        async Task CheckAsync(string label, (int Exit, string Out, string Err, TimeSpan Elapsed) run)
        {
            await k.OutAsync("rm -f /pool/test-reservation", root: true);
            string code = "?", message = string.Empty;
            try
            {
                var error = JsonDocument.Parse(run.Out).RootElement.GetProperty("error");
                code = error.GetProperty("code").GetString()!;
                message = error.GetProperty("message").GetString()!;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
            {
                message = (run.Out + run.Err).Trim();
            }

            var buildFolders = await k.OutAsync("ls -A /pool/build 2>/dev/null | tr '\\n' ' '");
            var oldSame = hashes == await k.HashesAsync($"/pool/images/shop/versions/{id2}");
            var rowsNow = await k.CountAsync("b2", "SELECT COUNT(*) FROM dbo.Item");
            var status = world.RunCli("status", "--format", "json");
            k.Log($"[exhaust: {label}] exit {run.Exit}, code {code}, {run.Elapsed.TotalSeconds:F1} s; build folders left '{buildFolders}'; old version checksums unchanged {oldSame}; b2 rows {rowsNow} (was {rows2}); status exit {status.Exit}");
            k.Log($"    message: {message}");
            Assert.Equal(1, run.Exit);
            Assert.True(oldSame);
            Assert.Equal(rows2, rowsNow);
        }

        await ReserveAsync(1L << 20);
        await CheckAsync("before staging (less free than the 1.9 MiB backup), local backup", world.RunCli("image", "build", "x-stage0", "--from-bak", med, "--format", "json"));

        await ReserveAsync(20L << 20);
        await CheckAsync("before staging, local backup", world.RunCli("image", "build", "x-stage", "--from-bak", med, "--format", "json"));

        await ReserveAsync(60L << 20);
        await CheckAsync("before restore, local backup (staged copy fits, restore does not)", world.RunCli("image", "build", "x-restore", "--from-bak", med, "--format", "json"));

        await ReserveAsync(60L << 20);
        await CheckAsync("before restore, URL backup", world.RunCli("image", "build", "x-url", "--from-bak", fixture.BlobUrl("med.bak"), "--format", "json"));

        await ReserveAsync(90L << 20);
        await CheckAsync("during growth, post-script", world.RunCli("image", "build", "x-grow", "--from-bak", fixture.ShopBackup, "--post-script", Path.Combine(scripts, "grow.sql"), "--format", "json"));

        // Cleanup of this spike's own images and branches.
        world.RunCli("branch", "rm", "b2");
        world.RunCli("image", "rm", "shop", "--force");
        world.RunCli("image", "rm", "n-local", "--force");
        await k.OutAsync("rm -rf /pool/images/shop /pool/images/n-local /pool/images/.ids/shop /pool/images/.ids/n-local /pool/images/.ids/n-url /pool/images/.ids/n-grow");
        File.Delete(med);
    }
}
