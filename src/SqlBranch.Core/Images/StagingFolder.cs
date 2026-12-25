using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SqlBranch.Core.Containers;

namespace SqlBranch.Core.Images;

/// <summary>Total and available bytes of one file system, as <c>df</c> reports them.</summary>
internal readonly record struct Disk(long Total, long Free);

/// <summary>A staged copy in the staging folder.</summary>
internal sealed record StagedCopy(string FileName, string BuildId, long Bytes);

/// <summary>
/// Where <c>image build</c> puts its copy of a local backup (design D1, D3): a folder of root on the engine container's own
/// disk, that SQL Server can open a file in but cannot list or write. The commands here run as root and take only paths that
/// match the fixed pattern of a staged copy.
/// </summary>
internal static partial class StagingFolder
{
    public const string Root = "/sqlbranch-staging";

    /// <summary>What stays free on the engine's disk besides what the build writes there.</summary>
    public const long SpareBytes = 1L << 30;

    /// <summary>Where the head of a backup is written for the early size read (design D2). SQL Server's user can write here.</summary>
    public const string HeadFolder = "/tmp";

    private const string HeadPrefix = "sqlbranch-head-";
    private const string GroupTag = "SQLBRANCH_GROUP=";
    private const string DiskTag = "SQLBRANCH_DF=";
    private const string FileTag = "SQLBRANCH_STAGED|";

    /// <summary>The group is read from the image, not assumed; SQL Server reads a staged copy through it.</summary>
    internal const string CreateScript =
        "g=$(id -g mssql 2>/dev/null || echo 10001); " +
        $"mkdir -p {Root} && chown 0:\"$g\" {Root} && chmod 710 {Root} && echo {GroupTag}$g";

    /// <summary>The same group, without the folder, for a copy that goes into the pool.</summary>
    internal const string GroupScript = "echo " + GroupTag + "$(id -g mssql 2>/dev/null || echo 10001)";

    // A build may delete its file while the folder is read; that is no error.
    internal const string ListScript =
        $"[ ! -d {Root} ] || find {Root} -ignore_readdir_race -maxdepth 1 -type f -printf '{FileTag}%f|%s\\n'";

    internal const string ListHeadsScript =
        $"find {HeadFolder} -ignore_readdir_race -maxdepth 1 -type f -name '{HeadPrefix}*' -printf '{FileTag}%f|%s\\n'";

    internal const string DeleteScript = "rm -f -- \"$1\"";

    /// <summary>The engine's disk first, then the pool.</summary>
    internal const string DiskScript =
        "df -B1 --output=size,avail / /pool | tail -n 2 | while read -r size avail; do echo \"" + DiskTag + "$size $avail\"; done";

    [GeneratedRegex(@"\A(?<id>[0-9a-f]{12})-[0-9a-f]{32}\.bak\z")]
    private static partial Regex FileNamePattern();

    [GeneratedRegex(@"\Asqlbranch-head-(?<id>[0-9a-f]{12})-[0-9a-f]{32}\.bak\z")]
    private static partial Regex HeadNamePattern();

    [GeneratedRegex(@"\A((/sqlbranch-staging|/pool/build/[0-9a-f]{12})/|/tmp/sqlbranch-head-)[0-9a-f]{12}-[0-9a-f]{32}\.bak\z")]
    private static partial Regex CopyPathPattern();

    /// <summary>128 random bits in hex: every login can read a build id in <c>sys.databases</c>, so the name needs more than that.</summary>
    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The path of the copy of build <paramref name="id"/> in <paramref name="folder"/>.</summary>
    public static string CopyPath(string folder, string id, string token) => Checked($"{folder}/{id}-{token}.bak");

    /// <summary>The path of the head file of build <paramref name="id"/>.</summary>
    public static string HeadPath(string id, string token) => Checked($"{HeadFolder}/{HeadPrefix}{id}-{token}.bak");

    private static string Checked(string path) => CopyPathPattern().IsMatch(path)
        ? path
        : throw new SqlBranchException($"'{path}' is not the path of a staged backup.");

    /// <summary>Creates the folder when it is missing and returns the owner a staged copy gets (<c>0:gid</c>).</summary>
    public static async Task<string> CreateAsync(IContainerRuntime runtime, string engineName, CancellationToken cancellationToken)
    {
        var output = await RootAsync(runtime, engineName, ["sh", "-c", CreateScript], "creating the staging folder", cancellationToken).ConfigureAwait(false);
        return Owner(output);
    }

