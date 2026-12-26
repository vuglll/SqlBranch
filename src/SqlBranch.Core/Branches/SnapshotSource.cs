using System.Globalization;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;

namespace SqlBranch.Core.Branches;

/// <summary>One file of the database, as <c>sys.master_files</c> lists it.</summary>
internal sealed record SnapshotFile(int Id, string Type, string LogicalName, string Path, long Bytes);

/// <summary>One filegroup of the database; <c>Type</c> is <c>FG</c>, <c>FD</c> (FILESTREAM), <c>FX</c> (memory-optimized) and so on.</summary>
internal sealed record SnapshotFilegroup(int Id, string Name, string Type);

/// <summary>What the checks of a snapshot read from the database (design D3).</summary>
internal sealed record SnapshotState(
    int DatabaseId, DateTime CreateDate, string State, string UserAccess, bool ReadOnly, bool Encrypted,
    IReadOnlyList<SnapshotFile> Files, IReadOnlyList<SnapshotFilegroup> Filegroups)
{
    /// <summary>True when nothing but the sizes of files differs.</summary>
    internal bool SameAs(SnapshotState other) =>
        DatabaseId == other.DatabaseId && CreateDate == other.CreateDate && State == other.State &&
        UserAccess == other.UserAccess && ReadOnly == other.ReadOnly && Encrypted == other.Encrypted &&
        Files.Select(f => f with { Bytes = 0 }).SequenceEqual(other.Files.Select(f => f with { Bytes = 0 })) &&
        Filegroups.SequenceEqual(other.Filegroups);

    /// <summary>The database can be read further: it is up, open to other sessions and writable.</summary>
    internal bool Usable => State == "ONLINE" && UserAccess == "MULTI_USER" && !ReadOnly;

    internal long TotalBytes => Files.Sum(f => f.Bytes);
}

/// <summary>
/// The checks of the branch a snapshot is made of (design D3, D4). <see cref="CheckAsync"/> runs before the pause and
/// refuses what cannot be snapshotted; <see cref="ReadAsync"/> reads the same facts again under the pause.
/// </summary>
internal static class SnapshotSource
{
    // A statement that changes the database can wait while its writes are paused, and hold a lock these reads need.
    // They fail then, and do not wait past the limit of the pause.
    private const string Bounded = "SET LOCK_TIMEOUT 5000; ";
    private const string Unbounded = " SET LOCK_TIMEOUT -1;";

    internal const string DatabaseSql = Bounded +
        "SELECT d.database_id, d.create_date, d.state_desc, d.user_access_desc, d.is_read_only, " +
        "(SELECT COUNT(*) FROM sys.dm_database_encryption_keys AS k WHERE k.database_id = d.database_id) AS encryption_keys " +
        "FROM sys.databases AS d WHERE d.name = @n;" + Unbounded;

    internal const string FilesSql = Bounded +
        "SELECT file_id, type_desc, name, physical_name, CAST(size AS bigint) * 8192 AS bytes " +
        "FROM sys.master_files WHERE database_id = DB_ID(@n) ORDER BY file_id;" + Unbounded;

    internal static string FilegroupsSql(string database) =>
        Bounded + $"SELECT data_space_id, name, type FROM {Quoting.Identifier(database)}.sys.filegroups ORDER BY data_space_id;" + Unbounded;

    /// <summary>
    /// Refuses, before any write is paused, a source that is not a branch, is broken or unusable, or holds what a
    /// snapshot cannot take. Returns what it read.
    /// </summary>
    internal static async Task<(SnapshotState State, BranchRecord Record)> CheckAsync(
        IContainerRuntime runtime, string engineName, IEngineSession session, string branch, CancellationToken cancellationToken)
    {
        var (exists, record) = await BranchEngine.ReadRecordAsync(runtime, engineName, branch, cancellationToken).ConfigureAwait(false);
        if (!exists)
        {
            throw BranchEngine.NotABranch(branch);
        }

        if (record is null)
        {
            throw Failed($"The record of branch '{branch}' ({BranchPaths.Json(branch)}) cannot be read, so the branch is broken and cannot be snapshotted.");
        }

        if (record.State == BranchRecord.BrokenState)
        {
            throw Failed($"Branch '{branch}' is broken and cannot be snapshotted. Run 'sqlbranch branch reset {branch}' first.");
        }

        var (version, _) = await EngineStarter.ReadVersionAsync(session, cancellationToken).ConfigureAwait(false);
        RequireEngineVersion(version);

        var state = await ReadAsync(session, branch, cancellationToken).ConfigureAwait(false)
            ?? throw Failed($"Branch '{branch}' is broken: the engine has no database for it, so it cannot be snapshotted.");
        Refuse(branch, state);
        await PauseTriggers.RefuseAsync(session, branch, cancellationToken).ConfigureAwait(false);
        return (state, record);
    }

