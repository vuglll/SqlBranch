using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Images;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Tests.Fakes;

/// <summary>The copy and the builder of <see cref="SnapshotWorld"/>.</summary>
internal sealed partial class SnapshotWorld
{
    /// <summary>The worker of the copy; null copies with exit code 0.</summary>
    public Func<ContainerResult>? Copy { get; set; }

    public IReadOnlyList<string> CopyCommand { get; private set; } = [];

    public bool CopyStops { get; set; } = true;

    public ImageBuilder Builder(Func<string, CancellationToken, Task>? afterStep = null, TimeProvider? time = null) =>
        new(World.World.Runtime, Connector, World.World.Redactor, time: time, newId: () => "7f3a")
        {
            AfterStep = afterStep,
            Progress = ProgressLines.Add,
        };

    public async Task<ImageBuildResult> SnapshotAsync(
        ImageBuilder? builder = null, string image = "base1", CancellationToken cancellationToken = default)
    {
        var pool = await new Core.Engine.PoolFinder(World.World.Runtime, ManagedPaths.Default, _ => true).RequireAsync(
            World.World.Services().LoadSettings(null), "/home/u/.sqlbranch/pool", CancellationToken.None);
        return await (builder ?? Builder()).BuildAsync(pool, 14330, ImageBuildRequest.Snapshot(Branch, image), cancellationToken);
    }

    partial void HookCopy()
    {
        var exec = World.World.Runtime.ExecHandler;
        World.World.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            if (script.StartsWith("echo $$", StringComparison.Ordinal))
            {
                CopyCommand = command;
                World.Timeline.Add("copy");
                return Copy?.Invoke() ?? FakeContainerRuntime.Ok();
            }

            if (script == SnapshotCopy.StopScript)
            {
                World.Timeline.Add("stop");
                return FakeContainerRuntime.Ok(CopyStops ? "SQLBRANCH_COPY=gone" : "SQLBRANCH_COPY=running");
            }

            return exec(container, command);
        };
    }
}
