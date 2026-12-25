using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Images;

/// <summary>Copying a local backup in (design D2 to D6): the early size, the choice of the place and the one-copy-at-a-time lock.</summary>
public sealed partial class ImageBuilder
{
    /// <summary>How much of a backup is enough to read its file list.</summary>
    internal const int HeadBytes = 1 << 20;

    // Why a proven shortage does not promise that the build works once there is room: the backup is inspected after the copy.
    private const string NotCheckedYet =
        "The backup itself was not checked yet: SqlBranch can only restore a full backup from the same or an older SQL Server version, so make sure of that before you change the pool.";

    /// <summary>The pool room a build needs at least, when nothing else is known to go there.</summary>
    private const long SmallestBuildBytes = 1 << 20;

    private const string WaitingForCopy = "Waiting for another build that is copying its backup";

    /// <summary>Opens the backup on the client, to read its first bytes. A test replaces it.</summary>
    public Func<string, Stream>? OpenBackup { get; init; }

    /// <summary>
    /// The size of the restored files, read from the start of the backup, or null when it cannot be read or the start shows a
    /// backup that cannot be restored (design D2). Whatever goes wrong, except a cancel, the build goes on without the size and
    /// the full inspection after the copy reports errors.
    /// </summary>
    private async Task<long?> ReadRestoredSizeAsync(State state, CancellationToken cancellationToken)
    {
        // Later sets are not at the start of the file.
        if (state.Request.BackupSet > 1)
        {
            return null;
        }

        // Outside the pool, so that the read needs no room there and no build folder yet.
        var head = StagingFolder.HeadPath(state.Id, StagingFolder.NewToken());
        var written = false;
        try
        {
            var buffer = new byte[HeadBytes];
            int length;
            await using (var source = (OpenBackup ?? File.OpenRead)(state.Request.BackupHostPath))
            {
                length = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            }

            written = true;
            state.HeadFile = head;
            await using (var process = await _runtime.ExecStreamAsync(_engineName, ["sh", "-c", "umask 077; cat > \"$1\"", "sh", head], StreamDirection.Write, cancellationToken).ConfigureAwait(false))
            {
                await process.Stream.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                if ((await process.WaitAsync(cancellationToken).ConfigureAwait(false)).ExitCode != 0)
                {
                    return null;
                }
            }

            // Its own connection: a failure here must not harm the session that holds the build's locks.
            await using var session = await _connector.ConnectAsync(state.Endpoint, state.SaPassword, cancellationToken).ConfigureAwait(false);
            // Of a cut-off backup the engine gives no header, so the full inspection runs on the copy.
            return await BackupInspector.ReadHeadSizeAsync(session, head, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The early size only saves time; no failure of it may fail a build that works without it.
        catch (Exception)
#pragma warning restore CA1031
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            // A head that stays is tried again by the cleanup.
            if (written && !(await TryRemoveAsync(head).ConfigureAwait(false)).Any())
            {
                state.HeadFile = null;
            }
        }
    }

    /// <summary>
    /// Removes the staged backups and head files that builds which no longer run left on the engine's own disk (design D7).
    /// Whatever fails, except a cancel, is a warning: this build does not need them gone.
    /// </summary>
    private async Task RemoveDeadStagedCopiesAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var found = new List<(string Id, string Path)>();
        foreach (var (folder, list) in new (string, Func<IContainerRuntime, string, CancellationToken, Task<IReadOnlyList<StagedCopy>>>)[]
        {
            (StagingFolder.Root, StagingFolder.ListAsync),
            (StagingFolder.HeadFolder, StagingFolder.ListHeadsAsync),
        })
        {
            try
            {
                found.AddRange((await list(_runtime, _engineName, cancellationToken).ConfigureAwait(false)).Select(c => (c.BuildId, $"{folder}/{c.FileName}")));
            }
#pragma warning disable CA1031 // A warning; the build goes on.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                cancellationToken.ThrowIfCancellationRequested();
                Progress?.Invoke($"Could not look for files that an earlier build left on the engine's own disk. {ex.Message}");
            }
        }

