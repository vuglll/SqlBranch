using System.Text.Json;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Secrets;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The scenario "Leftover temporary file that belongs to root": an upgrade that was killed between the write of the final
/// credentials to the temporary file and the rename. The engine folder gets the protection of design D1 by hand, so the
/// engine's user, which runs the upgrade's cleanup, cannot delete root's file. A folder shared from macOS does not enforce
/// that, so on Docker Desktop the copy pool is the Docker volume that <c>auto</c> falls back to, on the VM's own disk.
/// </summary>
internal static class CredentialsLeftoverScenario
{
    public static async Task RunAsync(bool plain, string cloneMode, ITestOutputHelper output)
    {
        var desktop = (await new DockerRuntime(new SystemProcessRunner(), new SecretRedactor()).GetInfoAsync(CancellationToken.None)).IsDockerDesktop;
        var volume = plain && desktop;
        // 16 MB is too small for an XFS file system, so auto gives up on the managed pool and uses the volume.
        await using var world = new EngineWorld(poolSize: volume ? "16MB" : "2GB", plain: plain && !volume, keepFormat1: true);
        if (volume)
        {
            world.Environment["SQLBRANCH_POOL_BACKEND"] = "auto";
        }

        var location = volume ? new PoolLocation(PoolKind.Volume, world.PoolVolume) : world.Location;
        Json(world, output, "init");
        Assert.Equal(cloneMode, Json(world, output, "status").GetProperty("pool").GetProperty("cloneMode").GetString());

        var startedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var running = CredentialsFile.Format2(world.Password, new UpgradeRecord(startedAt, UpgradeRecord.Running));
        var done = CredentialsFile.Format2(world.Password, new UpgradeRecord(startedAt, UpgradeRecord.Done));
        await EngineCredentials.WriteFileAsync(world.Runtime, EngineWorld.EngineImage, location, running, CancellationToken.None);
        var killed = await PoolWork.RunAsync(world.Runtime, EngineWorld.EngineImage, location,
            "umask 077; cat > /pool/engine/credentials.json.new && chown 0:0 /pool/engine/credentials.json.new && " +
            "chown 0:10001 /pool/engine && chmod 1775 /pool/engine",
            readOnly: false, CancellationToken.None, stdin: done.ToJson());
        Assert.True(killed.Succeeded, killed.StdErr);
        Assert.Equal("600 0:0", await StatAsync(world, "/pool/engine/credentials.json.new"));
        var refused = await world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", "rm -f /pool/engine/credentials.json.new"], CancellationToken.None);
        Assert.False(refused.Succeeded, "The engine's user deleted root's file, so this pool does not show the scenario.");

        Json(world, output, "pool", "upgrade", "--yes");

        var left = await world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", "test -e /pool/engine/credentials.json.new"], CancellationToken.None);
        Assert.Equal(1, left.ExitCode);
        Assert.Equal("600 0:0", await StatAsync(world, "/pool/engine/credentials.json"));
        var read = await world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", "cat /pool/engine/credentials.json > /dev/null"], CancellationToken.None);
        Assert.False(read.Succeeded, "The engine's user read the credentials file.");
        Assert.Equal(2, Json(world, output, "status").GetProperty("poolFormat").GetInt32());
    }

    private static async Task<string> StatAsync(EngineWorld world, string path) =>
        (await world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", $"stat -c '%a %u:%g' {path}"], CancellationToken.None)).StdOut.Trim();

    private static JsonElement Json(EngineWorld world, ITestOutputHelper output, params string[] args)
    {
        var run = world.RunCli([.. args, "--format", "json"]);
        output.WriteLine(run.Out + run.Err);
        Assert.True(run.Exit == 0, run.Out + run.Err);
        return JsonDocument.Parse(run.Out).RootElement.Clone();
    }
}

[Trait("Category", "Integration")]
public sealed class CredentialsLeftoverThinIntegrationTests(ITestOutputHelper output)
{
    [IntegrationThinFact]
    public async Task An_upgrade_rerun_gets_past_a_temporary_credentials_file_of_root_in_a_thin_pool()
    {
        SkipTestException.UnlessManagedRequested();
        await CredentialsLeftoverScenario.RunAsync(plain: false, "thin", output);
    }
}

[Trait("Category", "Integration")]
public sealed class CredentialsLeftoverCopyIntegrationTests(ITestOutputHelper output)
{
    [IntegrationFact]
    public async Task An_upgrade_rerun_gets_past_a_temporary_credentials_file_of_root_in_a_copy_pool() =>
        await CredentialsLeftoverScenario.RunAsync(plain: true, "copy", output);
}
