using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Spike 1.3 of <c>add-image-refresh</c>: writer kill plus engine restart on both sides of every step of a publication (version-folder
/// move, flushes, catalog rename) and of a prune (catalog rename, file unlink), including the first version (<c>dir</c> ".").
/// The writer is a shell script in the engine that kills itself with SIGKILL at a chosen step (the publication and prune code of
/// design D5 and D8 does not exist yet); the engine is then restarted with <c>docker restart</c>. This is process kill and container
/// restart, not power loss: the pool file system is not remounted.
/// </summary>
[Collection(CloudSourceGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ImageRefreshCrash13IntegrationTests(CloudSourceFixture fixture, ITestOutputHelper output)
{
    private const string Id2 = "shop@20991231T000000001Z";
    private const string Id3 = "shop@20991231T000000002Z";

    private static string Catalog(string current, params (string Id, string Dir)[] versions) =>
        "{\"format\":1,\"name\":\"shop\",\"current\":\"" + current + "\",\"versions\":[" +
        string.Join(",", versions.Select(v => $"{{\"id\":\"{v.Id}\",\"dir\":\"{v.Dir}\"}}")) + "]}";

    private sealed record Probe(string CurrentId, bool CurrentComplete, string Unlisted, bool HasNew, bool TopManifestUnlisted, string Build, string Text);

    private static async Task<Probe> ProbeAsync(SpikeKit k, string v1Hashes, string tplHashes)
    {
        var raw = await k.OutAsync(
            "cd /pool/images/shop; echo \"CATALOG=$(cat catalog.json 2>/dev/null)\"; echo \"NEW=$(ls catalog.json.new 2>/dev/null)\"; " +
            "echo \"VERSIONS=$(ls versions 2>/dev/null | tr '\\n' ' ')\"; echo \"TOPMANIFEST=$(ls manifest.json 2>/dev/null)\"; " +
            "echo \"TOPDATA=$(ls data 2>/dev/null | wc -l)\"; echo \"BUILD=$(ls -A /pool/build 2>/dev/null | tr '\\n' ' ')\"");
        var map = raw.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        var catalog = JsonDocument.Parse(map["CATALOG"]).RootElement;
        var current = catalog.GetProperty("current").GetString()!;
        var listed = catalog.GetProperty("versions").EnumerateArray().ToDictionary(v => v.GetProperty("id").GetString()!, v => v.GetProperty("dir").GetString()!);
        var dir = listed[current];
        var folder = dir == "." ? "/pool/images/shop" : $"/pool/images/shop/{dir}";
        var hashes = await k.OutAsync($"cd {folder} && ls manifest.json >/dev/null && sha256sum data/* | awk '{{print $1}}' | sort");
        string Sorted(string h) => string.Join("\n", h.Split('\n').Where(l => l.Contains("data/", StringComparison.Ordinal)).Select(l => l.Split(' ')[0]).Order());
        var expected = dir == "." ? Sorted(v1Hashes) : Sorted(tplHashes);
        var complete = string.Join("\n", hashes.Split('\n').Order()) == expected;
        var unlisted = string.Join(' ', map["VERSIONS"].Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(v => !listed.ContainsKey(v)));
        var topUnlisted = map["TOPMANIFEST"].Length > 0 && !listed.ContainsValue(".");
        var text = $"current {current} ({dir}) complete {complete}; listed [{string.Join(", ", listed.Keys)}]; unlisted version folders [{unlisted}]; catalog.json.new {(map["NEW"].Length > 0 ? "present" : "absent")}; top-level manifest without a '.' entry {topUnlisted}; top-level data files {map["TOPDATA"]}; build folders [{map["BUILD"].Trim()}]";
        return new Probe(current, complete, unlisted, map["NEW"].Length > 0, topUnlisted, map["BUILD"].Trim(), text);
    }

    [IntegrationFormat2Fact]
    public async Task Spike_1_3_crash_matrix()
    {
        var world = fixture.World;
        var k = new SpikeKit(world, output);
        var mode = BranchKit.Parse(world.RunCli("status", "--format", "json").Out).GetProperty("pool").GetProperty("cloneMode").GetString();
        k.Log($"=== spike 1.3, clone mode {mode}, plain={world.IsPlain}");
        Assert.Equal(2, EngineWorld.RequestedPoolFormat);

        Assert.Equal(0, world.RunCli("image", "build", "shop", "--from-bak", fixture.ShopBackup).Exit);
        var id1 = JsonDocument.Parse(await k.OutAsync("cat /pool/images/shop/catalog.json")).RootElement.GetProperty("current").GetString()!;
        Assert.Equal(0, world.RunCli("image", "build", "n-tpl", "--from-bak", fixture.ShopBackup).Exit);
        await k.OutAsync("mkdir -p /pool/spike && rm -f /pool/images/n-tpl/catalog.json && mv /pool/images/n-tpl /pool/spike/tpl && sed -i 's/\"name\": *\"n-tpl\"/\"name\": \"shop\"/' /pool/spike/tpl/manifest.json && rm -f /pool/images/.ids/n-tpl && cp -a --reflink=auto /pool/images/shop /pool/spike/v1 && cp /pool/images/shop/catalog.json /pool/spike/catalog-v1.json");
        var v1Hashes = await k.HashesAsync("/pool/images/shop");
        var tplHashes = await k.HashesAsync("/pool/spike/tpl");
        Assert.Equal(0, world.RunCli("branch", "create", "bt", "--from", "shop").Exit);
        Assert.Equal(0, world.RunCli("branch", "create", "bc", "--from", "shop", "--copy").Exit);
        var rows = await k.CountAsync("bt", "SELECT COUNT(*) FROM dbo.Item");
        k.Log($"seed: v1 {id1}, branches bt (clone mode of the pool) and bc (--copy), rows {rows}");

        async Task ResetV1Async() => await k.OutAsync(
            "set -e; cd /pool/images/shop; rm -rf versions catalog.json.new data manifest.json /pool/build/bx; cp -a --reflink=auto /pool/spike/v1/data ./data; cp /pool/spike/v1/manifest.json ./manifest.json; cp /pool/spike/catalog-v1.json ./catalog.json; mkdir -p /pool/build/bx; rm -f /pool/images/.ids/n-tpl");

        async Task<(long Lock, long Restart)> KillAndRestartAsync(string script, SqlConnection writerLock)
        {
            var spid = await new SqlCommand("SELECT @@SPID", writerLock).ExecuteScalarAsync();
            var (exit, _, _) = await k.ShAsync(script);
            // The client of the killed writer is gone: the engine ends its session, which releases the session application lock.
            var sw = Stopwatch.StartNew();
            await k.SqlAsync("master", $"KILL {spid}");
            long locks;
            do
            {
                locks = await k.CountAsync("master", "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION'");
            }
            while (locks > 0 && sw.ElapsedMilliseconds < 5000);
            var lockMs = sw.ElapsedMilliseconds;
            Assert.Equal(0, locks);
            sw.Restart();
            var restart = await EngineWorld.DockerAsync("restart", "-t", "30", world.EngineName);
            Assert.Equal(0, restart.ExitCode);
            await k.WaitForLoginAsync();
            // The restart drops the Blob host entry the later Azurite tests of this shared engine rely on.
            await fixture.EnsureBlobHostAsync();
            _ = exit;
            return (lockMs, sw.ElapsedMilliseconds);
        }

        async Task<SqlConnection> HoldWriterLockAsync()
        {
            var c = await k.ConnectAsync();
            await using var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = N'sqlbranch:image:shop', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;", c);
            Assert.Equal(0, Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            return c;
        }

        async Task AssertBranchesAsync(string label)
        {
            foreach (var b in new[] { "bt", "bc" })
            {
                Assert.Equal(rows, await k.CountAsync(b, "SELECT COUNT(*) FROM dbo.Item"));
                Assert.Equal(1, await k.CountAsync("master", $"SELECT COUNT(*) FROM sys.databases WHERE name = N'{b}' AND state = 0"));
            }

            _ = label;
        }

        string PublicationScript(int kill) =>
            $"K={kill}; s() {{ if [ \"$K\" = \"$1\" ]; then kill -9 $$; fi; }}; cd /pool/images/shop; s 1; mkdir -p versions; mv -T /pool/build/bx/sealed versions/{Id2}; s 2; " +
            $"sync versions/{Id2} versions; s 3; printf %s '{Catalog(Id2, (id1, "."), (Id2, "versions/" + Id2))}' > catalog.json.new; s 4; sync catalog.json.new; s 5; " +
            "mv -f catalog.json.new catalog.json; s 6; sync .; s 7; rm -rf /pool/build/bx; s 8; true";

        var stepNames = new[]
        {
            "", "before the version-folder move", "after the move, before its flush", "after the folder flush, before the catalog temp file",
            "catalog temp file written, not flushed", "temp file flushed, before the rename", "after the catalog rename, before the directory flush",
            "after the directory flush, before build-folder cleanup", "after cleanup (complete, control)",
        };

        k.Log("--- publication kill points (writer holds sqlbranch:image:shop in a session; killed, session ended, engine restarted)");
        for (var kill = 1; kill <= 9; kill++)
        {
            await ResetV1Async();
            await k.OutAsync("cp -a --reflink=auto /pool/spike/tpl /pool/build/bx/sealed");
            await using var writer = await HoldWriterLockAsync();
            var (lockMs, restartMs) = await KillAndRestartAsync(PublicationScript(kill), writer);
            var probe = await ProbeAsync(k, v1Hashes, tplHashes);
            var expectCurrent = kill <= 5 ? id1 : Id2;
            k.Log($"[publish kill {kill}: {stepNames[Math.Min(kill, 8)]}] lock free {lockMs} ms after session end; engine restart to login {restartMs} ms; {probe.Text}");
            Assert.True(probe.CurrentComplete);
            Assert.Equal(expectCurrent, probe.CurrentId);
            await AssertBranchesAsync("publish");
            var status = world.RunCli("status", "--format", "json");
            var listed = world.RunCli("image", "list", "--format", "json");
            k.Log($"    status exit {status.Exit} mismatches {BranchKit.Parse(status.Out).GetProperty("mismatches").GetRawText().Replace("\n", " ")}; image list exit {listed.Exit}, shop version {JsonDocument.Parse(listed.Out).RootElement.GetProperty("images").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "shop").GetProperty("version").GetString()}");

            // The next writer's cleanup: only unlisted version folders, catalog.json.new and its own build folder.
            var catalog = JsonDocument.Parse(await k.OutAsync("cat /pool/images/shop/catalog.json")).RootElement;
            var listedIds = catalog.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("id").GetString()!).ToHashSet();
            foreach (var folder in (await k.OutAsync("ls /pool/images/shop/versions 2>/dev/null; true")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(f => !listedIds.Contains(f)))
            {
                await k.OutAsync($"rm -rf /pool/images/shop/versions/{folder}");
            }

            await k.OutAsync("rm -f /pool/images/shop/catalog.json.new; rm -rf /pool/build/bx");
            var cleaned = await ProbeAsync(k, v1Hashes, tplHashes);
            k.Log($"    after the next writer's cleanup: {cleaned.Text}");
            Assert.True(cleaned.CurrentComplete);
            Assert.Equal(string.Empty, cleaned.Unlisted);
            Assert.False(cleaned.HasNew);
        }

        // Prune of the first version (dir "."): v1 at ".", v2 nested and current.
        string FirstPruneScript(int kill) =>
            $"K={kill}; s() {{ if [ \"$K\" = \"$1\" ]; then kill -9 $$; fi; }}; cd /pool/images/shop; s 1; printf %s '{Catalog(Id2, (Id2, "versions/" + Id2))}' > catalog.json.new; s 2; sync catalog.json.new; s 3; " +
            "mv -f catalog.json.new catalog.json; sync .; s 4; n=0; for f in data/*; do rm -f \"$f\"; n=$((n+1)); [ \"$n\" = 1 ] && s 5; done; rmdir data; s 6; rm -f manifest.json; s 7; true";
        var pruneSteps = new[]
        {
            "", "before the catalog rewrite", "temp catalog written", "temp catalog flushed, before rename", "after the rename (version unlisted), before any unlink",
            "after the first data file unlinked", "all data files and data/ removed, manifest left", "manifest removed (complete)", "control, no kill",
        };
        k.Log("--- first-version prune kill points (dir \".\")");
        for (var kill = 1; kill <= 8; kill++)
        {
            await ResetV1Async();
            await k.OutAsync($"set -e; cd /pool/images/shop; mkdir -p versions; cp -a --reflink=auto /pool/spike/tpl versions/{Id2}; printf %s '{Catalog(Id2, (id1, "."), (Id2, "versions/" + Id2))}' > catalog.json");
            await using var writer = await HoldWriterLockAsync();
            var (lockMs, restartMs) = await KillAndRestartAsync(FirstPruneScript(kill), writer);
            var probe = await ProbeAsync(k, v1Hashes, tplHashes);
            k.Log($"[prune '.' kill {kill}: {pruneSteps[kill]}] lock free {lockMs} ms; restart {restartMs} ms; {probe.Text}");
            Assert.True(probe.CurrentComplete);
            await AssertBranchesAsync("prune first");
            // The next replacement leaves first-version leftovers alone; only the next prune finishes them.
            var topBefore = await k.OutAsync("cd /pool/images/shop; ls manifest.json data 2>/dev/null | tr '\\n' ' '; true");
            if (probe.TopManifestUnlisted)
            {
                await k.OutAsync("cd /pool/images/shop; rm -f data/*; rmdir data 2>/dev/null; rm -f manifest.json; true");
                var finished = await ProbeAsync(k, v1Hashes, tplHashes);
                Assert.False(finished.TopManifestUnlisted);
                k.Log($"    first-version leftovers [{topBefore.Trim()}] finished by the simulated next prune: {finished.Text}");
            }
        }

        // Prune of a nested version: v1 ".", v2 nested, v3 nested and current; prune v2.
        string NestedPruneScript(int kill) =>
            $"K={kill}; s() {{ if [ \"$K\" = \"$1\" ]; then kill -9 $$; fi; }}; cd /pool/images/shop; s 1; printf %s '{Catalog(Id3, (id1, "."), (Id3, "versions/" + Id3))}' > catalog.json.new; s 2; sync catalog.json.new; " +
            $"mv -f catalog.json.new catalog.json; sync .; s 3; n=0; for f in versions/{Id2}/data/*; do rm -f \"$f\"; n=$((n+1)); [ \"$n\" = 1 ] && s 4; done; rmdir versions/{Id2}/data; rm -f versions/{Id2}/manifest.json; rmdir versions/{Id2}; s 5; true";
        k.Log("--- nested-version prune kill points");
        for (var kill = 1; kill <= 6; kill++)
        {
            await ResetV1Async();
            await k.OutAsync($"set -e; cd /pool/images/shop; mkdir -p versions; cp -a --reflink=auto /pool/spike/tpl versions/{Id2}; cp -a --reflink=auto /pool/spike/tpl versions/{Id3}; printf %s '{Catalog(Id3, (id1, "."), (Id2, "versions/" + Id2), (Id3, "versions/" + Id3))}' > catalog.json");
            await using var writer = await HoldWriterLockAsync();
            var (lockMs, restartMs) = await KillAndRestartAsync(NestedPruneScript(kill), writer);
            var probe = await ProbeAsync(k, v1Hashes, tplHashes);
            k.Log($"[prune nested kill {kill}] lock free {lockMs} ms; restart {restartMs} ms; {probe.Text}");
            Assert.True(probe.CurrentComplete);
            await AssertBranchesAsync("prune nested");
            foreach (var folder in probe.Unlisted.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                await k.OutAsync($"rm -rf /pool/images/shop/versions/{folder}");
            }

            Assert.Equal(string.Empty, (await ProbeAsync(k, v1Hashes, tplHashes)).Unlisted);
        }

        // Surviving branches after the first version's files are gone for good.
        await ResetV1Async();
        await k.OutAsync($"set -e; cd /pool/images/shop; mkdir -p versions; cp -a --reflink=auto /pool/spike/tpl versions/{Id2}; printf %s '{Catalog(Id2, (Id2, "versions/" + Id2))}' > catalog.json; rm -f data/* manifest.json; rmdir data");
        await AssertBranchesAsync("final");
        await using (var c = await k.ConnectAsync("bt"))
        {
            await new SqlCommand("INSERT dbo.Item (Id, Name) VALUES (999999, N'x'); DELETE dbo.Item WHERE Id = 999999;", c).ExecuteNonQueryAsync();
        }

        k.Log($"[branches after the first version is deleted] bt and bc both read {rows} rows and bt takes a write (clone mode {mode})");

        Assert.Equal(0, world.RunCli("branch", "rm", "bt").Exit);
        Assert.Equal(0, world.RunCli("branch", "rm", "bc").Exit);
        Assert.Equal(0, world.RunCli("image", "rm", "shop", "--force").Exit);
        await k.OutAsync("rm -rf /pool/images/shop /pool/images/.ids/shop /pool/spike /pool/build/bx");
    }
}