        // Not this build's own: a session can take its own lock again.
        foreach (var build in found.Where(f => f.Id != state.Id).GroupBy(f => f.Id))
        {
            try
            {
                var resource = EngineLocks.Build(build.Key);
                if (!await EngineLocks.TryTakeAsync(session, resource, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                try
                {
                    foreach (var (_, path) in build)
                    {
                        await StagingFolder.DeleteAsync(_runtime, _engineName, path, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await EngineLocks.ReleaseAsync(session, resource, CancellationToken.None).ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // A warning; the build goes on.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                cancellationToken.ThrowIfCancellationRequested();
                Progress?.Invoke($"Could not remove a backup file that build {build.Key}, which is not running, left on the engine's own disk. {ex.Message}");
            }
        }
    }

    /// <summary>Chooses where the copy goes, checks that the pool has room, and copies, while no other build does the same.</summary>
    private async Task StageBackupAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var request = state.Request;
        var restored = await ReadRestoredSizeAsync(state, cancellationToken).ConfigureAwait(false);

        // df does not see a copy that another build is about to make.
        await TakeStagingLockAsync(session, cancellationToken).ConfigureAwait(false);
        try
        {
            var (engine, pool) = await StagingFolder.ReadDisksAsync(_runtime, _engineName, cancellationToken).ConfigureAwait(false);
            var onEngineDisk = StagingFolder.UseEngineDisk(state.Pool!.Kind == PoolKind.ManagedMount, engine, pool, request.BackupBytes, restored);
            // Made only for a copy that goes there: a full Docker disk must not fail a build that stages in the pool.
            string? owner = null;
            if (onEngineDisk)
            {
                try
                {
                    owner = await StagingFolder.CreateAsync(_runtime, _engineName, cancellationToken).ConfigureAwait(false);
                }
                catch (SqlBranchException ex) when (ex.Code != ErrorCodes.DockerUnavailable)
                {
                    // Nothing was copied yet, so the pool is still a place for it (design D3).
                    Progress?.Invoke($"Could not create the staging folder on the engine's own disk, so the backup is copied into the pool. {ex.Message}");
                    onEngineDisk = false;
                }
            }

            var file = Path.GetFileName(request.BackupHostPath);
            var (needed, what) = (onEngineDisk, restored) switch
            {
                // A pool with no room at all cannot take the build folder, whatever the sizes are.
                (true, null) => (Math.Min(request.BackupBytes, SmallestBuildBytes), "the build"),
                (true, { } size) => (size, "the restored database files"),
                (false, null) => (request.BackupBytes, $"the staged copy of {file}"),
                (false, { } size) => (size + request.BackupBytes, $"the staged copy of {file} and the restored database files"),
            };
            if (pool.Free < needed)
            {
                // The hint is about the restored files, so it needs their size; "needed" then counts a copy in the pool.
                var hint = restored is null ? null : PoolFreeSpace.SizeHint(state.Pool.Kind, pool.Total, pool.Free, needed);
                throw PoolFreeSpace.TooFull(what, needed, pool.Free, hint is null ? NotCheckedYet : $"{NotCheckedYet} {hint}");
            }

            await StepDoneAsync("check-backup-space", cancellationToken).ConfigureAwait(false);
            // Only now: a full pool must fail the check above, not the creation of the folder.
            await MakeBuildFolderAsync(state, cancellationToken).ConfigureAwait(false);

            owner ??= await StagingFolder.ReadOwnerAsync(_runtime, _engineName, cancellationToken).ConfigureAwait(false);
            state.BackupPath = StagingFolder.CopyPath(onEngineDisk ? StagingFolder.Root : state.BuildDirectory, state.Id, StagingFolder.NewToken());
            // Set before the copy, so that a copy that fails or is cancelled half way is deleted too.
            state.StagedCopy = state.BackupPath;
            await _runtime.CopyToAsync(_engineName, request.BackupHostPath, state.BackupPath, owner, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await EngineLocks.ReleaseAsync(session, EngineLocks.Staging, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The session ends with the build and gives the lock back then.
            catch (Exception)
#pragma warning restore CA1031
            {
                // Intentionally empty.
            }
        }
    }

    /// <summary>The check before the restore, when the backup was inspected and its size is certain.</summary>
    private async Task RequireRestoreSpaceAsync(State state, CancellationToken cancellationToken)
    {
        var (_, pool) = await StagingFolder.ReadDisksAsync(_runtime, _engineName, cancellationToken).ConfigureAwait(false);
        var needed = state.Inspection.TotalBytes;
        if (pool.Free < needed)
        {
            throw PoolFreeSpace.TooFull("the restored database files", needed, pool.Free, PoolFreeSpace.SizeHint(state.Pool!.Kind, pool.Total, pool.Free, needed));
        }
    }

    // A client loop, like the wait for a credential name: the engine's own lock wait would hit the command timeout.
    private async Task TakeStagingLockAsync(IEngineSession session, CancellationToken cancellationToken)
    {
        var announced = false;
        while (!await EngineLocks.TryTakeAsync(session, EngineLocks.Staging, cancellationToken).ConfigureAwait(false))
        {
            if (!announced)
            {
                Progress?.Invoke(WaitingForCopy);
                announced = true;
            }

            await (Delay ?? DefaultDelay)(CredentialPoll, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private async Task MakeBuildFolderAsync(State state, CancellationToken cancellationToken)
    {
        state.BuildDirectoryCreated = true;
        await ShellAsync($"mkdir -p {Quoting.Shell(ImagePaths.BuildRoot)} && mkdir {Quoting.Shell(state.BuildDirectory)} && {ImagePaths.MakeBuildReserve(state.BuildDirectory)}", "creating the build folder", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the staged copy. It stays in the state when that fails, so the cleanup tries again.</summary>
    private async Task DeleteStagedCopyAsync(State state)
    {
        if (state.StagedCopy is { } copy)
        {
            await StagingFolder.DeleteAsync(_runtime, _engineName, copy, CancellationToken.None).ConfigureAwait(false);
            state.StagedCopy = null;
        }
    }
}
