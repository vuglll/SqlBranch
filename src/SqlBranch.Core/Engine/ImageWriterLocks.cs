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