    /// <summary>
    /// Reads the database of the branch; null when there is none. Files and filegroups are read only from a database
    /// that is <see cref="SnapshotState.Usable"/>.
    /// </summary>
    internal static async Task<SnapshotState?> ReadAsync(IEngineSession session, string branch, CancellationToken cancellationToken)
    {
        var name = new Dictionary<string, object?> { ["n"] = branch };
        var rows = await session.QueryRowsAsync(DatabaseSql, name, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var row = rows[0];
        var state = new SnapshotState(
            Number(row["database_id"]),
            Convert.ToDateTime(row["create_date"], CultureInfo.InvariantCulture),
            Text(row["state_desc"]),
            Text(row["user_access_desc"]),
            Convert.ToBoolean(row["is_read_only"], CultureInfo.InvariantCulture),
            Number(row["encryption_keys"]) > 0,
            [],
            []);
        if (!state.Usable)
        {
            return state;
        }

        var files = await session.QueryRowsAsync(FilesSql, name, cancellationToken).ConfigureAwait(false);
        var groups = await session.QueryRowsAsync(FilegroupsSql(branch), new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);
        return state with
        {
            Files = [.. files.Select(f => new SnapshotFile(Number(f["file_id"]), Text(f["type_desc"]), Text(f["name"]), Text(f["physical_name"]),
                Convert.ToInt64(f["bytes"], CultureInfo.InvariantCulture)))],
            Filegroups = [.. groups.Select(g => new SnapshotFilegroup(Number(g["data_space_id"]), Text(g["name"]), Text(g["type"]).Trim()))],
        };
    }

    /// <summary>The pause of a snapshot needs SQL Server 2022 (version 16) or later.</summary>
    private static void RequireEngineVersion(string version)
    {
        var major = int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        if (major >= 16)
        {
            return;
        }

        var product = major == 15 ? "SQL Server 2019" : $"SQL Server version {version}";
        throw Unsupported($"A snapshot pauses writes, which needs SQL Server 2022 or later, and the engine runs {product}. " +
            "Set engineImage to a SQL Server 2022 or later image.");
    }

    private static void Refuse(string branch, SnapshotState state)
    {
        if (state.State != "ONLINE")
        {
            throw Failed($"Branch '{branch}' is {state.State}, not ONLINE, so it cannot be snapshotted.");
        }

        if (state.UserAccess != "MULTI_USER")
        {
            throw Failed($"Branch '{branch}' is in {state.UserAccess} mode, not MULTI_USER, so it cannot be snapshotted.");
        }

        if (state.ReadOnly)
        {
            throw Failed($"Branch '{branch}' is READ_ONLY, so it cannot be snapshotted.");
        }

        if (state.Encrypted)
        {
            throw Unsupported($"Branch '{branch}' has a database encryption key (TDE), so it cannot be snapshotted. " +
                "This is so also after encryption was turned off, because the log can still hold encrypted records.");
        }

        if (state.Filegroups.Any(g => g.Type == "FD") || state.Files.Any(f => f.Type == "FILESTREAM"))
        {
            throw Unsupported($"Branch '{branch}' has a FILESTREAM filegroup, so it cannot be snapshotted.");
        }

        if (state.Filegroups.Any(g => g.Type == "FX"))
        {
            throw Unsupported($"Branch '{branch}' has a memory-optimized filegroup, so it cannot be snapshotted.");
        }

        var folder = BranchPaths.Data(branch) + "/";
        var elsewhere = state.Files.Where(f => !DirectlyIn(folder, f.Path)).Select(f => f.Path).ToList();
        if (elsewhere.Count > 0)
        {
            throw Unsupported($"Branch '{branch}' has a file outside its own data folder {BranchPaths.Data(branch)}: " +
                $"{string.Join(", ", elsewhere)}. Such a branch cannot be snapshotted.");
        }
    }

    /// <summary>True when <paramref name="path"/> names a file in <paramref name="folder"/> itself, which ends with a slash.</summary>
    internal static bool DirectlyIn(string folder, string path) =>
        path.StartsWith(folder, StringComparison.Ordinal) && path.Length > folder.Length &&
        path.IndexOf('/', folder.Length) < 0 && path[folder.Length..] is not ("." or "..");

    private static int Number(object? value) => Convert.ToInt32(value, CultureInfo.InvariantCulture);

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static SqlBranchException Failed(string message) => new(ErrorCodes.OperationFailed, message);

    private static SqlBranchException Unsupported(string message) => new(ErrorCodes.UnsupportedFeature, message);
}
