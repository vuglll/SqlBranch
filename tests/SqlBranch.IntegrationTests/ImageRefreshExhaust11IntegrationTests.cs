using System.Globalization;
using System.Text.Json;
using SqlBranch.Core.Pools;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Spike 1.1 of <c>add-image-refresh</c>, the parts that need a pool of their own: exhaustion of a bounded copy pool (an ext4 file
/// mounted in the container host, as <c>ScriptPoolFullIntegrationTests</c> does) and, once, exhaustion of the outer disk under a
/// loop-xfs pool file. Everything lives in a world of its own and is removed at the end.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ImageRefreshExhaust11IntegrationTests(ITestOutputHelper output)
{
    private static async Task<string> MakeMedBackupAsync(SpikeKit k, string folder)
    {
        await k.SqlAsync("master", "CREATE DATABASE [Med]; ALTER DATABASE [Med] SET RECOVERY SIMPLE");
        await k.SqlAsync("Med", "CREATE TABLE dbo.Item (Id int NOT NULL PRIMARY KEY, Pad varchar(7000) NOT NULL); " +
            "DECLARE @i int = 0; WHILE @i < 20000 BEGIN INSERT dbo.Item (Id, Pad) SELECT TOP (5000) @i + ROW_NUMBER() OVER (ORDER BY (SELECT 1)), REPLICATE('x', 7000) FROM sys.all_objects a CROSS JOIN sys.all_objects b; SET @i += 5000; END");
        await k.SqlAsync("master", "BACKUP DATABASE [Med] TO DISK = N'/tmp/med.bak' WITH INIT, COMPRESSION");
        var host = Path.Combine(folder, "med.bak");
        var copy = await EngineWorld.DockerAsync("cp", $"{k.World.EngineName}:/tmp/med.bak", host);
        Assert.True(copy.ExitCode == 0, copy.StdErr);
        await k.OutAsync("rm -f /tmp/med.bak");
        await k.SqlAsync("master", "DROP DATABASE [Med]");
        return host;
    }

    private static async Task<string> MakeShopBackupAsync(SpikeKit k, string folder)
    {
        await k.SqlAsync("master", "CREATE DATABASE [Shop]");
        await k.SqlAsync("Shop", "CREATE TABLE dbo.Item (Id int NOT NULL PRIMARY KEY, Name nvarchar(50) NOT NULL); INSERT dbo.Item SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), N'item' FROM sys.all_objects");
        await k.SqlAsync("master", "BACKUP DATABASE [Shop] TO DISK = N'/tmp/shop.bak' WITH INIT");
        var host = Path.Combine(folder, "shop.bak");
        Assert.Equal(0, (await EngineWorld.DockerAsync("cp", $"{k.World.EngineName}:/tmp/shop.bak", host)).ExitCode);
        await k.OutAsync("rm -f /tmp/shop.bak");
        await k.SqlAsync("master", "DROP DATABASE [Shop]");
        return host;
    }

    private static async Task ExhaustionMatrixAsync(SpikeKit k, string shopBak, string medBak, string scriptsFolder)
    {
        var world = k.World;
        Assert.Equal(0, world.RunCli("image", "build", "shop", "--from-bak", shopBak).Exit);
        Assert.Equal(0, world.RunCli("branch", "create", "b2", "--from", "shop").Exit);
        var rows = await k.CountAsync("b2", "SELECT COUNT(*) FROM dbo.Item");
        var hashes = await k.HashesAsync("/pool/images/shop");
        k.Log($"retained version shop with branch b2 ({rows} rows); free {SpikeKit.Mib(await k.FreeAsync())} MiB");

        async Task ReserveAsync(long leave)
        {
            var free = await k.FreeAsync();
            await k.OutAsync($"fallocate -l {(free - leave).ToString(CultureInfo.InvariantCulture)} /pool/test-reservation", root: true);
            k.Log($"  pool filled to {SpikeKit.Mib(await k.FreeAsync())} MiB free");
        }

        async Task CheckAsync(string label, (int Exit, string Out, string Err, TimeSpan Elapsed) run)
        {
            await k.OutAsync("rm -f /pool/test-reservation", root: true);
            string code = "?", message;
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

            var left = await k.OutAsync("ls -A /pool/build 2>/dev/null | tr '\\n' ' '");
            var same = hashes == await k.HashesAsync("/pool/images/shop");
            var now = await k.CountAsync("b2", "SELECT COUNT(*) FROM dbo.Item");
            var status = world.RunCli("status", "--format", "json");
            k.Log($"[exhaust: {label}] exit {run.Exit}, code {code}, {run.Elapsed.TotalSeconds:F1} s; build folders left '{left}'; old version checksums unchanged {same}; b2 rows {now} (was {rows}); status exit {status.Exit}");
            k.Log($"    message: {message[..Math.Min(300, message.Length)]}");
            Assert.Equal(1, run.Exit);
            Assert.True(same);
            Assert.Equal(rows, now);
        }

        await ReserveAsync(1L << 20);
        await CheckAsync("before staging (less free than the backup), local backup", world.RunCli("image", "build", "x-stage0", "--from-bak", medBak, "--format", "json"));
        await ReserveAsync(20L << 20);
        await CheckAsync("before staging, local backup", world.RunCli("image", "build", "x-stage", "--from-bak", medBak, "--format", "json"));
        await ReserveAsync(60L << 20);
        await CheckAsync("before restore, local backup (staged copy fits, restore does not)", world.RunCli("image", "build", "x-restore", "--from-bak", medBak, "--format", "json"));
        await ReserveAsync(90L << 20);
        await CheckAsync("during growth, post-script", world.RunCli("image", "build", "x-grow", "--from-bak", shopBak, "--post-script", Path.Combine(scriptsFolder, "grow.sql"), "--format", "json"));
        Assert.Equal(0, world.RunCli("branch", "rm", "b2").Exit);
        Assert.Equal(0, world.RunCli("image", "rm", "shop", "--force").Exit);
    }

    [IntegrationFact]
    public async Task Spike_1_1_bounded_copy_pool_exhaustion()
    {
        await using var world = new EngineWorld(plain: false);
        var k = new SpikeKit(world, output);
        var folder = Directory.CreateTempSubdirectory("sqlbranch-it-spike-");
        try
        {
            var paths = world.Paths;
            var format = await EngineWorld.DockerAsync("run", "--rm", "-v", $"{paths.Root}:{paths.Root}", ManagedPool.HelperImage, "sh", "-ec",
                $"truncate -s 1500M '{paths.PoolFile}' && mkfs.ext4 -q -m 0 '{paths.PoolFile}'");
            Assert.True(format.ExitCode == 0, format.StdErr);
            await new ManagedPool(world.Runtime, paths).MountAsync(CancellationToken.None);
            world.Environment["SQLBRANCH_POOL_BACKEND"] = "plain";
            world.Environment["SQLBRANCH_POOL"] = paths.MountPoint + "/pool";
            var init = world.RunCli("init");
            Assert.True(init.Exit == 0, init.Out + init.Err);
            var mode = BranchKit.Parse(world.RunCli("status", "--format", "json").Out).GetProperty("pool").GetProperty("cloneMode").GetString();
            k.Log($"=== spike 1.1 bounded copy pool (ext4 file of 1500 MiB under a plain pool), clone mode {mode}");
            Assert.Equal("copy", mode);
            var shop = await MakeShopBackupAsync(k, folder.FullName);
            var med = await MakeMedBackupAsync(k, folder.FullName);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "grow.sql"),
                "CREATE TABLE dbo.Grow (v char(7000) NOT NULL);\nGO\nINSERT dbo.Grow SELECT TOP (20000) REPLICATE('y', 7000) FROM sys.all_objects a CROSS JOIN sys.all_objects b;\nGO\n");
            await ExhaustionMatrixAsync(k, shop, med, folder.FullName);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [IntegrationThinFact]
    public async Task Spike_1_1_outer_disk_exhaustion_under_a_loop_xfs_pool_file()
    {
        SkipTestException.UnlessManagedRequested();
        // The pool file lives on a small ext4 file mounted at the world's managed folder, so "the disk under the pool file" is small and
        // can be filled without touching the host disk.
        await using var world = new EngineWorld("1600MB", plain: false);
        var k = new SpikeKit(world, output);
        var paths = world.Paths;
        var image = $"{ManagedPaths.DefaultRoot}/outer-{world.Id}.img";
        var folder = Directory.CreateTempSubdirectory("sqlbranch-it-spike-");
        var mounted = false;
        async Task HelperAsync(string script) => Assert.Equal(0, (await EngineWorld.DockerAsync("run", "--rm", "--privileged", "--pid=host",
            "-v", $"{ManagedPaths.DefaultRoot}:{ManagedPaths.DefaultRoot}", ManagedPool.HelperImage, "sh", "-ec", script)).ExitCode);
        try
        {
            await HelperAsync($"truncate -s 2000M '{image}' && mkfs.ext4 -q -m 0 '{image}' && mkdir -p '{paths.Root}' && nsenter -t 1 -m -- mount -o loop '{image}' '{paths.Root}'");
            mounted = true;
            var init = world.RunCli("init");
            Assert.True(init.Exit == 0, init.Out + init.Err);
            var mode = BranchKit.Parse(world.RunCli("status", "--format", "json").Out).GetProperty("pool").GetProperty("cloneMode").GetString();
            k.Log($"=== spike 1.1 outer disk: loop-xfs pool file 1600 MiB (sparse) on a 2000 MiB ext4 file, clone mode {mode}");
            SkipTestException.ThinRequired(mode!);
            var shop = await MakeShopBackupAsync(k, folder.FullName);
            var med = await MakeMedBackupAsync(k, folder.FullName);
            Assert.Equal(0, world.RunCli("image", "build", "shop", "--from-bak", shop).Exit);
            Assert.Equal(0, world.RunCli("branch", "create", "b2", "--from", "shop").Exit);
            var rows = await k.CountAsync("b2", "SELECT COUNT(*) FROM dbo.Item");
            var hashes = await k.HashesAsync("/pool/images/shop");
            // Give the space of the dropped setup databases back to the outer disk, so that the build below cannot reuse it.
            await HelperAsync($"nsenter -t 1 -m -- fstrim '{paths.MountPoint}'");
            var outerFree = long.Parse((await EngineWorld.DockerAsync("run", "--rm", "-v", $"{paths.Root}:{paths.Root}", ManagedPool.HelperImage, "sh", "-c",
                $"df -B1 --output=avail '{paths.Root}' | tail -n 1")).StdOut.Trim(), CultureInfo.InvariantCulture);
            var poolFree = await k.FreeAsync();
            var allocated = (await EngineWorld.DockerAsync("run", "--rm", "-v", $"{paths.Root}:{paths.Root}", ManagedPool.HelperImage, "sh", "-c",
                $"du -B1 '{paths.PoolFile}' | cut -f1")).StdOut.Trim();
            k.Log($"before: outer free {SpikeKit.Mib(outerFree)} MiB, pool file allocated {SpikeKit.Mib(long.Parse(allocated, CultureInfo.InvariantCulture))} MiB, pool free (logical) {SpikeKit.Mib(poolFree)} MiB");
            // Leave 60 MiB of real space below the pool file.
            await HelperAsync($"fallocate -l {(outerFree - (60L << 20)).ToString(CultureInfo.InvariantCulture)} '{paths.Root}/hog'");
            var run = world.RunCli("image", "build", "outer", "--from-bak", med, "--format", "json");
            string code = "?", message;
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

            k.Log($"[outer disk full during build] exit {run.Exit}, code {code}, {run.Elapsed.TotalSeconds:F1} s");
            k.Log($"    message: {message[..Math.Min(400, message.Length)]}");
            var poolState = await k.ShAsync("touch /pool/probe-write && rm -f /pool/probe-write && echo writable");
            k.Log($"    pool write probe: exit {poolState.Exit} {poolState.Out} {poolState.Err}");
            var dmesg = await EngineWorld.DockerAsync("run", "--rm", "--privileged", "--pid=host", ManagedPool.HelperImage, "sh", "-c", "nsenter -t 1 -m -- dmesg 2>/dev/null | grep -i -E 'xfs|loop|I/O error' | tail -n 8");
            k.Log($"    kernel log (xfs/loop lines): {dmesg.StdOut.Replace("\n", " | ")}");
            var left = await k.ShAsync("ls -A /pool/build 2>/dev/null | tr '\\n' ' '");
            k.Log($"    build folders left '{left.Out}' (exit {left.Exit} {left.Err})");
            // Give the space back and see what state the old version and the branch are in.
            await HelperAsync($"rm -f '{paths.Root}/hog'");
            var same = (await k.ShAsync($"cd /pool/images/shop && sha256sum $(ls manifest.json catalog.json 2>/dev/null) data/* 2>/dev/null | sort -k2")).Out == hashes;
            string branchRead;
            try
            {
                branchRead = (await k.CountAsync("b2", "SELECT COUNT(*) FROM dbo.Item")).ToString(CultureInfo.InvariantCulture);
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                branchRead = "error: " + ex.Message[..Math.Min(120, ex.Message.Length)];
            }

            var status = world.RunCli("status", "--format", "json");
            k.Log($"    after freeing the outer disk: old version checksums unchanged {same}; b2 read {branchRead} (was {rows}); status exit {status.Exit}");
            Assert.Equal(1, run.Exit);
        }
        finally
        {
            world.RunCli("teardown", "--force");

            if (mounted)
            {
                await world.DisposeAsync();
                await HelperAsync($"(nsenter -t 1 -m -- umount '{paths.Root}' || nsenter -t 1 -m -- umount -l '{paths.Root}'); nsenter -t 1 -m -- rmdir '{paths.Root}' 2>/dev/null || true; rm -f '{image}'");
            }

            folder.Delete(recursive: true);
        }
    }
}
