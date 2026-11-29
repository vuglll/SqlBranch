using SqlBranch.Core.Containers;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Engine;

/// <summary>The unfinished-upgrade fence for commands that change pool contents.</summary>
internal static class PoolUpgradeGuard
{
    internal static bool IsFinishedFormat2(CredentialsFile? credentials) =>
        credentials is { Format: >= 2 } && credentials.Upgrade is not { State: UpgradeRecord.Running };

    internal static void RequireFormat2(CredentialsFile credentials)
    {
        if (credentials.Format < 2)
        {
            throw new SqlBranchException(ErrorCodes.PoolUpgradeRequired,
                "This command requires pool format 2. Run 'sqlbranch pool upgrade --yes' to upgrade the pool. " +
                "SqlBranch 0.2.x tools cannot use an upgraded pool.");
        }
    }

    internal static SqlBranchException RefreshNotImplemented(string operation) =>
        new(ErrorCodes.OperationFailed, $"{operation} is not implemented yet. Nothing was changed.");

    internal static async Task RequireWritableAsync(CredentialsFile credentials, IEngineSession session, CancellationToken cancellationToken)
    {
        if (credentials.Upgrade is not { State: UpgradeRecord.Running })
        {
            return;
        }

        var running = await EngineLocks.IsHeldWithoutTakingAsync(session, EngineLocks.PoolUpgrade, cancellationToken).ConfigureAwait(false);
        throw new SqlBranchException(ErrorCodes.PoolUpgradeRequired,
            (running ? "A pool upgrade is running." : "The pool upgrade did not finish.") +
            " Commands that change images or branches are refused until it finishes. Run 'sqlbranch pool upgrade --yes' to finish it.");
    }

    /// <summary>
    /// The re-read of the pool format after a command's locks (design D8): reads the credentials again through the engine and
    /// exits 3 <c>pool_upgrade_required</c> when an upgrade is unfinished or running. Returns the fresh file, so the command acts on
    /// the format it has now, not on the one it read before it locked.
    /// </summary>
    internal static async Task<CredentialsFile> RecheckAsync(
        IContainerRuntime runtime, string engineName, string engineImage, PoolLocation pool, IEngineSession session, CancellationToken cancellationToken)
    {
        var fresh = await EngineCredentials.ReadThroughEngineAsync(runtime, engineName, engineImage, pool, cancellationToken).ConfigureAwait(false)
            ?? throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The engine credentials are missing from {pool}. Run 'sqlbranch teardown --force' and 'sqlbranch init' to start again.");
        await RequireWritableAsync(fresh, session, cancellationToken).ConfigureAwait(false);
        return fresh;
    }

    /// <summary>
    /// The re-read of a build or import just before it publishes (design D6 step 2). True on a finished format 2: the image is
    /// published through the catalog. False on format 1 and during an unfinished or running upgrade: the image is written in the
    /// format-1 layout (manifest last) and a later command adopts it (D7). It never refuses: the build already holds its image lock
    /// and has done its work.
    /// </summary>
    internal static async Task<bool> PublishesThroughCatalogAsync(
        IContainerRuntime runtime, string engineName, string engineImage, PoolLocation pool, CancellationToken cancellationToken)
    {
        var fresh = await EngineCredentials.ReadThroughEngineAsync(runtime, engineName, engineImage, pool, cancellationToken).ConfigureAwait(false)
            ?? throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The engine credentials are missing from {pool}. Run 'sqlbranch teardown --force' and 'sqlbranch init' to start again.");
        return IsFinishedFormat2(fresh);
    }

    /// <summary>True while the upgrade command is alive: it holds the pool-upgrade lock.</summary>
    internal static Task<bool> IsLiveAsync(IEngineSession session, CancellationToken cancellationToken) =>
        EngineLocks.IsHeldWithoutTakingAsync(session, EngineLocks.PoolUpgrade, cancellationToken);
}
