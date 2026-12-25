using SqlBranch.Core.Containers;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Engine;

/// <summary>
/// Keeps SQL that runs in the engine away from the password file (design D1, D2, D4). The file belongs to root, and it
/// and its folder sit in sticky folders of root, so SQL Server's user can still create its own files there but cannot
/// write, delete, rename or replace the file. The scripts here know nothing about the file's content or format.
/// </summary>
internal static class CredentialsProtection
{
    private const string LinkPrefix = "SQLBRANCH_HARDEN_LINK=";

    private const string Protected = "SQLBRANCH_PROTECTED=yes";

    // The group is read from the image, not assumed.
    private const string EngineGroup = "g=$(id -g mssql 2>/dev/null || echo 10001); ";

    /// <summary>
    /// The repair, run as root. It changes owners and modes only. It exits 3 and names the path when the engine folder
    /// or the file is a link or something else than a normal folder or file, because root must not follow a link.
    /// Otherwise it exits 0, also when the storage refuses a change: it stops there and says
    /// <c>SQLBRANCH_HARDEN=refused</c>, and <see cref="CheckScript"/> turns that into a warning. Mode comes before owner,
    /// so SQL Server never loses write access to the folders. <paramref name="root"/> is the pool; tests pass a
    /// temporary folder.
    /// </summary>
    internal static string HardenScript(string root = ContainerLabels.PoolMountPath) =>
        EngineGroup + Paths(root) +
        $"if [ -L \"$e\" ] || {{ [ -e \"$e\" ] && [ ! -d \"$e\" ]; }}; then echo \"{LinkPrefix}$e\"; exit 3; fi; " +
        $"if [ -L \"$f\" ] || {{ [ -e \"$f\" ] && [ ! -f \"$f\" ]; }}; then echo \"{LinkPrefix}$f\"; exit 3; fi; " +
        "chmod 1775 \"$p\" && chown 0:\"$g\" \"$p\" && chmod 1775 \"$e\" && chown 0:\"$g\" \"$e\" && " +
        "{ [ ! -f \"$f\" ] || { chown -h 0:0 \"$f\" && chmod 600 \"$f\"; }; } || echo SQLBRANCH_HARDEN=refused; " +
        "exit 0";

    /// <summary>
    /// The check, run as SQL Server's user: owner and mode of the three paths, and whether the file can be opened for
    /// appending. It writes nothing. The open runs in a subshell, because a failed redirection ends a POSIX shell.
    /// </summary>
    internal static string CheckScript(string root = ContainerLabels.PoolMountPath) =>
        EngineGroup + Paths(root) +
        "[ -f \"$f\" ] && " +
        "[ \"$(stat -c '%u:%g %a' \"$p\")\" = \"0:$g 1775\" ] && " +
        "[ \"$(stat -c '%u:%g %a' \"$e\")\" = \"0:$g 1775\" ] && " +
        "[ \"$(stat -c '%u:%g %a' \"$f\")\" = \"0:0 600\" ] && " +
        $"! (: >> \"$f\") 2>/dev/null && echo {Protected}";

    private static string Paths(string root) =>
        $"p={Quoting.Shell(root)}; e={Quoting.Shell(root + "/engine")}; f={Quoting.Shell(root + "/engine/credentials.json")}; ";

    /// <summary>What the warning says, without the <c>warning: </c> prefix that its caller or renderer adds.</summary>
    internal static string Warning(PoolLocation pool) =>
        $"SQL Server can still write to the engine password file in {pool}, so a build script could destroy it and make the pool unusable. " +
        "This usually means that the pool is a folder shared from macOS or Windows. Run only scripts you trust, or use a managed pool (poolBackend: loop-xfs).";

    /// <summary>Throws <c>operation_failed</c> when <see cref="HardenScript"/> found a link or could not run.</summary>
    internal static void RequireRepaired(ContainerResult result, PoolLocation pool)
    {
        var link = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith(LinkPrefix, StringComparison.Ordinal));
        if (link is not null)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"{link[LinkPrefix.Length..]} in {pool} is a symbolic link or not a normal file or folder, so SqlBranch will not change it. " +
                "Put the real one back, then run the command again.");
        }

        if (!result.Succeeded)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"Could not protect the engine password file in {pool} (exit code {result.ExitCode}).");
        }
    }

    /// <summary>
    /// Runs <see cref="HardenScript"/> as root in the running engine. Returns true when the storage refused a change, so
    /// the file may stay unprotected.
    /// </summary>
    internal static async Task<bool> RepairThroughEngineAsync(
        IContainerRuntime runtime, string engineName, PoolLocation pool, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecAsRootAsync(engineName, ["sh", "-c", HardenScript()], cancellationToken).ConfigureAwait(false);
        RequireRepaired(result, pool);
        return result.StdOut.Contains("SQLBRANCH_HARDEN=refused", StringComparison.Ordinal);
    }

    /// <summary>
    /// What a build does before it runs SQL from a repository or a package (design D3): repair, check, and report a
    /// warning through <paramref name="progress"/>. It fails only when the repair does.
    /// </summary>
    internal static async Task ProtectBeforeBuildSqlAsync(
        IContainerRuntime runtime, string engineName, PoolLocation pool, Action<string>? progress, CancellationToken cancellationToken)
    {
        await RepairThroughEngineAsync(runtime, engineName, pool, cancellationToken).ConfigureAwait(false);
        if (await CheckAsync(runtime, engineName, pool, cancellationToken).ConfigureAwait(false) is { } warning)
        {
            progress?.Invoke($"warning: {warning}");
        }
    }

    /// <summary>
    /// The warning to show, or null when the file is protected. Any other answer of the check, a failed one included, is a
    /// warning. It never fails the command.
    /// </summary>
    internal static async Task<string?> CheckAsync(
        IContainerRuntime runtime, string engineName, PoolLocation pool, CancellationToken cancellationToken)
    {
        try
        {
            var result = await runtime.ExecAsync(engineName, ["sh", "-c", CheckScript()], cancellationToken).ConfigureAwait(false);
            return result.Succeeded && result.StdOut.Contains(Protected, StringComparison.Ordinal) ? null : Warning(pool);
        }
        catch (SqlBranchException)
        {
            return Warning(pool);
        }
    }
}
