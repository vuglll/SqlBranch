using System.Text;
using System.Text.RegularExpressions;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;

namespace SqlBranch.Core.Tests.Fakes;

/// <summary>
/// A format-2 pool for <c>image prune</c>: the images, catalogs and branch records of <see cref="UpgradeWorld"/>, and on top of it the
/// first versions' data folders, the nested version folders and the deletes prune issues. Every engine script is kept in order, with
/// the application locks the session held when a delete ran, so a test can check what was deleted and under which locks.
/// </summary>
internal sealed partial class PruneWorld
{
    public const string First = "20261201T020000000Z";
    public const string Second = "20261202T020000000Z";
    public const string Third = "20261203T020000000Z";
    public const string Fourth = "20261204T020000000Z";

    public PruneWorld()
    {
        Pool = new UpgradeWorld();
        Format2Pool.Apply(Pool.World);
        var inner = World.Runtime.ExecHandler;
        World.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Join(' ', command);
            Scripts.Add(script);
            return Handle(script) ?? inner(container, command);
        };
    }

    public UpgradeWorld Pool { get; }

    public CliWorld World => Pool.World;

    /// <summary>Every engine script, in order.</summary>
    public List<string> Scripts { get; } = [];

    /// <summary>The scripts that deleted something, and the exclusive locks the session held when each ran.</summary>
    public List<(string Script, string[] Locks)> Deletes { get; } = [];

    /// <summary>Entries of an image's <c>data/</c> folder by name; absent until a test or the first read makes the default two files.</summary>
    public Dictionary<string, Dictionary<string, EntryKind>> Data { get; } = [];

    /// <summary>Images whose <c>data</c> is a symbolic link.</summary>
    public HashSet<string> DataIsLink { get; } = [];

    /// <summary>Returns stderr text to fail the delete script it is given.</summary>
    public Func<string, string?>? FailDelete { get; set; }

    /// <summary>Runs before the batched read of branch records with the number of such reads before it.</summary>
    public Action<int>? BeforeBranchRead { get; set; }

    /// <summary>Replaces the count line of the batched read: a read that dropped a record.</summary>
    public int? BranchCountOverride { get; set; }

    /// <summary>How many batched branch reads (the scan of the listing excluded) ran so far.</summary>
    public int BranchReads { get; private set; }

    /// <summary>Folders under <c>versions/</c> that exist whether or not a catalog lists them.</summary>
    public HashSet<(string Name, string Id)> VersionFolders { get; } = [];

    public enum EntryKind
    {
        Regular,
        Link,
        Directory,
    }

    /// <summary>Adds an image with versions oldest first; the first one is the top-level one. <paramref name="files"/> names its manifest files.</summary>
    public void AddImage(string name, string current, string[] ids, params string[] files)
    {
        Pool.Images[name] = new UpgradeWorld.FakeImage(name, true, null, null) { FileNames = files.Length == 0 ? null : files };
        Pool.SetVersions(name, current, [.. ids.Select(id => (id, 8L << 20))]);
        foreach (var id in ids.Skip(1))
        {
            VersionFolders.Add((name, id));
        }
    }

    public static string Id(string name, string stamp) => $"{name}@{stamp}";

    public ImageCatalogFile CatalogOf(string name) => ImageCatalogFile.TryParse(Pool.CatalogOf(name)!)!;

    public IReadOnlyList<string> ListedVersions(string name) => [.. CatalogOf(name).Versions.Select(v => v.Id)];

    public Dictionary<string, EntryKind> DataOf(string name)
    {
        if (!Data.TryGetValue(name, out var entries))
        {
            var image = Pool.Images[name];
            var manifest = ImageManifest.FromJson(Encoding.UTF8.GetString(Convert.FromBase64String(UpgradeWorld.Manifest(image))));
            entries = manifest.Files.ToDictionary(f => f.FileName, _ => EntryKind.Regular, StringComparer.Ordinal);
            Data[name] = entries;
        }

        return entries;
    }

    public (int Exit, string Out, string Err) Run(params string[] args) => Pool.Run(args);

    /// <summary>Runs <c>image prune --keep &lt;keep&gt; --format json</c>.</summary>
    public PruneOutcome Prune(string keep = "1")
    {
        var run = Pool.Run("image", "prune", "--keep", keep, "--format", "json");
        return new PruneOutcome(run.Exit, run.Out, run.Err);
    }

    /// <summary>The script that rewrote the catalog of <paramref name="name"/>, if any ran.</summary>
    public int CatalogWrites(string name) => Pool.Writes.Count(w => w == "catalog:" + name);

    /// <summary>A <c>TimeProvider</c> that always says the same time.</summary>
    public sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>The result of one <c>image prune</c>.</summary>
    public sealed class PruneOutcome
    {
        public PruneOutcome(int exit, string output, string error)
        {
            Exit = exit;
            Out = output;
            Err = error;
            Root = System.Text.Json.JsonDocument.Parse(output).RootElement.Clone();
        }

        public int Exit { get; }

        public string Out { get; }

        public string Err { get; }

        public System.Text.Json.JsonElement Root { get; }

        public IReadOnlyList<string> Removed => [.. Root.GetProperty("removed").EnumerateArray().Select(e => e.GetString()!)];

        public IReadOnlyList<(string Image, string? Version, string Reason)> Skipped =>
            [.. Root.GetProperty("skipped").EnumerateArray().Select(e => (e.GetProperty("image").GetString()!, e.GetProperty("version").GetString(), e.GetProperty("reason").GetString()!))];

        public string? ErrorCode => Root.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;

        public string ErrorMessage => Root.GetProperty("error").GetProperty("message").GetString()!;
    }

    private ContainerResult? Handle(string script)
    {
        if (script == StatusReporter.ListingScript)
        {
            // What status lists of the pool comes from the same state prune changes.
            World.Host.TopManifests.Clear();
            World.Host.TopManifests.AddRange(Pool.Images.Values.Where(i => i.HasManifest && i.CatalogBase64 is not null && !CatalogOf(i.Name).Versions.Any(v => v.Dir == ".")).Select(i => i.Name));
            World.Host.VersionFolders.Clear();
            World.Host.VersionFolders.AddRange(VersionFolders.Select(v => (v.Name, v.Id)));
        }

        if (script == ImageCatalog.BranchBatchScript)
        {
            BeforeBranchRead?.Invoke(BranchReads);
            BranchReads++;
            var lines = Pool.Records.Select(b => $"SQLBRANCH_BRANCHJSON|{b.Key}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(b.Value))}")
                .Append($"SQLBRANCH_BRANCHCOUNT|{BranchCountOverride ?? Pool.Records.Count}");
            return FakeContainerRuntime.Ok(string.Join('\n', lines));
        }

        var top = TopManifest().Match(script);
        if (top.Success)
        {
            var image = Pool.Images.GetValueOrDefault(top.Groups["n"].Value);
            return FakeContainerRuntime.Ok("SQLBRANCH_TOPMANIFEST=" + (image is { HasManifest: true } ? UpgradeWorld.Manifest(image) : "none"));
        }

        if (script.Contains("SQLBRANCH_PRUNEBAD=", StringComparison.Ordinal))
        {
            return Validate(script);
        }

        var rmFiles = RemoveFiles().Match(script);
        if (rmFiles.Success)
        {
            return RemoveEntries(script, rmFiles.Groups["n"].Value, Regex.Matches(script, @"'/pool/images/[^/']+/data/(?<f>[^']+)'").Select(m => m.Groups["f"].Value));
        }

        var rmdir = RemoveDataFolder().Match(script);
        if (rmdir.Success)
        {
            var name = rmdir.Groups["n"].Value;
            if (FailedDelete(script) is { } failed)
            {
                return failed;
            }

            Deletes.Add((script, Held()));
            if (DataOf(name).Count == 0)
            {
                DataGone.Add(name);
            }

            return FakeContainerRuntime.Ok();
        }

        var rmManifest = RemoveManifest().Match(script);
        if (rmManifest.Success)
        {
            var name = rmManifest.Groups["n"].Value;
            if (FailedDelete(script) is { } failed)
            {
                return failed;
            }

            Deletes.Add((script, Held()));
            Pool.Images[name] = Pool.Images[name] with { HasManifest = false };
            return FakeContainerRuntime.Ok();
        }

        var list = ListVersions().Match(script);
        if (list.Success)
        {
            var name = list.Groups["n"].Value;
            return FakeContainerRuntime.Ok(string.Join('\n', VersionFolders.Where(v => v.Name == name).Select(v => v.Id)));
        }

        var rmVersion = RemoveVersion().Match(script);
        if (rmVersion.Success)
        {
            if (FailedDelete(script) is { } failed)
            {
                return failed;
            }

            Deletes.Add((script, Held()));
            var name = rmVersion.Groups["n"].Value;
            var id = rmVersion.Groups["id"].Value;
            VersionFolders.Remove((name, id));
            Pool.VersionManifests.Remove((name, "versions/" + id));
            return FakeContainerRuntime.Ok();
        }

        return null;
    }

    /// <summary>Images whose empty <c>data/</c> folder was removed.</summary>
    public HashSet<string> DataGone { get; } = [];

    private string[] Held() => [.. World.Connector.HeldLocks];

    private ContainerResult? FailedDelete(string script) =>
        FailDelete?.Invoke(script) is { } stderr ? FakeContainerRuntime.Fail(1, stderr) : null;

    private ContainerResult RemoveEntries(string script, string name, IEnumerable<string> files)
    {
        if (FailedDelete(script) is { } failed)
        {
            return failed;
        }

        Deletes.Add((script, Held()));
        var entries = DataOf(name);
        foreach (var file in files)
        {
            if (entries.TryGetValue(file, out var kind) && kind == EntryKind.Directory)
            {
                return FakeContainerRuntime.Fail(1, $"rm: cannot remove '/pool/images/{name}/data/{file}': Is a directory");
            }

            entries.Remove(file);
        }

        return FakeContainerRuntime.Ok();
    }

    private ContainerResult Validate(string script)
    {
        var name = Regex.Match(script, @"-L '/pool/images/(?<n>[^/']+)/data'").Groups["n"].Value;
        var lines = new List<string>();
        if (DataIsLink.Contains(name))
        {
            lines.Add("SQLBRANCH_PRUNEBAD=data");
        }

        var entries = DataOf(name);
        foreach (Match match in Regex.Matches(script, @"-L '/pool/images/[^/']+/data/(?<f>[^']+)' \] \|\| \{ \[ -e '[^']+' \] && \[ ! -f '[^']+' \]; \}; then echo SQLBRANCH_PRUNEBAD=file:(?<i>\d+)"))
        {
            var file = match.Groups["f"].Value;
            if (entries.TryGetValue(file, out var kind) && kind != EntryKind.Regular)
            {
                lines.Add("SQLBRANCH_PRUNEBAD=file:" + match.Groups["i"].Value);
            }
        }

        return FakeContainerRuntime.Ok(string.Join('\n', lines));
    }

    [GeneratedRegex(@"^if \[ -f '/pool/images/(?<n>[^/']+)/manifest\.json' \]; then echo SQLBRANCH_TOPMANIFEST=")]
    private static partial Regex TopManifest();

    [GeneratedRegex(@"^rm -f '/pool/images/(?<n>[^/']+)/data/")]
    private static partial Regex RemoveFiles();

    [GeneratedRegex(@"^if \[ -d '/pool/images/(?<n>[^/']+)/data' \] && \[ -z ")]
    private static partial Regex RemoveDataFolder();

    [GeneratedRegex(@"^rm -f '/pool/images/(?<n>[^/']+)/manifest\.json'$")]
    private static partial Regex RemoveManifest();

    [GeneratedRegex(@"^ls -1A '/pool/images/(?<n>[^/']+)/versions' 2>/dev/null \|\| true$")]
    private static partial Regex ListVersions();

    [GeneratedRegex(@"^rm -rf '/pool/images/(?<n>[^/']+)/versions/(?<id>[^']+)'$")]
    private static partial Regex RemoveVersion();
}
