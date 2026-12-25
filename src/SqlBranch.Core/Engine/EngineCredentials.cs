using System.Text;
using System.Text.Json;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Engine;

/// <summary>
/// The engine's <c>sa</c> password, stored in the pool at
/// <c>/pool/engine/credentials.json</c>, owned by root with mode 600, so SQL Server cannot write it. Reads and writes
/// run as root, in a short-lived work container or by <c>docker exec</c>, and a new password reaches the writer on
/// standard input, never on a command line and never in an environment variable
/// (a container's environment is visible in <c>docker inspect</c> while it lives).
/// </summary>
public static class EngineCredentials
{
    public const string Directory = ContainerLabels.PoolMountPath + "/engine";

    public const string Path = Directory + "/credentials.json";

    private const string Prefix = "SQLBRANCH_CREDENTIALS=";

    /// <summary>The newest credentials format this release reads and writes.</summary>
    public const int NewestFormat = 2;

    /// <summary>The owner of the credentials file and of the temporary file it is written through.</summary>
    internal const string FileOwner = "0:0";

    /// <summary>The name of the temporary file a write goes through.</summary>
    public const string TemporaryName = "credentials.json.new";

    /// <summary>The temporary file's path.</summary>
    public const string TemporaryPath = Directory + "/" + TemporaryName;

    /// <summary>The stored password, or null when the pool has no credentials file.</summary>
    public static async Task<string?> ReadAsync(
        IContainerRuntime runtime,
        string image,
        PoolLocation pool,
        CancellationToken cancellationToken) =>
        (await ReadFileAsync(runtime, image, pool, cancellationToken).ConfigureAwait(false))?.Password;

    /// <summary>
    /// The whole credentials file in either format, or null when the pool has none. A format above
    /// <see cref="NewestFormat"/> is refused with <c>operation_failed</c> before anything else reads the pool.
    /// </summary>
    public static Task<CredentialsFile?> ReadFileAsync(
        IContainerRuntime runtime,
        string image,
        PoolLocation pool,
        CancellationToken cancellationToken) =>
        ReadFileCoreAsync(runtime, image, pool, execDetail: null, cancellationToken);

    internal static async Task<CredentialsFile> ReadRequiredFileAsync(
        IContainerRuntime runtime, string image, PoolLocation pool, CancellationToken cancellationToken) =>
        await ReadFileAsync(runtime, image, pool, cancellationToken).ConfigureAwait(false)
        ?? throw MissingFile(pool);

    internal static SqlBranchException MissingFile(PoolLocation pool) =>
        new(ErrorCodes.OperationFailed,
            $"The engine credentials are missing from {pool}. Run 'sqlbranch teardown --force' and 'sqlbranch init' to start again.");