    /// <summary>The owner a staged copy gets (<c>0:gid</c>), read without creating anything.</summary>
    public static async Task<string> ReadOwnerAsync(IContainerRuntime runtime, string engineName, CancellationToken cancellationToken) =>
        Owner(await EngineShell.RunAsync(runtime, engineName, GroupScript, "reading the engine's group", cancellationToken).ConfigureAwait(false));

    private static string Owner(string output)
    {
        var group = Lines(output, GroupTag).FirstOrDefault();
        return uint.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? "0:" + group
            : throw new SqlBranchException("Could not read the engine's group for the staged backup.");
    }

    /// <summary>The staged copies in the folder. Files with other names are not listed; a missing folder holds none.</summary>
    public static Task<IReadOnlyList<StagedCopy>> ListAsync(IContainerRuntime runtime, string engineName, CancellationToken cancellationToken) =>
        ListAsync(runtime, engineName, ListScript, FileNamePattern(), "listing the staging folder", cancellationToken);

    /// <summary>The head files in <see cref="HeadFolder"/>, only those with exactly the name a build gives one.</summary>
    public static Task<IReadOnlyList<StagedCopy>> ListHeadsAsync(IContainerRuntime runtime, string engineName, CancellationToken cancellationToken) =>
        ListAsync(runtime, engineName, ListHeadsScript, HeadNamePattern(), "listing the backup heads", cancellationToken);

    private static async Task<IReadOnlyList<StagedCopy>> ListAsync(
        IContainerRuntime runtime, string engineName, string script, Regex names, string what, CancellationToken cancellationToken)
    {
        var output = await RootAsync(runtime, engineName, ["sh", "-c", script], what, cancellationToken).ConfigureAwait(false);
        var copies = new List<StagedCopy>();
        foreach (var line in Lines(output, FileTag))
        {
            var fields = line.Split('|');
            if (fields.Length == 2 && names.Match(fields[0]) is { Success: true } name &&
                long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
            {
                copies.Add(new StagedCopy(fields[0], name.Groups["id"].Value, bytes));
            }
        }

        return copies;
    }

    /// <summary>
    /// Deletes one staged copy, in the staging folder or in a build folder. A missing file is not an error. A failure does not
    /// name the file, because its name holds the token.
    /// </summary>
    public static async Task DeleteAsync(IContainerRuntime runtime, string engineName, string path, CancellationToken cancellationToken)
    {
        try
        {
            await RootAsync(runtime, engineName, ["sh", "-c", DeleteScript, "sh", Checked(path)], "removing the staged backup", cancellationToken).ConfigureAwait(false);
        }
        catch (SqlBranchException ex) when (ex.Message.Contains(path, StringComparison.Ordinal))
        {
            throw new SqlBranchException(ex.Code, ex.Message.Replace(path, "the staged backup", StringComparison.Ordinal));
        }
    }

    /// <summary>One <c>df</c> call for the engine's own disk and the pool.</summary>
    public static async Task<(Disk Engine, Disk Pool)> ReadDisksAsync(IContainerRuntime runtime, string engineName, CancellationToken cancellationToken)
    {
        var output = await EngineShell.RunAsync(runtime, engineName, DiskScript, "reading the free disk space", cancellationToken).ConfigureAwait(false);
        var disks = new List<Disk>();
        foreach (var line in Lines(output, DiskTag))
        {
            var fields = line.Split(' ');
            if (fields.Length == 2 && long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var total) &&
                long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var free))
            {
                disks.Add(new Disk(total, free));
            }
        }

        return disks.Count == 2 ? (disks[0], disks[1]) : throw new SqlBranchException("Could not read the free disk space.");
    }

    /// <summary>
    /// Whether the copy goes to the engine's own disk (design D3). A managed pool is a sparse file on the container host's disk,
    /// so it grows on that disk whatever <c>df</c> says; a plain pool is on it when both report the same numbers.
    /// </summary>
    public static bool UseEngineDisk(bool managedPool, Disk engine, Disk pool, long backupBytes, long? restoredBytes)
    {
        if (managedPool || engine == pool)
        {
            return restoredBytes is { } restored && engine.Free >= backupBytes + restored + SpareBytes;
        }

        return engine.Free >= backupBytes + SpareBytes;
    }

    private static IEnumerable<string> Lines(string output, string tag) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith(tag, StringComparison.Ordinal))
            .Select(l => l[tag.Length..]);

    private static async Task<string> RootAsync(
        IContainerRuntime runtime, string engineName, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecAsRootAsync(engineName, command, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var detail = result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            throw new SqlBranchException($"The engine could not do this step ({what}), exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}{(detail is null ? string.Empty : ": " + detail)}.");
        }

        return result.StdOut;
    }
}
