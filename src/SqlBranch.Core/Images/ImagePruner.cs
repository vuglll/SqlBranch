using System.Globalization;
using System.Text;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Secrets;

namespace SqlBranch.Core.Images;

/// <summary>A version or a name that prune left alone (design D8): <see cref="Version"/> is null for a whole name.</summary>
/// <param name="Image">The image name.</param>
/// <param name="Version">The version ID for <c>export_in_progress</c>, otherwise null.</param>
/// <param name="Reason"><c>export_in_progress</c>, <c>image_busy</c>, <c>catalog_busy</c> or <c>catalog_unreadable</c>.</param>
public sealed record ImagePruneSkip(string Image, string? Version, string Reason);

/// <summary>What a prune did, also when it stopped early.</summary>
/// <param name="Removed">The IDs it unlisted, names in ordinal order and oldest first within a name. An ID is listed once it is unlisted, even if deleting its files failed.</param>
/// <param name="Skipped">What it left alone.</param>
/// <param name="Failure">Why it stopped, or null when it finished.</param>
public sealed record ImagePruneResult(IReadOnlyList<string> Removed, IReadOnlyList<ImagePruneSkip> Skipped, SqlBranchException? Failure);

/// <summary>
/// <c>image prune --keep n</c> on a format-2 pool (design D8): for every name, keep the newest n versions, the current one and every
/// version a branch was cloned from; unlist the rest, then delete their files. It never waits: a name that is busy is skipped.
/// </summary>
public sealed class ImagePruner(
    IContainerRuntime runtime, IEngineConnector connector, SecretRedactor redactor, string engineName = ContainerLabels.EngineName, TimeProvider? time = null)
{
    internal const string Busy = "image_busy";
    internal const string CatalogBusy = "catalog_busy";
    internal const string CatalogUnreadable = "catalog_unreadable";
    internal const string ExportInProgress = "export_in_progress";

    private const string BadTag = "SQLBRANCH_PRUNEBAD=";
    private const string TopManifestTag = "SQLBRANCH_TOPMANIFEST=";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Runs after a name's versions were unlisted and its catalog lock was given back, before any file is deleted. A test holds the prune here.</summary>
    internal Func<string, CancellationToken, Task>? BeforeDeletion { get; init; }

    /// <summary>Checks that the running engine is on a finished format-2 pool before pruning versions.</summary>
    public async Task CheckPrerequisitesAsync(FoundPool pool, int fallbackPort, CancellationToken cancellationToken)
    {
        await using var engine = await BranchEngine.OpenAsync(runtime, connector, redactor, engineName, pool, fallbackPort,
            requireFormat2: true, cancellationToken, keepSession: false).ConfigureAwait(false);
        await engine.RequireWritableAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Prunes every image name. The engine and format refusals are thrown (exit 3); everything after the first read is reported in the
    /// result, so a failed run still says what it removed and skipped.
    /// </summary>
    public async Task<ImagePruneResult> PruneAsync(FoundPool pool, int fallbackPort, int keep, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);
        await using var engine = await BranchEngine.OpenAsync(runtime, connector, redactor, engineName, pool, fallbackPort,
            requireFormat2: true, cancellationToken).ConfigureAwait(false);
        await engine.RequireWritableAsync(cancellationToken).ConfigureAwait(false);

        var run = new Run(engine, new ImageCatalog(runtime, engineName), keep, _time.GetUtcNow());
        SqlBranchException? failure = null;
        try
        {
            // One batched read of every branch record before the first name; a record that cannot be read stops everything (D8).
            var (listing, branches) = await run.Catalog.ReadAsync(pool.Location, engine.Credentials, batchBranches: true, cancellationToken).ConfigureAwait(false);
            RequireReadable(branches);
            foreach (var name in listing.VersionRows.Select(r => r.Name).Distinct(StringComparer.Ordinal))
            {
                var legacy = branches.Records.Where(b => b.Legacy && b.Image == name).Select(b => b.Name).Order(StringComparer.Ordinal).ToList();
                await PruneNameAsync(run, name, legacy, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (SqlBranchException ex)
        {
            failure = new SqlBranchException(ex.Code, redactor.Redact(ex.Message));
        }

        return new ImagePruneResult(run.Removed, run.Skipped, failure);
    }

    private async Task PruneNameAsync(Run run, string name, List<string> legacyBranches, CancellationToken cancellationToken)
    {
        var session = run.Engine.Session;
        var held = new Stack<string>();
        try
        {
            // Lock order: branch locks for adoption, the writer reservation, the catalog, the export lock. Nothing waits.
            foreach (var branch in legacyBranches)
            {
                if (!await EngineLocks.TryTakeAsync(session, EngineLocks.Branch(branch), cancellationToken).ConfigureAwait(false))
                {
                    run.Skipped.Add(new ImagePruneSkip(name, null, Busy));
                    return;
                }

                held.Push(EngineLocks.Branch(branch));
            }

            if (!await EngineLocks.TryTakeAsync(session, EngineLocks.Image(name), cancellationToken).ConfigureAwait(false))
            {
                run.Skipped.Add(new ImagePruneSkip(name, null, Busy));
                return;
            }

            held.Push(EngineLocks.Image(name));
            await ImageWriterLocks.MarkAsync(session, name, ImageWriterKind.Prune, cancellationToken).ConfigureAwait(false);
            held.Push(ImageWriterLocks.Marker(name, ImageWriterKind.Prune));

            // The format is read again under the lock (D8 of F4a): an upgrade that began meanwhile ends the run.
            await run.Engine.RecheckFormatAsync(cancellationToken).ConfigureAwait(false);
            run.Engine.RequireFormat2();

            var (catalog, legacyImage, readable) = await ImageCatalog.TryReadNameAsync(runtime, engineName, name, cancellationToken).ConfigureAwait(false);
            if (!readable)
            {
                run.Skipped.Add(new ImagePruneSkip(name, null, CatalogUnreadable));
                return;
            }

            if (legacyImage)
            {
                // An image an older client wrote after the upgrade gets its first version now (F4a D7), then its catalog.
                await ImageVersions.PublishAsync(runtime, engineName, name, new FixedClock(run.Start), cancellationToken).ConfigureAwait(false);
                (catalog, _) = await ImageCatalog.ReadNameAsync(runtime, engineName, name, cancellationToken).ConfigureAwait(false);
            }

            if (catalog is null)
            {
                return;
            }

            await ImageVersions.RemoveCatalogTemporaryAsync(runtime, engineName, name, cancellationToken).ConfigureAwait(false);
            if (legacyBranches.Count > 0)
            {
                await AdoptBranchesAsync(run, name, legacyBranches, cancellationToken).ConfigureAwait(false);
            }

            await PruneLockedAsync(run, name, catalog, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            while (held.Count > 0)
            {
                await EngineLocks.ReleaseAsync(session, held.Pop(), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Writes a base into every legacy record of the name (F4a D7): the first version when the branch was created at or after its <c>builtAt</c>, otherwise an unknown base.</summary>
    private async Task AdoptBranchesAsync(Run run, string name, List<string> branches, CancellationToken cancellationToken)
    {
        var first = await ImageCatalog.ReadVersionAsync(runtime, engineName, name, null, firstVersion: true, cancellationToken).ConfigureAwait(false);
        foreach (var branch in branches)
        {
            var (exists, record) = await run.Engine.ReadRecordAsync(branch, cancellationToken).ConfigureAwait(false);
            if (!exists)
            {
                continue;
            }

            if (record is null || NameRules.Problem(record.Image, forBranch: false) is not null)
            {
                throw Unreadable(branch);
            }

            // Another command may have written the base since the scan.
            if (record.Image != name || record.BaseKnown is not null || record.ImageVersion is not null)
            {
                continue;
            }

            var bound = first?.Id is not null && record.CreatedAt >= first.Manifest.BuiltAt;
            await run.Engine.WriteRecordAsync(branch, record with { BaseKnown = bound, ImageVersion = bound ? first!.Id : null }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The reference check, the unlisting and the deletion for one name, under its writer reservation.</summary>
    private async Task PruneLockedAsync(Run run, string name, ImageCatalogFile catalog, CancellationToken cancellationToken)
    {
        var session = run.Engine.Session;
        var versions = catalog.Versions.OrderByDescending(v => v.Id, StringComparer.Ordinal).ToList();
        var topManifest = catalog.Versions.Any(v => v.Dir == ".") ? null : await ReadTopManifestAsync(name, cancellationToken).ConfigureAwait(false);

        // The catalog lock is held only for the reference check, the file check and the catalog rewrite. A name with nothing to
        // unlist and no leftover only tests it.
        ImageManifest? firstToDelete = null;
        if (versions.Count > run.Keep || topManifest is not null)
        {
            if (!await EngineLocks.TryTakeAsync(session, CatalogLocks.Catalog(name), cancellationToken).ConfigureAwait(false))
            {
                run.Skipped.Add(new ImagePruneSkip(name, null, CatalogBusy));
                return;
            }

            try
            {
                firstToDelete = await UnlistAsync(run, name, catalog, versions, topManifest, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await EngineLocks.ReleaseAsync(session, CatalogLocks.Catalog(name), CancellationToken.None).ConfigureAwait(false);
            }
        }

        else
        {
            // Nothing to unlist, so no hold and no record read; a create or reset that is running still shows as a skip.
            if (!await EngineLocks.TryTakeAsync(session, CatalogLocks.Catalog(name), cancellationToken).ConfigureAwait(false))
            {
                run.Skipped.Add(new ImagePruneSkip(name, null, CatalogBusy));
                return;
            }

            await EngineLocks.ReleaseAsync(session, CatalogLocks.Catalog(name), CancellationToken.None).ConfigureAwait(false);
        }

        // The catalog lock is back, the reservation is still held: only now do files go.
        if (BeforeDeletion is { } hook)
        {
            await hook(name, cancellationToken).ConfigureAwait(false);
        }

        if (firstToDelete is not null)
        {
            await DeleteFirstVersionAsync(name, firstToDelete, cancellationToken).ConfigureAwait(false);
        }

        var problems = await ImageVersions.RemoveUnlistedAsync(runtime, engineName, name).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The versions of the image '{name}' were unlisted, but deleting some files failed: {string.Join("; ", problems)}. " +
                "'sqlbranch status' lists what is left. Run 'sqlbranch image prune' again to finish.");
        }
    }

    /// <summary>
    /// Under the exclusive catalog lock: read every branch record again, decide what goes, check the first version's files, and
    /// rewrite the catalog. Returns the manifest of the first version whose files are now left to delete, or null.
    /// </summary>
    private async Task<ImageManifest?> UnlistAsync(
        Run run, string name, ImageCatalogFile catalog, List<ImageVersionRef> newestFirst, ImageManifest? leftover, CancellationToken cancellationToken)
    {
        var session = run.Engine.Session;
        var records = await run.Catalog.ReadBranchRecordsAsync(cancellationToken).ConfigureAwait(false);
        RequireReadable(records);

        var first = catalog.Versions.FirstOrDefault(v => v.Dir == ".");
        var kept = newestFirst.Take(run.Keep).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        if (catalog.Current is not null)
        {
            kept.Add(catalog.Current);
        }

        ImageVersionData? firstData = null;
        if (first is not null)
        {
            firstData = await ImageCatalog.ReadVersionAsync(runtime, engineName, name, null, firstVersion: true, cancellationToken).ConfigureAwait(false);
        }

        foreach (var record in records.Records.Where(b => b.Image == name))
        {
            if (record.Version is { } pinned)
            {
                kept.Add(pinned);
            }
            else if (record.Legacy && first is not null && firstData is not null && record.LegacyCreatedAt >= firstData.Manifest.BuiltAt)
            {
                // A record no command adopted yet binds to the first version only (F4a D7); never to a newer one.
                kept.Add(first.Id);
            }
        }

        var candidates = new List<ImageVersionRef>();
        for (var i = newestFirst.Count - 1; i >= 0; i--)
        {
            var version = newestFirst[i];
            if (kept.Contains(version.Id))
            {
                continue;
            }

            if (await EngineLocks.IsHeldWithoutTakingAsync(session, CatalogLocks.Export(version.Id), cancellationToken).ConfigureAwait(false))
            {
                run.Skipped.Add(new ImagePruneSkip(name, version.Id, ExportInProgress));
                continue;
            }

            candidates.Add(version);
        }

        // The first version's files are named by its manifest. Check every name before anything is unlisted or deleted.
        ImageManifest? firstToDelete = leftover;
        if (candidates.Any(v => v.Dir == "."))
        {
            firstToDelete = firstData?.Manifest ?? throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The first version of the image '{name}' has no readable manifest at {ImagePaths.Manifest(name)}, so its files cannot be checked and nothing of it was deleted.");
            await RequireFirstVersionFilesAsync(name, firstToDelete, $"the first version {first!.Id}", cancellationToken).ConfigureAwait(false);
        }
        else if (leftover is not null)
        {
            await RequireFirstVersionFilesAsync(name, leftover, "the leftover first version", cancellationToken).ConfigureAwait(false);
        }

        if (candidates.Count == 0)
        {
            return firstToDelete;
        }

        var gone = candidates.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        var next = new ImageCatalogFile(name, catalog.Current, [.. catalog.Versions.Where(v => !gone.Contains(v.Id))]);
        try
        {
            await EngineShell.RunAsync(runtime, engineName, ImageVersions.CatalogScript(ImagePaths.Image(name), next),
                "unlisting the versions", cancellationToken).ConfigureAwait(false);
        }
        catch (SqlBranchException ex)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The versions of the image '{name}' could not be unlisted ({ex.Message}). They stay listed and nothing was deleted.");
        }

        run.Removed.AddRange(candidates.Select(v => v.Id));
        return firstToDelete;
    }

    /// <summary>
    /// D8: every manifest name is a plain file name directly under <c>data/</c>, names a regular file and is not a link, and the data
    /// folder is not a link. A named file that does not exist is accepted: an earlier run may have deleted it. Throws <c>operation_failed</c> naming the image and the file; nothing has been changed yet.
    /// </summary>
    private async Task RequireFirstVersionFilesAsync(string name, ImageManifest manifest, string what, CancellationToken cancellationToken)
    {
        var files = manifest.Files.Select(f => f.FileName).ToList();
        foreach (var file in files)
        {
            if (!IsPlainName(file))
            {
                throw Violation(name, file, what);
            }
        }

        var output = await EngineShell.RunAsync(runtime, engineName, ValidateScript(name, files), "checking the files of the first version", cancellationToken).ConfigureAwait(false);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(BadTag, StringComparison.Ordinal))
            {
                continue;
            }

            var tag = line[BadTag.Length..];
            if (tag == "data")
            {
                throw Violation(name, "data", what);
            }

            if (tag.StartsWith("file:", StringComparison.Ordinal) &&
                int.TryParse(tag["file:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < files.Count)
            {
                throw Violation(name, files[index], what);
            }

            throw Violation(name, tag, what);
        }
    }

    private static SqlBranchException Violation(string name, string file, string what) =>
        new(ErrorCodes.OperationFailed,
            $"Prune stopped: {what} of the image '{name}' names '{file}', which is not a regular file directly under {ImagePaths.Data(name)} " +
            "(a link, another kind of file or a path). Nothing of that version was unlisted or deleted, and no further image was pruned.");

    /// <summary>A name directly under the data folder: not empty, not <c>.</c> or <c>..</c>, no separator of either kind, not absolute, no control character.</summary>
    internal static bool IsPlainName(string file) =>
        !string.IsNullOrEmpty(file) && file is not ("." or "..") &&
        file.IndexOfAny(['/', '\\']) < 0 && !file.Any(char.IsControl) && !Path.IsPathRooted(file) && file.Trim() == file;

    internal static string ValidateScript(string name, IReadOnlyList<string> files)
    {
        var script = new StringBuilder();
        // A name that no longer exists is fine (an earlier attempt deleted it); a link, or anything that exists and is not the right kind, is not.
        var data = Quoting.Shell(ImagePaths.Data(name));
        script.Append(CultureInfo.InvariantCulture, $"if [ -L {data} ] || {{ [ -e {data} ] && [ ! -d {data} ]; }}; then echo {BadTag}data; fi; ");
        for (var i = 0; i < files.Count; i++)
        {
            var path = Quoting.Shell($"{ImagePaths.Data(name)}/{files[i]}");
            script.Append(CultureInfo.InvariantCulture, $"if [ -L {path} ] || {{ [ -e {path} ] && [ ! -f {path} ]; }}; then echo {BadTag}file:{i}; fi; ");
        }

        script.Append("true");
        return script.ToString();
    }

    /// <summary>The first version's files only, in the order D8 gives: the named files, <c>data/</c> if it is empty, then the manifest.</summary>
    private async Task DeleteFirstVersionAsync(string name, ImageManifest manifest, CancellationToken cancellationToken)
    {
        var data = ImagePaths.Data(name);
        var files = manifest.Files.Select(f => $"{data}/{f.FileName}").Distinct(StringComparer.Ordinal).Select(Quoting.Shell).ToList();
        string[] steps =
        [
            .. files.Count == 0 ? [] : new[] { $"rm -f {string.Join(' ', files)}" },
            $"if [ -d {Quoting.Shell(data)} ] && [ -z \"$(ls -A {Quoting.Shell(data)})\" ]; then rmdir {Quoting.Shell(data)}; fi",
            $"rm -f {Quoting.Shell(ImagePaths.Manifest(name))}",
        ];
        foreach (var step in steps)
        {
            try
            {
                await EngineShell.RunAsync(runtime, engineName, step, "deleting the first version's files", cancellationToken).ConfigureAwait(false);
            }
            catch (SqlBranchException ex)
            {
                throw new SqlBranchException(ErrorCodes.OperationFailed,
                    $"The first version of the image '{name}' is unlisted, but deleting its files failed ({ex.Message}). " +
                    $"Its files are left at {data} and {ImagePaths.Manifest(name)}. 'sqlbranch status' lists them; run 'sqlbranch image prune' again after fixing the fault.");
            }
        }
    }

    private async Task<ImageManifest?> ReadTopManifestAsync(string name, CancellationToken cancellationToken)
    {
        var path = Quoting.Shell(ImagePaths.Manifest(name));
        var output = await EngineShell.RunAsync(runtime, engineName,
            $"if [ -f {path} ]; then echo {TopManifestTag}$(base64 -w0 {path}); else echo {TopManifestTag}none; fi", "reading the first manifest", cancellationToken).ConfigureAwait(false);
        var text = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith(TopManifestTag, StringComparison.Ordinal))?[TopManifestTag.Length..];
        if (text is null or "none")
        {
            return null;
        }

        try
        {
            return ImageManifest.FromJson(Encoding.UTF8.GetString(Convert.FromBase64String(text)));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The manifest {ImagePaths.Manifest(name)} left by an earlier prune of the image '{name}' cannot be read, so its files cannot be checked and nothing was deleted.");
        }
    }

    private static void RequireReadable(ImageCatalog.BranchRecords records)
    {
        foreach (var record in records.Records)
        {
            if (record.Unreadable || record.Image is null || NameRules.Problem(record.Image, forBranch: false) is not null)
            {
                throw Unreadable(record.Name);
            }
        }

        if (records.Expected is { } expected && expected != records.Records.Count)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                "Not every branch record could be read (a record changed or could not be opened during the read). Nothing more was deleted. Run the command again.");
        }
    }

    private static SqlBranchException Unreadable(string branch) =>
        new(ErrorCodes.OperationFailed,
            $"The record of branch '{branch}' ({BranchPaths.Json(branch)}) cannot be read, so SqlBranch does not know which image version it needs. " +
            $"Nothing more was deleted. Remove the branch with 'sqlbranch branch rm {branch}', then run the command again.");

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>State of one prune run.</summary>
    private sealed class Run(BranchEngine engine, ImageCatalog catalog, int keep, DateTimeOffset start)
    {
        public BranchEngine Engine { get; } = engine;

        public ImageCatalog Catalog { get; } = catalog;

        public int Keep { get; } = keep;

        public DateTimeOffset Start { get; } = start;

        public List<string> Removed { get; } = [];

        public List<ImagePruneSkip> Skipped { get; } = [];
    }
}