    private static async Task<CredentialsFile?> ReadFileCoreAsync(
        IContainerRuntime runtime,
        string image,
        PoolLocation pool,
        string? execDetail,
        CancellationToken cancellationToken)
    {
        var result = await PoolWork.RunAsync(runtime, image, pool, ReadScript, readOnly: true, cancellationToken).ConfigureAwait(false);
        if (!TryParseReply(result, pool, out var file))
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"Could not read the engine credentials from {pool} (exit code {result.ExitCode})." +
                (execDetail is null ? string.Empty : $" The read through the engine failed too: {execDetail}"));
        }

        return file;
    }

    // The file travels as base64. The runtime masks every registered secret in what a container prints,
    // so the plain JSON would come back with the password replaced by ***.
    private static readonly string ReadScript = $"if [ -f {Path} ]; then c=$(base64 -w0 {Path}) || exit 1; echo {Prefix}$c; else echo {Prefix}none; fi";

    private const string ExecPrefix = "SQLBRANCH_POOLFORMAT=";

    /// <summary>The script of the exec re-read (design D8); it prints the file as base64 after <c>SQLBRANCH_POOLFORMAT=</c>.</summary>
    internal static readonly string RereadScript = $"if [ -f {Path} ]; then c=$(base64 -w0 {Path}) || exit 1; echo {ExecPrefix}$c; else echo {ExecPrefix}none; fi";

    private static bool TryParseReply(ContainerResult result, PoolLocation pool, out CredentialsFile? file, string prefix = Prefix)
    {
        file = null;
        var line = result.Succeeded
            ? result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))
            : null;
        if (line is null)
        {
            return false;
        }

        var encoded = line[prefix.Length..];

        // An empty payload is no answer (the reader could not read the file), never a file that is not valid.
        if (encoded.Length == 0)
        {
            return false;
        }

        if (encoded == "none")
        {
            return true;
        }

        string json;
        try
        {
            json = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed, $"The engine credentials file in {pool} is not valid.");
        }

        file = CredentialsFile.Parse(json, pool.ToString());
        return true;
    }

    /// <summary>
    /// Reads the file through the running engine, for the re-read after a command's locks (design D8) and for <c>image list</c>:
    /// <c>docker exec</c> as root, which starts no container, and a work container when the exec cannot answer.
    /// Returns null when the pool has no credentials file.
    /// </summary>
    public static async Task<CredentialsFile?> ReadThroughEngineAsync(
        IContainerRuntime runtime,
        string engineName,
        string image,
        PoolLocation pool,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var result = await runtime.ExecAsRootAsync(engineName, ["sh", "-c", RereadScript], cancellationToken).ConfigureAwait(false);
        if (TryParseReply(result, pool, out var file, ExecPrefix))
        {
            return file;
        }

        var detail = result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        var execDetail = $"exit code {result.ExitCode}{(detail is null ? string.Empty : ": " + detail)}";
        return await ReadFileCoreAsync(runtime, image, pool, execDetail, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a format-1 file through <see cref="RewriteScript"/>, readable and writable by root only.</summary>
    public static async Task WriteAsync(
        IContainerRuntime runtime,
        string image,
        PoolLocation pool,
        string password,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new { user = "sa", password });
        var result = await PoolWork.RunAsync(runtime, image, pool, RewriteScript(), readOnly: false, cancellationToken, stdin: json).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"Could not write the engine credentials into {pool} (exit code {result.ExitCode}).");
        }
    }

    /// <summary>
    /// The shell script of every write of the file: a temporary file next to the old one, owner and mode, a flush, a
    /// rename over <c>credentials.json</c> and a flush of the directory. It reads the JSON from standard input, so the
    /// password is never in an argument or the environment. An old temporary file is deleted first, and the new one is
    /// created with <c>set -C</c>, which fails when the file exists: SQL Server's user can make a file of that name, and
    /// root must not write into it. An empty input is a failure, so it never replaces the file with nothing. When a step
    /// before the rename fails it deletes the temporary file, leaves the old
    /// file as it was and exits 1. It runs as root, because the engine image's own user cannot change ownership.
    /// <paramref name="directory"/> is the pool's engine folder; tests pass a temporary one.
    /// </summary>
    internal static string RewriteScript(string directory = Directory, string owner = FileOwner)
    {
        var target = Quoting.Shell(directory + "/credentials.json");
        var temp = Quoting.Shell(directory + "/" + TemporaryName);
        return
            $"umask 077; rm -f {temp}; set -C; " +
            $"if cat > {temp} && [ -s {temp} ] && chown {owner} {temp} && chmod 600 {temp} && sync {temp} && mv -f {temp} {target}; " +
            $"then sync {Quoting.Shell(directory)} || true; else rm -f {temp}; exit 1; fi";
    }

    /// <summary>
    /// Writes a format-2 file through <see cref="RewriteScript"/>. A failure before the rename leaves the old file
    /// unchanged and no temporary file behind, and the pool stays in the format it had; a full pool is
    /// <c>pool_full</c>.
    /// </summary>
    public static async Task WriteFileAsync(
        IContainerRuntime runtime,
        string image,
        PoolLocation pool,
        CredentialsFile file,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        var result = await PoolWork.RunAsync(runtime, image, pool, RewriteScript(), readOnly: false, cancellationToken, stdin: file.ToJson()).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var full = result.StdErr.Contains("No space left", StringComparison.OrdinalIgnoreCase);
            throw new SqlBranchException(full ? ErrorCodes.PoolFull : ErrorCodes.OperationFailed,
                $"Could not write the engine credentials into {pool} (exit code {result.ExitCode}). The old credentials file is unchanged.");
        }
    }
}

