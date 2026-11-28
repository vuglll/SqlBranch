using SqlBranch.Core.Output;

namespace SqlBranch.Core.Engine;

/// <summary>
/// Polls without queueing. A queued exclusive request would block later shared requests.
/// Take locks in this order: branch, writer reservation (image), catalog, export.
/// </summary>
internal sealed class CatalogLocks(TimeProvider clock)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ReaderWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);

    internal static string Catalog(string name) => "sqlbranch:catalog:" + name;

    internal static string Export(string versionId) => "sqlbranch:export:" + versionId;

    internal static SqlBranchException Busy(string name) =>
        new(ErrorCodes.CatalogBusy, $"The catalog for image '{name}' is busy. Wait for the operation to finish, then try again.");

    internal Task TakeSharedAsync(IEngineSession session, string name, CancellationToken cancellationToken) =>
        PollAsync(name, ReaderWait, token => EngineLocks.TryTakeSharedAsync(session, Catalog(name), token), null, cancellationToken);

    /// <summary>The callback checks the current state and commits the rename in one hold. Cleanup runs after this returns.</summary>
    internal async Task<T> WithExclusiveAsync<T>(
        IEngineSession session, string name, TimeSpan publishWait, Action<string>? progress,
        Func<CancellationToken, Task<T>> checkAndRename, CancellationToken cancellationToken)
    {
        var resource = Catalog(name);
        await PollAsync(name, publishWait, token => EngineLocks.TryTakeAsync(session, resource, token),
            progress is null ? null : () => progress($"Waiting for operations on image '{name}'."),
            cancellationToken).ConfigureAwait(false);
        try
        {
            return await checkAndRename(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await EngineLocks.ReleaseAsync(session, resource, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Polls a lock that another operation holds for at most <paramref name="wait"/>. <paramref name="tryTake"/> may throw to stop at
    /// once. When the wait runs out it throws <paramref name="onTimeout"/>, or <c>catalog_busy</c> naming the image.
    /// </summary>
    internal Task WaitAsync(
        string name, TimeSpan wait, Func<CancellationToken, Task<bool>> tryTake, Action? progress, SqlBranchException? onTimeout, CancellationToken cancellationToken) =>
        PollAsync(name, wait, tryTake, progress, cancellationToken, onTimeout);

    private async Task PollAsync(
        string name, TimeSpan wait, Func<CancellationToken, Task<bool>> tryTake, Action? progress, CancellationToken cancellationToken,
        SqlBranchException? onTimeout = null)
    {
        var started = clock.GetTimestamp();
        var nextReport = TimeSpan.Zero;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await tryTake(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var elapsed = clock.GetElapsedTime(started);
            if (elapsed >= wait)
            {
                throw onTimeout ?? Busy(name);
            }

            if (elapsed >= nextReport)
            {
                progress?.Invoke();
                nextReport = elapsed + ProgressInterval;
            }

            var remaining = wait - elapsed;
            await Task.Delay(remaining < PollInterval ? remaining : PollInterval, clock, cancellationToken).ConfigureAwait(false);
            if (clock.GetElapsedTime(started) >= wait)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw onTimeout ?? Busy(name);
            }
        }
    }
}
