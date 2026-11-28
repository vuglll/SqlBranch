using System.Formats.Tar;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Images;

/// <summary>One image as <c>image list</c> shows it.</summary>
/// <param name="Name">The image's folder name, which is the name the commands use.</param>
/// <param name="Manifest">The image's manifest, or null when an unreadable catalog has no readable top-level manifest.</param>
/// <param name="Branches">The names of the branches created from it, in order.</param>
public sealed record ImageEntry(string Name, ImageManifest? Manifest, IReadOnlyList<string> Branches)
{
    /// <summary>The current version's ID on a format-2 pool; null on format 1 and for an image no command has adopted yet (D3a).</summary>
    public string? Version { get; init; }

    /// <summary>False for an unreadable catalog, true for other format-2 rows, null on format 1.</summary>
    public bool? CatalogReadable { get; init; }

    /// <summary>The folder of the version's files, relative to the image folder.</summary>
    public string Directory { get; init; } = ".";

    /// <summary>Every version ID the catalog lists; empty on format 1 and for an image not adopted yet.</summary>
    public IReadOnlyList<string> Versions { get; init; } = [];

    /// <summary>How many branches use the version in this row, including legacy branches that bind to it.</summary>
    public int VersionBranchCount { get; init; }
}

/// <summary>A version read from the pool: its ID (null for an image no command adopted yet), its folder relative to the image folder, and its manifest.</summary>
public sealed record ImageVersionData(string? Id, string Directory, ImageManifest Manifest);

/// <summary>One row of <c>image list --versions</c> (design D11).</summary>
/// <param name="Name">The image name.</param>
/// <param name="Version">The version ID; null for an image not catalogued yet or with an unreadable catalog.</param>
/// <param name="Current">Whether it is the current version. An image not catalogued yet is current; an unreadable catalog has no known current version.</param>
/// <param name="SizeBytes">The sum of the sealed file lengths in the version's manifest (a logical size).</param>
/// <param name="Branches">Records whose <c>imageVersion</c> is this ID, any state, plus legacy records that bind to the first version.</param>
/// <param name="CatalogReadable">False when the name's catalog cannot be parsed.</param>
public sealed record ImageVersionRow(string Name, string? Version, bool Current, long SizeBytes, int Branches, bool CatalogReadable);

/// <summary>What the pool holds: the images, and a note for each folder that looked like one but could not be read.</summary>
public sealed record ImageListing(IReadOnlyList<ImageEntry> Images, IReadOnlyList<string> Warnings)
{
    /// <summary>The pool format the listing was read under: 1 or 2.</summary>
    public int PoolFormat { get; init; } = 1;

    /// <summary>One row per retained version on a format-2 pool, names in ordinal order and newest first within a name; empty on format 1.</summary>
    public IReadOnlyList<ImageVersionRow> VersionRows { get; init; } = [];
}

/// <summary>
/// Reads the images in the pool and counts the branches created from each (design D3: the pool is the state).
/// An image exists once its <c>manifest.json</c> does; <c>.removing-*</c> folders are not images. A branch counts
/// for an image when its <c>branch.json</c> names it in <c>image</c>. Only the engine container reads the pool.
/// </summary>
public sealed class ImageCatalog
{
    private const string ImageTag = "SQLBRANCH_IMAGE";
    private const string BranchArchiveTag = "SQLBRANCH_BRANCHTAR";
    private const string BranchTag = "SQLBRANCH_BRANCHJSON";
    private const string BranchCountTag = "SQLBRANCH_BRANCHCOUNT";
    private const string CatalogTag = "SQLBRANCH_CATALOG";
    private const string VersionManifestTag = "SQLBRANCH_VMANIFEST";
    private const string CredentialsTag = "SQLBRANCH_POOLCRED";

    /// <summary>What a branch record says about its base. <paramref name="Unreadable"/> is a record that is not a JSON object; <paramref name="Legacy"/> a record with neither <c>imageVersion</c> nor <c>baseKnown</c>.</summary>
    internal readonly record struct BranchBase(
        string Name, string? Image, string? Version, DateTimeOffset? LegacyCreatedAt, bool Legacy = false, bool Unreadable = false);