/// <summary>The upgrade record of a format-2 credentials file.</summary>
/// <param name="StartedAt">When the upgrade started.</param>
/// <param name="State"><c>running</c> or <c>done</c>.</param>
public sealed record UpgradeRecord(DateTimeOffset StartedAt, string State)
{
    public const string Running = "running";

    public const string Done = "done";
}

/// <summary>
/// The engine credentials file in memory. Format 1 is <c>{"user","password"}</c>; format 2 nests the login under
/// <c>engine</c> and adds <c>upgrade</c> and <c>note</c> (design D2). A 0.2.2 reader finds no top-level password in
/// format 2 and stops, which is the fence.
/// </summary>
public sealed record CredentialsFile(int Format, string User, string Password, UpgradeRecord? Upgrade = null, string? Note = null)
{
    public const string DefaultNote =
        "Written by SqlBranch 0.3 (pool format 2). SqlBranch 0.2.x tools and SqlBranch.Testing 0.2.x cannot read this file; update both.";

    /// <summary>A format-2 file.</summary>
    public static CredentialsFile Format2(string password, UpgradeRecord? upgrade, string? note = DefaultNote) =>
        new(2, "sa", password, upgrade, note);

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (Format >= 2)
            {
                writer.WriteNumber("format", Format);
                writer.WriteStartObject("engine");
                writer.WriteString("user", User);
                writer.WriteString("password", Password);
                writer.WriteEndObject();
                if (Upgrade is { } upgrade)
                {
                    writer.WriteStartObject("upgrade");
                    writer.WriteString("startedAt", upgrade.StartedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
                    writer.WriteString("state", upgrade.State);
                    writer.WriteEndObject();
                }

                if (Note is not null)
                {
                    writer.WriteString("note", Note);
                }
            }
            else
            {
                writer.WriteString("user", User);
                writer.WriteString("password", Password);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static CredentialsFile Parse(string json, string pool)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var format = root.TryGetProperty("format", out var f) ? f.GetInt32() : 1;
            if (format > EngineCredentials.NewestFormat)
            {
                throw new SqlBranchException(ErrorCodes.OperationFailed,
                    $"The pool {pool} uses format {format.ToString(System.Globalization.CultureInfo.InvariantCulture)}, which this sqlbranch does not read. " +
                    "Update the sqlbranch tool and the SqlBranch.Testing package.") { IsUnsupportedPoolFormat = true };
            }

            if (format < 2)
            {
                return new CredentialsFile(1, root.TryGetProperty("user", out var u) ? u.GetString() ?? "sa" : "sa",
                    root.GetProperty("password").GetString() ?? throw new InvalidOperationException());
            }

            var engine = root.GetProperty("engine");
            UpgradeRecord? upgrade = null;
            if (root.TryGetProperty("upgrade", out var up) && up.ValueKind == JsonValueKind.Object)
            {
                upgrade = new UpgradeRecord(
                    DateTimeOffset.Parse(up.GetProperty("startedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal),
                    up.GetProperty("state").GetString() ?? throw new InvalidOperationException());
            }

            return new CredentialsFile(format, engine.TryGetProperty("user", out var eu) ? eu.GetString() ?? "sa" : "sa",
                engine.GetProperty("password").GetString() ?? throw new InvalidOperationException(),
                upgrade, root.TryGetProperty("note", out var n) ? n.GetString() : null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed, $"The engine credentials file in {pool} is not valid.");
        }
    }
}
