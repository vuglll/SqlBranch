using SqlBranch.Core.Containers;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Secrets;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// A test engine on a pool whose storage enforces file ownership, in either clone mode: the managed XFS pool (thin), or
/// for copy mode a plain folder on Linux and, on Docker Desktop, the Docker volume that <c>auto</c> falls back to. A folder
/// shared from macOS into Docker Desktop enforces no ownership, so it cannot show how the password file is protected.
/// </summary>
internal sealed record OwnershipPool(EngineWorld World, PoolLocation Location) : IAsyncDisposable
{
    public static async Task<bool> IsDockerDesktopAsync() =>
        (await new DockerRuntime(new SystemProcessRunner(), new SecretRedactor()).GetInfoAsync(CancellationToken.None)).IsDockerDesktop;

    public static async Task<OwnershipPool> CreateAsync(bool copy, bool keepFormat1 = false)
    {
        var volume = copy && await IsDockerDesktopAsync();

        // 16 MB is too small for an XFS file system, so auto gives up on the managed pool and uses the volume.
        var world = new EngineWorld(poolSize: volume ? "16MB" : "2GB", plain: copy && !volume, keepFormat1: keepFormat1);
        if (volume)
        {
            world.Environment["SQLBRANCH_POOL_BACKEND"] = "auto";
        }

        return new OwnershipPool(world, volume ? new PoolLocation(PoolKind.Volume, world.PoolVolume) : world.Location);
    }

    public ValueTask DisposeAsync() => World.DisposeAsync();
}
