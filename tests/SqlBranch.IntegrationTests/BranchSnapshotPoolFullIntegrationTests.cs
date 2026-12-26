using System.Globalization;
using SqlBranch.Core;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Secrets;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// A pool that fills up during a snapshot (task 2.7). Each test has an engine and a bounded pool of its own: a copy-mode
/// pool of 1 GiB (ext4, no reflink) for the copy, and a thin pool for the attach.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BranchSnapshotPoolFullIntegrationTests(ITestOutputHelper output)
{
    [IntegrationTheory]
    [InlineData(EngineWorld.EngineImage)]
    [InlineData(SnapshotFixture.Image2025)]
    public async Task A_pool_that_fills_up_during_the_copy_is_cleaned_up(string engineImage)
    {
        await using var world = new EngineWorld(plain: false);
        var paths = world.Paths;
        var format = await EngineWorld.DockerAsync("run", "--rm", "-v", $"{paths.Root}:{paths.Root}",
            ManagedPool.HelperImage, "sh", "-ec", $"truncate -s 1G '{paths.PoolFile}' && mkfs.ext4 -q -m 0 '{paths.PoolFile}'");
        Assert.True(format.ExitCode == 0, format.StdErr);
        await new ManagedPool(world.Runtime, paths).MountAsync(CancellationToken.None);
        world.Environment["SQLBRANCH_POOL_BACKEND"] = "plain";
        world.Environment["SQLBRANCH_POOL"] = paths.MountPoint + "/pool";

        await RunAsync(world, engineImage, "copy", fillAfter: "build-folder", keep: 2L << 20);
    }

    [IntegrationTheory]
    [InlineData(EngineWorld.EngineImage)]
    [InlineData(SnapshotFixture.Image2025)]
    public async Task A_pool_that_fills_up_during_the_attach_is_cleaned_up(string engineImage)
    {
        await using var world = new EngineWorld("2GB", plain: false);

        await RunAsync(world, engineImage, "thin", fillAfter: "clone", keep: 256L << 10);
    }

    private async Task RunAsync(EngineWorld world, string engineImage, string mode, string fillAfter, long keep)
    {
        world.Environment["SQLBRANCH_ENGINE_IMAGE"] = engineImage;
        var init = world.RunCli("init");
        Assert.True(init.Exit == 0, init.Out + init.Err);
        var scripts = Directory.CreateTempSubdirectory("sqlbranch-it-snapshot-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(scripts.FullName, "001_schema.sql"), "CREATE TABLE dbo.t (id int NOT NULL);");
            var built = world.RunCli("image", "build", "shop", "--from-scripts", scripts.FullName, "--format", "json");
            Assert.True(built.Exit == 0, built.Out + built.Err);
        }
        finally
        {
            scripts.Delete(recursive: true);
        }

        var created = world.RunCli("branch", "create", "dev1", "--from", "shop", "--format", "json");
        Assert.True(created.Exit == 0, created.Out + created.Err);
        var status = BranchKit.Parse(world.RunCli("status", "--format", "json").Out);
        Assert.Equal(mode, status.GetProperty("pool").GetProperty("cloneMode").GetString());

        var builder = new ImageBuilder(world.Runtime, new SqlClientEngineConnector(), new SecretRedactor(), world.EngineName)
        {
            AfterStep = async (step, _) =>
            {
                if (step == fillAfter)
                {
                    var fill = await EngineWorld.DockerAsync("exec", "--user", "0", world.EngineName, "sh", "-c",
                        "a=$(df -B1 --output=avail /pool | tail -n 1); fallocate -l $((a - " + keep.ToString(CultureInfo.InvariantCulture) +
                        ")) /pool/test-reservation; df -B1 --output=avail /pool | tail -n 1");
                    output.WriteLine($"Free after the fill: {fill.StdOut.Trim()} {fill.StdErr.Trim()}");
                }
            },
        };
        var pool = await world.FindPoolAsync();

        var error = await Assert.ThrowsAsync<SqlBranchException>(
            () => builder.BuildAsync(pool, world.Port, ImageBuildRequest.Snapshot("dev1", "base1"), CancellationToken.None));

        output.WriteLine($"{error.Code.Code}: {error.Message}");
        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        var freed = await EngineWorld.DockerAsync("exec", "--user", "0", world.EngineName, "rm", "-f", "/pool/test-reservation");
        Assert.True(freed.ExitCode == 0, freed.StdErr);

        var list = world.RunCli("image", "list", "--format", "json");
        Assert.DoesNotContain("\"base1\"", list.Out, StringComparison.Ordinal);
        var after = world.RunCli("status", "--format", "json");
        output.WriteLine(after.Out);
        Assert.Equal(0, after.Exit);
        await using var session = await new SqlClientEngineConnector().ConnectAsync(world.Endpoint, world.Password, CancellationToken.None);
        Assert.Equal("ONLINE", await session.ScalarAsync("SELECT state_desc FROM sys.databases WHERE name = N'dev1'", CancellationToken.None));
        Assert.Equal(0, await session.ScalarAsync(
            "SELECT CAST(DATABASEPROPERTYEX(N'dev1', 'IsDatabaseSuspendedForSnapshotBackup') AS int)", CancellationToken.None));
        await session.ExecuteAsync("INSERT dev1.dbo.t VALUES (1)", CancellationToken.None);
    }
}
