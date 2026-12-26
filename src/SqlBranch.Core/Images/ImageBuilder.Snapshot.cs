using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Configuration;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Images;

/// <summary>The source of <c>branch snapshot</c> (design D4): the files of a branch, copied while its writes are paused.</summary>
public sealed partial class ImageBuilder
{
    /// <summary>How the message of a cancelled snapshot begins, also the one of the pause.</summary>
    private const string SnapshotCancelled = "The snapshot was cancelled";

    private async Task BuildSnapshotSourceAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var branch = state.Request.Branch!;
        var (first, record) = await SnapshotSource.CheckAsync(_runtime, _engineName, session, branch, cancellationToken).ConfigureAwait(false);
        state.Parent = new ImageParent(branch, record.Image,
            state.PoolFormat == 2 && record.BaseKnown != false ? record.ImageVersion : null);
        (state.EngineVersion, _) = await EngineStarter.ReadVersionAsync(session, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("check-branch", cancellationToken).ConfigureAwait(false);

        await PoolFreeSpace.RequireAsync(_runtime, _engineName, SnapshotCopy.BaseSpace,
            $"a snapshot of branch '{branch}'", cancellationToken).ConfigureAwait(false);
        var mode = await CloneProbe.ProbeInEngineAsync(_runtime, cancellationToken, _engineName, state.Id).ConfigureAwait(false);
        state.SnapshotMode = mode;
        await SnapshotCopy.RequireSpaceAsync(_runtime, _engineName, mode, first.TotalBytes, branch, cancellationToken).ConfigureAwait(false);
        var limit = PauseLimit.For(mode, first.TotalBytes);
        if (mode == CloneMode.Copy)
        {
            Progress?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"Copying {new ByteSize(first.TotalBytes).ToBinary()}. Writes to branch {branch} wait until the copy ends. The copy limit is {(long)limit.TotalSeconds} s. Clients with a shorter command timeout (often 30 s) can fail."));
        }

        await StepDoneAsync("check-space", cancellationToken).ConfigureAwait(false);
        await MakeBuildFolderAsync(state, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("build-folder", cancellationToken).ConfigureAwait(false);

        await CopyUnderPauseAsync(session, state, first, mode, limit, cancellationToken).ConfigureAwait(false);

        // The source is only read until the pause is over, so a reset or removal of it can go on from here.
        await TryReleaseBranchAsync(session, branch).ConfigureAwait(false);
        await StepDoneAsync("clone", cancellationToken).ConfigureAwait(false);

        await AttachSnapshotAsync(session, state, cancellationToken).ConfigureAwait(false);
        state.Triggers = await DatabaseTriggerCatalog.ReadAsync(session, state.Database, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("attach", cancellationToken).ConfigureAwait(false);
    }

    private async Task CopyUnderPauseAsync(
        IEngineSession session, State state, SnapshotState first, CloneMode mode, TimeSpan limit, CancellationToken cancellationToken)
    {
        var branch = state.Request.Branch!;
        async Task<bool> ChangedAsync(CancellationToken token) =>
            await SnapshotSource.ReadAsync(session, branch, token).ConfigureAwait(false) is not { } now || !first.SameAs(now);

        // Read again under the pause (design D3), and only this second list is copied.
        async Task<IReadOnlyList<SnapshotFile>> FilesUnderPauseAsync(CancellationToken token)
        {
            var now = await SnapshotSource.ReadAsync(session, branch, token).ConfigureAwait(false);
            if (now is null || !first.SameAs(now))
            {
                throw new SqlBranchException(ErrorCodes.OperationFailed, $"Branch {branch} changed while the snapshot started; run it again.");
            }

            return now.Files;
        }

        var copy = new SnapshotCopy(_runtime, _engineName, state.BuildDirectory, branch, mode, first.TotalBytes, limit, FilesUnderPauseAsync);
        state.Copy = copy;
        try
        {
            await new BranchPause(_connector, _time).RunAsync(session, state.Endpoint, state.SaPassword,
                new PauseRequest(branch, state.Id, first.TotalBytes, mode), copy, ChangedAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested &&
            !(ex is OperationCanceledException && ex.Message.StartsWith(SnapshotCancelled, StringComparison.Ordinal)))
        {
            // Only what happens before the batch is sent gets here, such as a cancel while the pause connection opens.
            throw new OperationCanceledException($"{SnapshotCancelled}. Writes to branch {branch} were not paused.", ex, cancellationToken);
        }
    }

    private static async Task TryReleaseBranchAsync(IEngineSession session, string branch)
    {
        try
        {
            await EngineLocks.ReleaseAsync(session, EngineLocks.Branch(branch), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The session ends with the command and gives the lock back then.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// Attaches the copy with every file named, logs too: a data file that is not named is looked for at the path the
    /// database has stored, which is the file of the source branch. Then every attached file must be in the build folder.
    /// </summary>
    private static async Task AttachSnapshotAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var copied = state.Copy!.Copied;
        var files = string.Join(", ", copied.Select(f => $"(FILENAME = {Quoting.Literal($"{state.BuildDirectory}/{FileNameOf(f.Path)}")})"));
        state.DatabaseMayExist = true;
        // No time limit: recovery takes as long as the log that was open is long.
        await session.ExecuteAsync($"CREATE DATABASE {Quoting.Identifier(state.Database)} ON {files} FOR ATTACH;",
            new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);

        var attached = await FilesAsync(session, state, cancellationToken).ConfigureAwait(false);
        var outside = attached.Where(f => !SnapshotSource.DirectlyIn(state.BuildDirectory + "/", f.Physical)).Select(f => f.Physical).ToArray();
        if (outside.Length > 0)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The copy of branch {state.Request.Branch} reports files outside its build folder {state.BuildDirectory}: {string.Join(", ", outside)}. The snapshot was discarded.");
        }

        if (attached.Count != copied.Count)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed, string.Create(CultureInfo.InvariantCulture,
                $"The copy of branch {state.Request.Branch} has {attached.Count} files after it was attached, and {copied.Count} were copied. The snapshot was discarded."));
        }

        var logs = copied.Where(f => f.Type == "LOG").ToList();
        state.InitialLogBytes = logs.Sum(f => f.Bytes);
        state.SourceLogFile = logs.Count > 0 ? FileNameOf(logs[0].Path) : null;
    }

    private static string FileNameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>
    /// How the message of a snapshot that failed from a lack of space begins, or null when something else failed it. A full
    /// thin pool does not always say so: SQL Server can report a failed read of the file instead (operating system error 31),
    /// so the free space is looked at too, while the build still holds its reserve.
    /// </summary>
    private async Task<string?> SnapshotSpaceFailureAsync(Exception error)
    {
        if (error is not (EngineSqlException or SqlException or SqlBranchException))
        {
            return null;
        }

        if (error.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase))
        {
            return "The pool ran out of space";
        }

        if (error is SqlBranchException)
        {
            return null;
        }

        try
        {
            var free = await PoolFreeSpace.FreeBytesAsync(_runtime, _engineName, CancellationToken.None).ConfigureAwait(false);
            return free < SnapshotCopy.BaseSpace / 8
                ? string.Create(CultureInfo.InvariantCulture, $"The pool is almost full ({(decimal)free / (1 << 20):0.##} MiB free), which probably caused the failure")
                : null;
        }
#pragma warning disable CA1031 // The attach failure is what gets reported then.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// An attach can still run after its connection is lost. Wait for the old session to release the build lock before
    /// touching the database or its folder from a new connection.
    /// </summary>
    private async Task<(IEngineSession? Session, string? Problem)> ReconnectIfLostAsync(IEngineSession session, State state)
    {
        try
        {
            await session.ScalarAsync("SELECT 1", CancellationToken.None).ConfigureAwait(false);
            return (null, null);
        }
#pragma warning disable CA1031 // Any failure to answer means the connection cannot be used.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        IEngineSession? control = null;
        try
        {
            control = await _connector.ConnectAsync(state.Endpoint, state.SaPassword, CancellationToken.None).ConfigureAwait(false);
            var start = _time.GetTimestamp();
            var limit = TimeSpan.FromSeconds(30);
            var interval = TimeSpan.FromMilliseconds(100);
            var resource = EngineLocks.Build(state.Id);
            var remaining = limit;
            while (remaining > TimeSpan.Zero)
            {
                if (await EngineLocks.TryTakeAsync(control, resource, CancellationToken.None)
                    .WaitAsync(remaining, _time).ConfigureAwait(false))
                {
                    return (control, null);
                }

                remaining = limit - _time.GetElapsedTime(start);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining < interval ? remaining : interval, _time).ConfigureAwait(false);
                    remaining = limit - _time.GetElapsedTime(start);
                }
            }

            return (control, "the build lock could not be taken within 30 seconds");
        }
#pragma warning disable CA1031 // The cleanup then reports what it could not remove.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (control, $"the cleanup connection could not take the build lock: {ex.Message}");
        }
    }
}