    /// <summary>The records of one batched read of <c>/pool/branches</c>, and how many <c>branch.json</c> files the pool had when the read ended (null when the script did not say).</summary>
    internal sealed record BranchRecords(IReadOnlyList<BranchBase> Records, int? Expected);

    /// <summary>Reads the image metadata and emits one tagged, base64-encoded record per branch.</summary>
    public const string ListingScript = ImageListingScript +
        "for d in /pool/branches/*/; do [ -f \"${d}branch.json\" ] || continue; " +
        "echo \"SQLBRANCH_BRANCHJSON|$(basename \"$d\")|$(base64 -w0 \"${d}branch.json\")\"; done; true";

    // Read the records with one tar while a catalog lock is exclusive. Branch removal may unlink a
    // record during the scan. Ignore vanished files, and keep the same read rules as the ordinary listing.
    internal const string ListingWithBranchBatchScript = ImageListingScript + BranchBatchScript;

    /// <summary>
    /// Every <c>branch.json</c> in one <c>tar</c>, then the number of such files left, so a read that dropped records is noticed.
    /// One process reads all records, however many there are (design D6, D8).
    /// </summary>
    internal const string BranchBatchScript =
        "if [ -d /pool/branches ]; then printf 'SQLBRANCH_BRANCHTAR|'; " +
        "(cd /pool/branches && find . -mindepth 2 -maxdepth 2 ! -path './.*/*' -name branch.json " +
        "\\( -type f -o -xtype f \\) -print0 | tar --null --dereference --ignore-failed-read --hard-dereference --no-recursion -cf - -T - | base64 -w0); " +
        "printf '\\n'; " +
        "printf 'SQLBRANCH_BRANCHCOUNT|%s\\n' \"$(cd /pool/branches && find . -mindepth 2 -maxdepth 2 ! -path './.*/*' -name branch.json \\( -type f -o -xtype f \\) | wc -l | tr -d ' ')\"; fi; true";

    /// <summary>
    /// Prints one tagged line per image (name and manifest as base64). The glob skips folders
    /// that start with a dot, such as <c>.removing-*</c>.
    /// </summary>
    private const string ImageListingScript =
        "if [ -f /pool/engine/credentials.json ]; then g=$(grep -m1 -o '\"format\"[[:space:]]*:[[:space:]]*[0-9]*' /pool/engine/credentials.json 2>/dev/null); " +
        "if [ $? -ge 2 ]; then echo \"SQLBRANCH_POOLCRED|unreadable\"; else n=$(printf %s \"$g\" | tr -cd 0-9); echo \"SQLBRANCH_POOLCRED|${n:-1}\"; fi; fi; " +
        "[ -d /pool/images/.ids ] && echo SQLBRANCH_FORMAT2CONTENT; " +
        "for d in /pool/images/*/; do n=$(basename \"$d\"); " +
        "[ -f \"${d}catalog.json\" ] && echo \"SQLBRANCH_CATALOG|$n|$(base64 -w0 \"${d}catalog.json\")\"; " +
        "for v in \"${d}\"versions/*/; do [ -f \"${v}manifest.json\" ] && echo \"SQLBRANCH_VMANIFEST|$n|versions/$(basename \"$v\")|$(base64 -w0 \"${v}manifest.json\")\"; done; " +
        "[ -f \"${d}manifest.json\" ] || continue; " +
        "echo \"SQLBRANCH_IMAGE|$n|$(base64 -w0 \"${d}manifest.json\")\"; done; ";

    private readonly IContainerRuntime _runtime;
    private readonly string _engineName;

