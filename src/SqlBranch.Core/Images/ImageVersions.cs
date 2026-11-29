using System.Globalization;
using System.Text;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Output;

namespace SqlBranch.Core.Images;

/// <summary>
/// Version IDs of a format-2 pool (design D4): <c>&lt;name&gt;@&lt;UTC yyyyMMddTHHmmssfffZ&gt;</c>. The writer holds the image lock of the
/// name, allocates max(clock, last allocated + 1 ms) and stores it in <c>/pool/images/.ids/&lt;name&gt;</c>, one file per name, by temp file
/// and rename. The file stays when the name is removed, so a reused name keeps increasing.
/// </summary>
internal static class ImageVersions
{
    private const string Stamp = "yyyyMMdd'T'HHmmssfff'Z'";
    private const string LastIdTag = "SQLBRANCH_LASTID=";

    /// <summary>The folder of the per-name ID files. It starts with a dot, so no image glob lists it.</summary>
    public const string IdsDirectory = ImagePaths.ImagesRoot + "/.ids";

    public static string IdFile(string name) => $"{IdsDirectory}/{name}";

    public static string IdTemporaryFile(string name) => $"{IdFile(name)}.new";

    public static string Format(string name, DateTimeOffset time) =>
        $"{name}@{time.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)}";

    /// <summary>The time inside an ID of <paramref name="name"/>, or null when the text is not such an ID.</summary>
    public static DateTimeOffset? TimeOf(string name, string id)
    {
        var prefix = name + "@";
        if (!id.StartsWith(prefix, StringComparison.Ordinal) ||
            !DateTime.TryParseExact(id[prefix.Length..], Stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
        {
            return null;
        }

        return new DateTimeOffset(time, TimeSpan.Zero);
    }

    /// <summary>The next ID: the clock cut to the millisecond, or one millisecond after the last ID when that is not later.</summary>
    public static string Next(string name, DateTimeOffset now, DateTimeOffset? last)
    {
        var cut = ToMillisecond(now);
        return Format(name, last is { } l && cut <= l ? l.AddMilliseconds(1) : cut);
    }

    /// <summary>The time in UTC, cut to the millisecond the IDs carry.</summary>
    public static DateTimeOffset ToMillisecond(DateTimeOffset time)
    {
        var utc = time.UtcDateTime;
        return new DateTimeOffset(utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMillisecond)), TimeSpan.Zero);
    }

    /// <summary>Writes the high-water mark of <paramref name="name"/> by temp file and rename (design D4, D11). Run it after <c>set -e</c>.</summary>
    public static string HighWaterScript(string name, string id)
    {
        var file = Quoting.Shell(IdFile(name));
        var temporary = Quoting.Shell(IdTemporaryFile(name));
        return $"mkdir -p {Quoting.Shell(IdsDirectory)}; printf %s {Quoting.Shell(id)} > {temporary}; sync {temporary}; mv -f {temporary} {file}; sync {Quoting.Shell(IdsDirectory)} || true";
    }

    /// <summary>
    /// Allocates the next ID of <paramref name="name"/> and records it as the name's high-water mark. Call it under the image lock of
    /// the name. Two names use two files and never wait for each other.
    /// </summary>
    public static async Task<string> AllocateAsync(IContainerRuntime runtime, string engineName, string name, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var file = Quoting.Shell(IdFile(name));
        var output = await EngineShell.RunAsync(runtime, engineName,
            $"if [ -f {file} ]; then echo {LastIdTag}$(cat {file}); else echo {LastIdTag}none; fi", "reading the version record", cancellationToken).ConfigureAwait(false);
        var value = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith(LastIdTag, StringComparison.Ordinal))?[LastIdTag.Length..];
        DateTimeOffset? last = null;
        if (value is not null and not "none")
        {
            last = TimeOf(name, value) ?? throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The version record of the image '{name}' in {IdFile(name)} is not valid, so no version can be published.");
        }

