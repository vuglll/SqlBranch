using System.Globalization;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Branches;

/// <summary>
/// The copy of a branch's files into the build folder while its writes are paused (design D4). One <c>cp</c> runs in the
/// engine container under <c>timeout</c> with the limit of the pause, and records its process id in the build folder.
/// Killing the <c>docker exec</c> client does not stop it, so <see cref="StopAsync"/> does, from that file.
/// <paramref name="files"/> reads the files to copy, under the pause.
/// </summary>
internal sealed class SnapshotCopy(
    IContainerRuntime runtime, string engineName, string buildDirectory, string branch, CloneMode mode, long totalBytes, TimeSpan limit,
    Func<CancellationToken, Task<IReadOnlyList<SnapshotFile>>> files) : IPauseCopy
{
    /// <summary>Free space every snapshot needs: the build's reserve, and room to recover the copy and write its new log.</summary>
    internal const long BaseSpace = 128L << 20;

    private const string StateTag = "SQLBRANCH_COPY=";

    /// <summary>The exit code of <c>timeout</c> for a command that ran out of time.</summary>
    private const int TimedOut = 124;

    internal static string PidFile(string buildDirectory) => buildDirectory + "/.copy.pid";

    /// <summary>Refuses, before a file is made, a pool without room for the snapshot.</summary>
    internal static Task RequireSpaceAsync(IContainerRuntime runtime, string engineName, CloneMode mode, long totalBytes, string branch, CancellationToken cancellationToken) =>
        PoolFreeSpace.RequireAsync(runtime, engineName, BaseSpace + (mode == CloneMode.Copy ? totalBytes : 0),
            $"a snapshot of branch '{branch}'", cancellationToken);

    /// <summary>The <c>cp</c> was started, so cleanup must see that it is gone before it removes the build folder.</summary>
    internal bool Started { get; private set; }

    /// <summary>The files that were copied, as read under the pause.</summary>
    internal IReadOnlyList<SnapshotFile> Copied { get; private set; } = [];

    internal static string[] Command(string buildDirectory, CloneMode mode, TimeSpan limit, IReadOnlyList<SnapshotFile> files) =>
    [
        "sh", "-c", "echo $$ > \"$1\" && [ ! -e \"$1.stop\" ] && shift && exec timeout -k 5 \"$@\"", "sh", PidFile(buildDirectory),
        ((long)limit.TotalSeconds).ToString(CultureInfo.InvariantCulture), "cp",
        .. mode == CloneMode.Thin ? new[] { "--reflink=always" } : [],
        "--", .. files.Select(f => f.Path), buildDirectory + "/",
    ];

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var copied = await files(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Started = true;
        var result = await runtime.ExecAsync(engineName, Command(buildDirectory, mode, limit, copied), cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == TimedOut)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed, PauseLimit.Message(mode, totalBytes, limit, branch));
        }

        if (!result.Succeeded)
        {
            var line = result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            var full = result.StdErr.Contains("No space left", StringComparison.OrdinalIgnoreCase);
            throw new SqlBranchException(full ? ErrorCodes.PoolFull : ErrorCodes.OperationFailed, string.Create(CultureInfo.InvariantCulture,
                $"Copying the files of branch {branch} failed with exit code {result.ExitCode}{(line is null ? string.Empty : ": " + line)}. The copy was discarded and writes go on."));
        }

        Copied = copied;
        return result.ExitCode;
    }

    /// <summary>Stops the copy and waits for it. A failure is not reported here: cleanup checks again.</summary>
    public async Task StopAsync() => _ = await EnsureGoneAsync().ConfigureAwait(false);

    /// <summary>
    /// Stops the copy that the process id file names and returns true when no process copies into the build folder any
    /// more. A process copies into it when the folder, with its slash, is one of its arguments.
    /// </summary>
    internal async Task<bool> EnsureGoneAsync()
    {
        try
        {
            var result = await runtime.ExecAsync(engineName,
                ["sh", "-c", StopScript, "sh", PidFile(buildDirectory), buildDirectory], CancellationToken.None).ConfigureAwait(false);
            return result.Succeeded && result.StdOut.Contains(StateTag + "gone", StringComparison.Ordinal);
        }
#pragma warning disable CA1031 // Unknown is not gone; the caller keeps the folder and names it.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    // Mark the folder first so a late exec cannot start a copy after the process scan.
    // Without the mark, as on a full pool, a running copy is still stopped, but it is not reported as gone.
    // TERM goes to 'timeout', which passes it on to 'cp'. After 5 s whatever still copies is killed.
    internal const string StopScript =
        "f=\"$1\"; d=\"$2\"; marked=1; if [ -d \"$d\" ]; then true 2>/dev/null > \"$f.stop\" || marked=0; fi; " +
        "is_copy() { tr '\\0' '\\n' 2>/dev/null < \"$1/cmdline\" | { while IFS= read -r a; do [ \"$a\" = \"$d/\" ] && exit 0; done; exit 1; }; }; " +
        "copies() { for p in /proc/[0-9]*; do is_copy \"$p\" && echo \"${p#/proc/}\"; done; }; " +
        "pid=$(cat \"$f\" 2>/dev/null); case \"$pid\" in ''|*[!0-9]*) ;; *) is_copy \"/proc/$pid\" && kill -TERM \"$pid\" 2>/dev/null;; esac; " +
        "i=0; while found=$(copies); [ -n \"$found\" ]; do " +
        "[ \"$i\" -ge 50 ] && kill -KILL $found 2>/dev/null; " +
        "[ \"$i\" -ge 80 ] && { echo SQLBRANCH_COPY=running; exit 1; }; sleep 0.1; i=$((i+1)); done; " +
        "[ \"$marked\" = 1 ] || { echo SQLBRANCH_COPY=unmarked; exit 1; }; rm -f \"$f\"; echo SQLBRANCH_COPY=gone";
}