    public ImageCatalog(IContainerRuntime runtime, string engineName = ContainerLabels.EngineName)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _engineName = engineName;
    }

    /// <summary>The engine of the pool, which must be running because the pool is read through it.</summary>
    public static ContainerInfo RequireRunningEngine(FoundPool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        var engine = pool.Engine ?? throw new SqlBranchException(ErrorCodes.NotInitialized,
            $"The pool {pool.Location} exists but the engine container does not. Run 'sqlbranch init' to create the engine again.");
        if (!engine.Running)
        {
            throw new SqlBranchException(ErrorCodes.EngineStopped, "The engine is stopped. Run 'sqlbranch engine start' to start it.");
        }

        return engine;
    }

    /// <summary>
    /// The data of <c>image list --versions</c> (design D11): every retained version of every name on a format-2 pool, finished or not.
    /// It reads one snapshot of the pool, takes no lock, writes nothing and adopts nothing. A format-1 pool is refused with <c>pool_upgrade_required</c>.
    /// </summary>
    public async Task<ImageListing> ListVersionsAsync(FoundPool pool, CancellationToken cancellationToken)
    {
        var engine = RequireRunningEngine(pool);
        var credentials = await EngineCredentials.ReadRequiredFileAsync(_runtime, engine.Image, pool.Location, cancellationToken).ConfigureAwait(false);
        PoolUpgradeGuard.RequireFormat2(credentials);
        return await ListAsync(pool.Location, credentials, batchBranches: false, cancellationToken, versionWarnings: true).ConfigureAwait(false);
    }

    /// <summary>
    /// The images of the pool. On a format-2 pool each name is read from its catalog (design D3); on format 1 the code path is
    /// the one of 0.2.2. The format comes from the credentials file the same exec reads, and only its number is kept.
    /// A format above 2 is refused with <c>operation_failed</c>. A caller that already holds the parsed credentials passes them in, so the file is read once per command.
    /// </summary>
    public Task<ImageListing> ListAsync(CancellationToken cancellationToken, PoolLocation? pool = null, CredentialsFile? credentials = null) =>
        ListAsync(pool, credentials, batchBranches: false, cancellationToken);

    internal async Task<ImageListing> ListAsync(PoolLocation? pool, CredentialsFile? credentials, bool batchBranches,
        CancellationToken cancellationToken, bool versionWarnings = false, SqlBranchException? credentialsReadError = null) =>
        (await ReadAsync(pool, credentials, batchBranches, cancellationToken, versionWarnings, credentialsReadError).ConfigureAwait(false)).Listing;

    /// <summary>
    /// The pool's images and every branch record in one read (one exec, one <c>tar</c> for the records). Prune uses it for its initial
    /// scan, which must see every record, whatever its state.
    /// </summary>
    internal async Task<(ImageListing Listing, BranchRecords Branches)> ReadAsync(
        PoolLocation? pool, CredentialsFile? credentials, bool batchBranches, CancellationToken cancellationToken,
        bool versionWarnings = false, SqlBranchException? credentialsReadError = null)
    {
        var script = batchBranches ? ListingWithBranchBatchScript : ListingScript;
        var result = await _runtime.ExecAsync(_engineName, ["sh", "-c", script], cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed, $"Could not list the images in the pool (exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}).");
        }

        var warnings = new List<string>();
        var manifests = new SortedDictionary<string, ImageManifest>(StringComparer.Ordinal);
        var branchImages = new List<BranchBase>();
        var catalogs = new Dictionary<string, string>(StringComparer.Ordinal);
        var versionManifests = new Dictionary<(string Name, string Dir), string>();
        var formatHint = "1";
        int? expectedBranches = null;

        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|', 4);
            if (parts.Length < 2)
            {
                continue;
            }

            switch (parts[0])
            {
                case CredentialsTag:
                    formatHint = parts[1];
                    break;
                case CatalogTag when parts.Length >= 3:
                    catalogs[parts[1]] = parts[2];
                    break;
                case VersionManifestTag when parts.Length == 4:
                    versionManifests[(parts[1], parts[2])] = parts[3];
                    break;
                case ImageTag when parts.Length >= 3:
                    // A folder that is not a valid image name is not one of ours, even with a manifest in it.
                    if (NameRules.Problem(parts[1], forBranch: false) is not null)
                    {
                        break;
                    }

                    if (TryParseManifest(parts[2]) is { } manifest)
                    {
                        manifests[parts[1]] = manifest;
                    }
                    else
                    {
                        warnings.Add($"The manifest of the image folder {ImagePaths.Image(parts[1])} cannot be read, so the image is not listed.");
                    }

                    break;
                case BranchArchiveTag:
                    ReadBranchBatch(parts[1], branchImages);
                    break;
                case BranchCountTag when int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var counted):
                    expectedBranches = counted;
                    break;
                case BranchTag when parts.Length >= 3:
                    branchImages.Add(BaseOfBranch(parts[1], parts[2]));
                    break;
                default:
                    break;
            }
        }

        int format;
        // A format hint from grep cannot validate JSON. With format-2 content, use the
        // credentials reader so damaged credentials cannot silently expose a format-1 view.
        if (credentials is not null)
        {
            // The caller already read and parsed the file; it is not read again.
            format = credentials.Format;
        }
        else if (pool is not null && (catalogs.Count > 0 || result.StdOut.Contains("SQLBRANCH_FORMAT2CONTENT", StringComparison.Ordinal)))
        {
            if (credentialsReadError is not null)
            {
                ExceptionDispatchInfo.Throw(credentialsReadError);
            }

            var engine = await _runtime.InspectAsync(_engineName, cancellationToken).ConfigureAwait(false)
                ?? throw new SqlBranchException(ErrorCodes.OperationFailed, "The engine container could not be found.");
            var read = await EngineCredentials.ReadFileAsync(_runtime, engine.Image, pool, cancellationToken).ConfigureAwait(false);
            format = read?.Format ?? FormatOf(formatHint, pool);
        }
        else
        {
            format = FormatOf(formatHint, pool);
        }

        var entries = new List<ImageEntry>();
        var rows = new List<ImageVersionRow>();
        if (format < 2)
        {
            entries.AddRange(manifests.Select(m => new ImageEntry(m.Key, m.Value, BranchesOf(branchImages, m.Key))));
        }
        else
        {
            foreach (var name in manifests.Keys.Concat(catalogs.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (NameRules.Problem(name, forBranch: false) is not null)
                {
                    continue;
                }

                if (!catalogs.TryGetValue(name, out var catalogText))
                {
                    // Written by an older client after the upgrade and not adopted yet (D3a): no version ID.
                    if (manifests.TryGetValue(name, out var legacy))
                    {
                        var legacyCount = LegacyBranchCount(branchImages, name, legacy);
                        entries.Add(new ImageEntry(name, legacy, BranchesOf(branchImages, name)) { CatalogReadable = true, VersionBranchCount = legacyCount });
                        rows.Add(new ImageVersionRow(name, null, true, legacy.TotalBytes, legacyCount, true));
                    }

                    continue;
                }

                var catalog = TryParseCatalog(catalogText);
                if (catalog is null)
                {
                    entries.Add(new ImageEntry(name, manifests.GetValueOrDefault(name), BranchesOf(branchImages, name)) { CatalogReadable = false });
                    rows.Add(new ImageVersionRow(name, null, false, manifests.GetValueOrDefault(name)?.TotalBytes ?? 0, 0, false));
                    continue;
                }

                foreach (var version in catalog.Versions.OrderByDescending(v => v.Id, StringComparer.Ordinal))
                {
                    var versionManifest = version.Dir switch
                    {
                        "." => manifests.GetValueOrDefault(name),
                        _ => versionManifests.TryGetValue((name, version.Dir), out var versionText) ? TryParseManifest(versionText) : null,
                    };
                    if (versionWarnings && versionManifest is null)
                    {
                        warnings.Add($"The version {version.Id} of the image {name} has no readable manifest, so its size is shown as 0.");
                    }

                    var count = branchImages.Count(b => b.Image == name && (b.Version == version.Id ||
                        (version.Dir == "." && versionManifest is not null && b.LegacyCreatedAt >= versionManifest.BuiltAt)));
                    rows.Add(new ImageVersionRow(name, version.Id, version.Id == catalog.Current, versionManifest?.TotalBytes ?? 0, count, true));
                }

                if (catalog.Current is null)
                {
                    continue;
                }

                var directory = catalog.CurrentDirectory;
                var manifest = directory switch
                {
                    null => null,
                    "." => manifests.GetValueOrDefault(name),
                    _ => versionManifests.TryGetValue((name, directory), out var text) ? TryParseManifest(text) : null,
                };
                if (manifest is null)
                {
                    warnings.Add($"The current version of the image {name} has no readable manifest, so the image is not listed.");
                    continue;
                }

                entries.Add(new ImageEntry(name, manifest, BranchesOf(branchImages, name)) { CatalogReadable = true, Version = catalog.Current, Directory = directory!,
                    Versions = [.. catalog.Versions.Select(v => v.Id)],
                    VersionBranchCount = rows.First(r => r.Name == name && r.Current).Branches });
            }
        }

        return (new ImageListing(entries, warnings) { PoolFormat = format, VersionRows = rows }, new BranchRecords(branchImages, expectedBranches));
    }

    /// <summary>
    /// Every branch record in one batched read, with no catalog or manifest work: what prune reads under an exclusive catalog hold.
    /// The caller compares the count with the records it got, so a dropped record is never taken for an unused version.
    /// </summary>
    internal async Task<BranchRecords> ReadBranchRecordsAsync(CancellationToken cancellationToken)
    {
        var result = await _runtime.ExecAsync(_engineName, ["sh", "-c", BranchBatchScript], cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"Could not read the branch records (exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}). Nothing was deleted.");
        }

        var records = new List<BranchBase>();
        int? expected = null;
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|', 3);
            if (parts.Length < 2)
            {
                continue;
            }

            switch (parts[0])
            {
                case BranchArchiveTag:
                    ReadBranchBatch(parts[1], records);
                    break;
                case BranchCountTag when int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var counted):
                    expected = counted;
                    break;
                case BranchTag when parts.Length >= 3:
                    records.Add(BaseOfBranch(parts[1], parts[2]));
                    break;
                default:
                    break;
            }
        }

        return new BranchRecords(records, expected);
    }

    private static int LegacyBranchCount(List<BranchBase> branchImages, string image, ImageManifest manifest) =>
        branchImages.Count(b => b.Image == image && b.LegacyCreatedAt >= manifest.BuiltAt);

    private static string[] BranchesOf(List<BranchBase> branchImages, string image) =>
        [.. branchImages.Where(b => b.Image == image).Select(b => b.Name).Order(StringComparer.Ordinal)];

    private static ImageCatalogFile? TryParseCatalog(string base64)
    {
        try
        {
            var catalog = ImageCatalogFile.TryParse(Encoding.UTF8.GetString(Convert.FromBase64String(base64)));
            return catalog is not null && catalog.Versions.All(v => v.Dir == "." || v.Dir == $"versions/{v.Id}") ? catalog : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The format number the listing script extracted from the credentials file. An unreadable file counts as format 1, as
    /// 0.2.2 never read it for <c>image list</c>.
    /// </summary>
    private static int FormatOf(string value, PoolLocation? pool)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var format))
        {
            return 1;
        }

        if (format > EngineCredentials.NewestFormat)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The pool {pool?.ToString() ?? "in this engine"} uses format {format.ToString(CultureInfo.InvariantCulture)}, which this sqlbranch does not read. " +
                "Update the sqlbranch tool and the SqlBranch.Testing package.");
        }

        return format;
    }

    /// <summary>
    /// Whether the name is taken. Format 1 keeps the 0.2.2 rule (the folder exists). On format 2 a name exists when its
    /// catalog has a current version, or when the folder holds a manifest and no catalog (an image an older client wrote,
    /// design D3). Call it under the image lock of the name.
    /// </summary>
    public static async Task<bool> NameExistsAsync(IContainerRuntime runtime, string engineName, string name, int poolFormat, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var folder = Quoting.Shell(ImagePaths.Image(name));
        if (poolFormat < 2)
        {
            var plain = await EngineShell.RunAsync(runtime, engineName, $"if [ -e {folder} ]; then echo SQLBRANCH_EXISTS=yes; else echo SQLBRANCH_EXISTS=no; fi", "checking the image name", cancellationToken).ConfigureAwait(false);
            return plain.Contains("SQLBRANCH_EXISTS=yes", StringComparison.Ordinal);
        }

        var (catalog, legacy) = await ReadNameAsync(runtime, engineName, name, cancellationToken).ConfigureAwait(false);
        return legacy || catalog?.Current is not null;
    }

    /// <summary>Reads the catalog or identifies a legacy image without reading any manifest. Throws for an unreadable catalog.</summary>
    internal static async Task<(ImageCatalogFile? Catalog, bool Legacy)> ReadNameAsync(
        IContainerRuntime runtime, string engineName, string name, CancellationToken cancellationToken)
    {
        var (catalog, legacy, readable) = await TryReadNameAsync(runtime, engineName, name, cancellationToken).ConfigureAwait(false);
        return readable ? (catalog, legacy) : throw InvalidCatalog(name);
    }

    /// <summary>As <see cref="ReadNameAsync"/>, but an unreadable catalog is reported as <c>Readable</c> false instead of an exception; engine failures still throw.</summary>
    internal static async Task<(ImageCatalogFile? Catalog, bool Legacy, bool Readable)> TryReadNameAsync(
        IContainerRuntime runtime, string engineName, string name, CancellationToken cancellationToken)
    {
        var catalogPath = Quoting.Shell(ImageCatalogFile.Path(name));
        var manifestPath = Quoting.Shell(ImagePaths.Manifest(name));
        var output = await EngineShell.RunAsync(runtime, engineName,
            $"if [ -f {catalogPath} ]; then echo SQLBRANCH_CATALOGFILE=$(base64 -w0 {catalogPath}); elif [ -f {manifestPath} ]; then echo SQLBRANCH_CATALOGFILE=legacy; else echo SQLBRANCH_CATALOGFILE=none; fi",
            "checking the image name", cancellationToken).ConfigureAwait(false);
        var value = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("SQLBRANCH_CATALOGFILE=", StringComparison.Ordinal))?["SQLBRANCH_CATALOGFILE=".Length..];
        return value switch
        {
            null or "none" => (null, false, true),
            "legacy" => (null, true, true),
            _ => TryParseCatalog(value) is { } parsed ? (parsed, false, true) : (null, false, false),
        };
    }

    /// <summary>
    /// The manifest of the current version of an image on a format-2 pool, or null when the name does not exist.
    /// Used by <c>branch create</c> (design D3).
    /// </summary>
    public static async Task<ImageManifest?> ReadCurrentManifestAsync(IContainerRuntime runtime, string engineName, string name, CancellationToken cancellationToken) =>
        (await ReadVersionAsync(runtime, engineName, name, null, cancellationToken).ConfigureAwait(false))?.Manifest;

    /// <summary>
    /// One version of an image on a format-2 pool: the current one when <paramref name="versionId"/> is null, otherwise the version of
    /// that ID. Returns null when the name does not exist or its catalog does not list the version. An image an older client wrote
    /// (a manifest and no catalog, D3a) is the current version with a null <see cref="ImageVersionData.Id"/>. The folder and the
    /// manifest come from the same catalog entry.
    /// </summary>
    public static Task<ImageVersionData?> ReadVersionAsync(IContainerRuntime runtime, string engineName, string name, string? versionId, CancellationToken cancellationToken) =>
        ReadVersionAsync(runtime, engineName, name, versionId, firstVersion: false, cancellationToken);

    /// <summary>
    /// As above, and with <paramref name="firstVersion"/> the catalog entry whose <c>dir</c> is "." (the version whose files are at the
    /// top of the image folder), null when no entry has it. Without a catalog that entry is the image an older client wrote.
    /// </summary>
    internal static async Task<ImageVersionData?> ReadVersionAsync(IContainerRuntime runtime, string engineName, string name, string? versionId, bool firstVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var catalogPath = Quoting.Shell(ImageCatalogFile.Path(name));
        var output = await EngineShell.RunAsync(runtime, engineName,
            $"if [ -f {catalogPath} ]; then echo SQLBRANCH_CATALOGFILE=$(base64 -w0 {catalogPath}); else echo SQLBRANCH_CATALOGFILE=none; fi",
            "reading the image catalog", cancellationToken).ConfigureAwait(false);
        var value = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("SQLBRANCH_CATALOGFILE=", StringComparison.Ordinal))?["SQLBRANCH_CATALOGFILE=".Length..];
        string directory;
        string? id = null;
        if (value is null or "none")
        {
            if (versionId is not null)
            {
                return null;
            }

            directory = ".";
        }
        else
        {
            var catalog = TryParseCatalog(value)
                ?? throw InvalidCatalog(name);
            var entry = firstVersion
                ? catalog.Versions.FirstOrDefault(v => v.Dir == ".")
                : (versionId ?? catalog.Current) is { } wanted ? catalog.Versions.FirstOrDefault(v => v.Id == wanted) : null;
            if (entry is null)
            {
                return null;
            }

            id = entry.Id;

            directory = entry.Dir;
        }

        var path = Quoting.Shell($"{ImagePaths.Image(name)}/{directory}/manifest.json");
        var manifestOutput = await EngineShell.RunAsync(runtime, engineName,
            $"if [ -f {path} ]; then echo SQLBRANCH_MANIFEST=$(base64 -w0 {path}); else echo SQLBRANCH_MANIFEST=none; fi",
            "reading the image", cancellationToken).ConfigureAwait(false);
        var text = manifestOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("SQLBRANCH_MANIFEST=", StringComparison.Ordinal))?["SQLBRANCH_MANIFEST=".Length..];
        if (text is null or "none")
        {
            return null;
        }

        var manifest = TryParseManifest(text)
            ?? throw new SqlBranchException(ErrorCodes.OperationFailed, $"The manifest of the image '{name}' cannot be read, so no branch can be made from it.");
        return new ImageVersionData(id, directory, manifest);
    }

    internal static SqlBranchException InvalidCatalog(string name) =>
        new(ErrorCodes.OperationFailed, $"The catalog of the image '{name}' is not valid. Run 'sqlbranch image rm {name}' to remove it.");

    private static ImageManifest? TryParseManifest(string base64)
    {
        try
        {
            return ImageManifest.FromJson(Encoding.UTF8.GetString(Convert.FromBase64String(base64)));
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    private static void ReadBranchBatch(string base64, List<BranchBase> branches)
    {
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(base64));
            using var archive = new TarReader(stream);
            while (archive.GetNextEntry(copyData: false) is { } entry)
            {
                var parts = entry.Name.Split('/');
                if (entry.DataStream is not { } data || parts.Length < 2 || parts[^1] != "branch.json")
                {
                    continue;
                }

                var name = parts[^2];
                try
                {
                    using var document = JsonDocument.Parse(data);
                    branches.Add(BaseOfBranch(name, document.RootElement));
                }
                catch (JsonException)
                {
                    // The ordinary listing counts no reference for it; prune reads the flag and refuses to go on.
                    branches.Add(new BranchBase(name, null, null, null, Unreadable: true));
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidDataException)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed, "Could not read the batch of branch records. Nothing was deleted.");
        }
    }

    /// <summary>The image a <c>branch.json</c> names, or null when the file is not readable JSON or has no <c>image</c>.</summary>
    private static BranchBase BaseOfBranch(string name, string base64)
    {
        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(base64));
            return BaseOfBranch(name, document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new BranchBase(name, null, null, null, Unreadable: true);
        }
    }

    private static BranchBase BaseOfBranch(string name, JsonElement root)
    {
        string? ReadString(string field) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(field, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        DateTimeOffset? legacyCreatedAt = null;
        var legacy = root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("imageVersion", out _) && !root.TryGetProperty("baseKnown", out _);
        if (legacy &&
            root.TryGetProperty("createdAt", out var createdAt) && createdAt.ValueKind == JsonValueKind.String &&
            createdAt.TryGetDateTimeOffset(out var date))
        {
            legacyCreatedAt = date;
        }

        // Readable means what create and reset accept: a record BranchRecord cannot parse is unreadable here too.
        var unreadable = root.ValueKind != JsonValueKind.Object;
        if (!unreadable)
        {
            try
            {
                _ = BranchRecord.FromJson(root.GetRawText());
            }
            catch (JsonException)
            {
                unreadable = true;
            }
        }

        return new BranchBase(name, ReadString("image"), ReadString("imageVersion"), legacyCreatedAt, legacy, unreadable);
    }
}
