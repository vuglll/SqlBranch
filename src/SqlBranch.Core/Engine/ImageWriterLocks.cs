using SqlBranch.Core.Output;

namespace SqlBranch.Core.Engine;

internal enum ImageWriterKind
{
    Build,
    Import,
    Prune,
    Removal,
}

internal static class ImageWriterLocks
{
    internal static string Marker(string name, ImageWriterKind kind) =>
        $"sqlbranch:image-holder:{name}:{kind.ToString().ToLowerInvariant()}";

    /// <summary>Marks a reservation already held by this session. Both locks are released when the session ends.</summary>
    internal static async Task MarkAsync(IEngineSession session, string name, ImageWriterKind kind, CancellationToken cancellationToken)
    {
        if (!await EngineLocks.TryTakeSharedAsync(session, Marker(name, kind), cancellationToken).ConfigureAwait(false))
        {
            throw new SqlBranchException(ErrorCodes.CatalogBusy, $"Could not mark the writer reservation for image '{name}'. Try again.");
        }
    }

    internal static async Task<ImageWriterKind?> FindHolderAsync(IEngineSession session, string name, CancellationToken cancellationToken)
    {
        foreach (var kind in Enum.GetValues<ImageWriterKind>())
        {
            if (await EngineLocks.IsHeldWithoutTakingAsync(session, Marker(name, kind), cancellationToken).ConfigureAwait(false))
            {
                return kind;
            }
        }

        return null;
    }

    /// <summary>
    /// Takes the writer reservation for a replacement (design D6 table): a running prune is waited for up to
    /// <paramref name="publishWait"/>, a removal or an unknown holder gives <c>catalog_busy</c> at once, and a build or import
    /// gives <paramref name="exists"/>. <paramref name="recheck"/> runs when the lock is busy, so an upgrade that began meanwhile
    /// is reported as itself.
    /// </summary>
    internal static Task TakeForReplacementAsync(
        IEngineSession session, string name, TimeSpan publishWait, Action<string>? progress, TimeProvider clock,
        Func<CancellationToken, Task> recheck, Func<SqlBranchException> exists, CancellationToken cancellationToken) =>
        TakeForReplacementCoreAsync(session, name, publishWait, progress, clock, recheck, exists, cancellationToken);

    private static async Task TakeForReplacementCoreAsync(
        IEngineSession session, string name, TimeSpan publishWait, Action<string>? progress, TimeProvider clock,
        Func<CancellationToken, Task> recheck, Func<SqlBranchException> exists, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var nextRecheck = TimeSpan.Zero;
        try
        {
            await new CatalogLocks(clock).WaitAsync(name, publishWait,
            async token =>
            {
                if (await EngineLocks.TryTakeAsync(session, EngineLocks.Image(name), token).ConfigureAwait(false))
                {
                    return true;
                }

                if (clock.GetElapsedTime(started) >= nextRecheck)
                {
                    // Not on every 250 ms poll: at the progress interval, so an upgrade that began meanwhile is still reported.
                    await recheck(token).ConfigureAwait(false);
                    nextRecheck = clock.GetElapsedTime(started) + TimeSpan.FromSeconds(30);
                }

                var holder = await FindHolderAsync(session, name, token).ConfigureAwait(false);
                return holder switch
                {
                    ImageWriterKind.Prune => false,
                    ImageWriterKind.Build or ImageWriterKind.Import => throw exists(),
                    _ => throw Busy(name, holder),
                };
            },
            progress is null ? null : () => progress($"Waiting for a prune of image '{name}' to finish."),
            Busy(name, ImageWriterKind.Prune), cancellationToken).ConfigureAwait(false);
        }
        catch (SqlBranchException ex) when (ex.Code == ErrorCodes.CatalogBusy && clock.GetElapsedTime(started) >= publishWait)
        {
            await recheck(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    internal static SqlBranchException Busy(string name, ImageWriterKind? kind)
    {
        var holder = kind switch
        {
            null => "another operation",
            ImageWriterKind.Import => "an import",
            _ => $"a {kind.ToString()!.ToLowerInvariant()}",
        };
        return new SqlBranchException(ErrorCodes.CatalogBusy,
            $"The image '{name}' is busy: {holder} of '{name}' is running. Wait for it to finish, then try again.");
    }
}