        var id = Next(name, clock.GetUtcNow(), last);
        await EngineShell.RunAsync(runtime, engineName,
            "set -e; " + HighWaterScript(name, id),
            "recording the version", cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>The catalog of a name with one version, in the legacy files at the top of the image folder (design D3).</summary>
    public static ImageCatalogFile FirstCatalog(string name, string id) => new(name, id, [new ImageVersionRef(id, ".")]);

    /// <summary>Writes <c>catalog.json</c> into <paramref name="directory"/> by temp file and rename.</summary>
    public static string CatalogScript(string directory, ImageCatalogFile catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(catalog.ToJson()));
        var temporary = Quoting.Shell($"{directory}/{ImageCatalogFile.TemporaryName}");
        var target = Quoting.Shell($"{directory}/{ImageCatalogFile.FileName}");
        return $"printf %s {Quoting.Shell(encoded)} | base64 -d > {temporary} && sync {temporary} && mv -f {temporary} {target} && {{ sync {Quoting.Shell(directory)} || true; }}";
    }

    /// <summary>Allocates the ID of a first version and writes its catalog into the image folder, after the manifest.</summary>
    public static async Task<string> PublishAsync(IContainerRuntime runtime, string engineName, string name, TimeProvider clock, CancellationToken cancellationToken)
    {
        var id = await AllocateAsync(runtime, engineName, name, clock, cancellationToken).ConfigureAwait(false);
        await EngineShell.RunAsync(runtime, engineName, CatalogScript(ImagePaths.Image(name), FirstCatalog(name, id)), "writing the image catalog", cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>Publishes a sealed replacement under both the writer reservation and the exclusive catalog lock.</summary>
    internal static Task<string> PublishReplacementAsync(
        IContainerRuntime runtime, string engineName, string name, string sealedDirectory, TimeProvider clock, CancellationToken cancellationToken) =>
        PublishReplacementAsync(runtime, engineName, name, sealedDirectory, clock, new ReplacementPublication(), cancellationToken);

    /// <summary>
    /// D5: re-read the catalog, allocate the ID, check the sealed manifest's name, move the sealed folder into the image and rename
    /// the catalog. <paramref name="publication"/> records how far it got, so the caller can clean up after the lock is released.
    /// </summary>
    internal static async Task<string> PublishReplacementAsync(
        IContainerRuntime runtime, string engineName, string name, string sealedDirectory, TimeProvider clock,
        ReplacementPublication publication, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publication);
        var (catalog, legacy) = await ImageCatalog.ReadNameAsync(runtime, engineName, name, cancellationToken).ConfigureAwait(false);
        if (legacy)
        {
            throw new SqlBranchException(ErrorCodes.CatalogBusy, $"The image '{name}' changed during the build. Try again.");
        }

        var id = await AllocateAsync(runtime, engineName, name, clock, cancellationToken).ConfigureAwait(false);
        publication.Id = id;
        if (catalog is not null)
        {
            // The ID record can be behind the catalog; never publish over, or later delete, a version that is already listed.
            var idTime = TimeOf(name, id);
            var newest = catalog.Versions.Select(v => TimeOf(name, v.Id)).Where(t => t is not null).Max();
            if (catalog.Versions.Any(v => v.Id == id) || (newest is { } n && idTime <= n))
            {
                throw new SqlBranchException(ErrorCodes.OperationFailed,
                    $"The version ID {id} of the image '{name}' is not newer than the versions the catalog lists, so nothing was published. " +
                    "The ID record in /pool/images/.ids is behind the catalog.");
            }
        }

        await RequireSealedNameAsync(runtime, engineName, name, sealedDirectory, cancellationToken).ConfigureAwait(false);
        var image = Quoting.Shell(ImagePaths.Image(name));
        var sealedFolder = Quoting.Shell(sealedDirectory);
        if (catalog is null)
        {
            // Publish a first version with its top-level manifest, data and catalog all visible in one rename.
            await EngineShell.RunAsync(runtime, engineName, CatalogScript(sealedDirectory, FirstCatalog(name, id)),
                "writing the image catalog", cancellationToken).ConfigureAwait(false);
            try
            {
                await EngineShell.RunAsync(runtime, engineName,
                    $"test ! -e {image} && mv -T {sealedFolder} {image} && {{ sync {Quoting.Shell(ImagePaths.ImagesRoot)} || true; }}",
                    "publishing the first image version", cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The rename's result may be unknown; the catalog says which it was.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                await ThrowResolvedAsync(runtime, engineName, name, id, publication, ex).ConfigureAwait(false);
            }

            publication.Published = true;
            return id;
        }

        var relative = $"versions/{id}";
        var targetPath = $"{ImagePaths.Image(name)}/{relative}";
        var target = Quoting.Shell(targetPath);
        var versions = Quoting.Shell($"{ImagePaths.Image(name)}/versions");

        // From here a folder named for the new ID may exist, whatever the result of the move is.
        publication.UnpublishedPath = targetPath;
        await EngineShell.RunAsync(runtime, engineName,
            $"mkdir -p {versions} && test ! -e {target} && mv -T {sealedFolder} {target} && sync {target} {versions}",
            "moving the sealed version into the image", cancellationToken).ConfigureAwait(false);
        var next = new ImageCatalogFile(name, id, [.. catalog.Versions, new ImageVersionRef(id, relative)]);
        try
        {
            await EngineShell.RunAsync(runtime, engineName, CatalogScript(ImagePaths.Image(name), next),
                "writing the image catalog", cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The rename's result may be unknown; the catalog says which it was.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await ThrowResolvedAsync(runtime, engineName, name, id, publication, ex).ConfigureAwait(false);
        }

        publication.Published = true;
        return id;
    }

    /// <summary>D5 step 2: with another name in its manifest, a 0.2.2 <c>image list</c> would hide the moved version.</summary>
    private static async Task RequireSealedNameAsync(IContainerRuntime runtime, string engineName, string name, string sealedDirectory, CancellationToken cancellationToken)
    {
        var path = Quoting.Shell(sealedDirectory + "/manifest.json");
        var output = await EngineShell.RunAsync(runtime, engineName,
            $"if [ -f {path} ]; then echo SQLBRANCH_MANIFEST=$(base64 -w0 {path}); else echo SQLBRANCH_MANIFEST=none; fi",
            "reading the sealed manifest", cancellationToken).ConfigureAwait(false);
        var text = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("SQLBRANCH_MANIFEST=", StringComparison.Ordinal))?["SQLBRANCH_MANIFEST=".Length..];
        string? found = null;
        if (text is not null and not "none")
        {
            try
            {
                found = ImageManifest.FromJson(Encoding.UTF8.GetString(Convert.FromBase64String(text))).Name;
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
            {
                found = null;
            }
        }

        if (found != name)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The sealed version of the image '{name}' names {(found is null ? "no image" : $"the image '{found}'")} in its manifest, so it was not published.");
        }
    }

    /// <summary>
    /// A publication step failed with an answer that may not be clear. Under the reservation it still holds, the writer reads the
    /// catalog: listed means published (D5), not listed is a failure before the commit point, unreadable leaves the folder alone.
    /// Always throws.
    /// </summary>
    private static async Task ThrowResolvedAsync(
        IContainerRuntime runtime, string engineName, string name, string id, ReplacementPublication publication, Exception original)
    {
        bool? listed;
        try
        {
            var (catalog, _) = await ImageCatalog.ReadNameAsync(runtime, engineName, name, CancellationToken.None).ConfigureAwait(false);
            listed = catalog is not null && catalog.Current == id && catalog.Versions.Any(v => v.Id == id);
        }
#pragma warning disable CA1031 // Unknown stays unknown; the folder is then left in place.
        catch (Exception)
#pragma warning restore CA1031
        {
            listed = null;
        }

        var cause = original is OperationCanceledException ? "the command was cancelled" : original.Message;
        switch (listed)
        {
            case true:
                publication.Published = true;
                throw new SqlBranchException(ErrorCodes.OperationFailed,
                    $"The version {id} of the image '{name}' is published and stays current, but the engine did not confirm the last step ({cause}).");
            case null:
                publication.Unknown = true;
                throw new SqlBranchException(ErrorCodes.OperationFailed,
                    $"It is not known whether the version {id} of the image '{name}' was published ({cause}). " +
                    "Its files were left in place; 'sqlbranch image list --versions' shows what is published.");
            default:
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
                break;
        }
    }

    /// <summary>Removes the unpublished version folder of a failed publication, unless the catalog lists the ID (second guard).</summary>
    internal static async Task<IReadOnlyList<string>> RemoveUnpublishedAsync(
        IContainerRuntime runtime, string engineName, string name, string? id, string path)
    {
        try
        {
            var (catalog, _) = await ImageCatalog.ReadNameAsync(runtime, engineName, name, CancellationToken.None).ConfigureAwait(false);
            if (id is null || catalog is null || catalog.Versions.Any(v => v.Id == id))
            {
                return [$"{path} (not removed: the catalog lists it or could not be checked)"];
            }
        }
#pragma warning disable CA1031 // Reported with the result of the command.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return [$"{path} ({ex.Message})"];
        }

        return [.. await EngineShell.TryRemoveAsync(runtime, engineName, path).ConfigureAwait(false)];
    }

    /// <summary>
    /// Deletes the <c>versions/&lt;name&gt;@&lt;stamp&gt;</c> folders the catalog does not list (D5): the unpublished versions of failed
    /// publications and the leftovers of pruned versions. Run it under the writer reservation, after the exclusive catalog lock is released.
    /// Nothing else in the image folder is deleted. Returns what could not be removed.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> RemoveUnlistedAsync(IContainerRuntime runtime, string engineName, string name)
    {
        var problems = new List<string>();
        try
        {
            var (catalog, _) = await ImageCatalog.ReadNameAsync(runtime, engineName, name, CancellationToken.None).ConfigureAwait(false);
            if (catalog is null)
            {
                return problems;
            }

            var listed = catalog.Versions.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            var folder = $"{ImagePaths.Image(name)}/versions";
            var output = await EngineShell.RunAsync(runtime, engineName,
                $"ls -1A {Quoting.Shell(folder)} 2>/dev/null || true", "listing the version folders", CancellationToken.None).ConfigureAwait(false);
            foreach (var entry in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TimeOf(name, entry) is not null && !listed.Contains(entry))
                {
                    problems.AddRange(await EngineShell.TryRemoveAsync(runtime, engineName, $"{folder}/{entry}").ConfigureAwait(false));
                }
            }
        }
#pragma warning disable CA1031 // Reported with the result of the command.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            problems.Add($"{ImagePaths.Image(name)}/versions ({ex.Message})");
        }

        return problems;
    }

    /// <summary>Removes <c>catalog.json.new</c> of a name left by a writer that died before the catalog rename (F4a D11). Run it under the writer reservation.</summary>
    internal static Task RemoveCatalogTemporaryAsync(IContainerRuntime runtime, string engineName, string name, CancellationToken cancellationToken) =>
        EngineShell.RunAsync(runtime, engineName, $"rm -f {Quoting.Shell($"{ImagePaths.Image(name)}/{ImageCatalogFile.TemporaryName}")}",
            "removing a leftover catalog file", cancellationToken);
}

/// <summary>How far one publication got (design D5), for the cleanup that runs after the exclusive catalog lock is released.</summary>
internal sealed class ReplacementPublication
{
    /// <summary>The version ID, once allocated.</summary>
    public string? Id { get; set; }

    /// <summary>A folder named for the new ID may exist here, unlisted, until the catalog rename.</summary>
    public string? UnpublishedPath { get; set; }

    /// <summary>The catalog rename happened (or was found to have happened): the version is published and is never rolled back.</summary>
    public bool Published { get; set; }

    /// <summary>The catalog could not be read to tell whether the rename happened, so the folder stays.</summary>
    public bool Unknown { get; set; }
}
