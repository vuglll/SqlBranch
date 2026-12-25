using System.Globalization;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;

namespace SqlBranch.Core.Branches;

/// <summary>
/// The time one removal may take (design D3): the database and the login's sessions share it. It starts when it is first
/// asked, so a caller can make it before it knows whether anything has to be removed.
/// </summary>
internal sealed class RemovalDeadline(TimeProvider time, TimeSpan limit)
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(30);

    private long? _started;

    public TimeSpan Limit => limit;

    public TimeSpan Remaining
    {
        get
        {
            _started ??= time.GetTimestamp();
            var left = limit - time.GetElapsedTime(_started.Value);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public bool Expired => Remaining == TimeSpan.Zero;

    /// <summary>A token for one statement, so that none runs past the limit.</summary>
    public StatementLimit Token(CancellationToken cancellationToken) => new(time, Remaining, cancellationToken);

    /// <summary>The same for a statement that may not take all that is left.</summary>
    public StatementLimit Token(TimeSpan atMost, CancellationToken cancellationToken)
    {
        var remaining = Remaining;
        return new StatementLimit(time, remaining < atMost ? remaining : atMost, cancellationToken);
    }

    /// <summary>Cancels with its caller's token or when the time is up. Disposing it also stops the timer.</summary>
    internal sealed class StatementLimit : IDisposable
    {
        private readonly CancellationTokenSource _timer;
        private readonly CancellationTokenSource _linked;

        public StatementLimit(TimeProvider time, TimeSpan remaining, CancellationToken cancellationToken)
        {
            _timer = remaining == TimeSpan.Zero ? new CancellationTokenSource() : new CancellationTokenSource(remaining, time);
            if (remaining == TimeSpan.Zero)
            {
                _timer.Cancel();
            }

            _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timer.Token);
        }

        public CancellationToken Token => _linked.Token;

        public void Dispose()
        {
            _linked.Dispose();
            _timer.Dispose();
        }
    }
}

/// <summary>A database with at least one file under a branch's folder.</summary>
/// <param name="Id">The database ID.</param>
/// <param name="Name">The database's name.</param>
/// <param name="State">Its <c>state_desc</c>.</param>
/// <param name="IsBranchs">It has the branch's name, or its primary file is the branch's own primary file.</param>
/// <param name="PrimaryFile">The catalog path of file 1, if present.</param>
/// <param name="FolderFile">A catalog path that places the database in the branch folder.</param>
internal sealed record FolderDatabase(int Id, string Name, string State, bool IsBranchs, string? PrimaryFile, string FolderFile);

/// <summary>The databases that hold files of a branch, and which of them are the branch's (design D4).</summary>
internal static class BranchDatabases
{
    public const string FilesSql =
        "SELECT d.database_id AS id, d.name AS name, d.state_desc AS state, f.file_id AS file_id, f.physical_name AS path " +
        "FROM sys.databases AS d JOIN sys.master_files AS f ON f.database_id = d.database_id;";

    /// <summary>
    /// The databases with a file under the folder of <paramref name="branch"/>. Paths are compared byte for byte, never by the
    /// server's collation. <paramref name="primaryPath"/> is null when it cannot be known.
    /// </summary>
    public static async Task<IReadOnlyList<FolderDatabase>> FindAsync(
        IEngineSession session, string branch, string? primaryPath, CancellationToken cancellationToken)
    {
        var rows = await session.QueryRowsAsync(FilesSql, new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);
        var folder = BranchPaths.Branch(branch) + "/";
        var found = new List<FolderDatabase>();
        foreach (var database in rows.GroupBy(r => Convert.ToInt32(r["id"], CultureInfo.InvariantCulture)))
        {
            var files = database.Select(r => (Id: Convert.ToInt32(r["file_id"], CultureInfo.InvariantCulture), Path: (string)r["path"]!)).ToArray();
            var folderFile = files.FirstOrDefault(f => f.Path.StartsWith(folder, StringComparison.Ordinal)).Path;
            if (folderFile is null)
            {
                continue;
            }

            var name = (string)database.First()["name"]!;
            var primaryFile = files.FirstOrDefault(f => f.Id == 1).Path;
            var ours = string.Equals(name, branch, StringComparison.Ordinal) ||
                (primaryPath is not null && string.Equals(primaryFile, primaryPath, StringComparison.Ordinal));
            found.Add(new FolderDatabase(database.Key, name, (string)database.First()["state"]!, ours, primaryFile, folderFile));
        }

        return found;
    }

    /// <summary>The path a branch's clone gives the primary file of <paramref name="manifest"/>: the first data file is file 1.</summary>
    public static string? PrimaryPath(string branch, ImageManifest manifest) =>
        manifest.Files.FirstOrDefault(f => string.Equals(f.Type, "data", StringComparison.Ordinal)) is { } primary
            ? $"{BranchPaths.Data(branch)}/{primary.FileName}"
            : null;
}

/// <summary>
/// Removes the database of a branch that someone may hold (design D3). Each round finds the database by its files, evicts
/// what uses it with <c>SINGLE_USER WITH ROLLBACK IMMEDIATE</c> and drops it. Only a session that still holds a single-user
/// database after that is ended with <c>KILL</c>.
/// </summary>
internal sealed class AgentDatabaseRemover(IEngineConnector connector, EngineEndpoint endpoint, string password, TimeProvider? time = null)
{
    private const int DatabaseChanged = 51000;

    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long one eviction or drop may take. Against a database that another session holds in single-user mode,
    /// SQL Server does not fail these statements: it waits, and reports error 5064 only when the wait is cancelled.
    /// </summary>
    public static readonly TimeSpan StatementWait = TimeSpan.FromSeconds(3);

    /// <summary>The user sessions, other than the asking one, that hold the database.</summary>
    public static string HoldersStatement(int databaseId) =>
        "SELECT DISTINCT l.request_session_id FROM sys.dm_tran_locks AS l JOIN sys.dm_exec_sessions AS s ON s.session_id = l.request_session_id " +
        $"WHERE l.resource_type = N'DATABASE' AND l.resource_database_id = {databaseId.ToString(CultureInfo.InvariantCulture)} " +
        "AND l.request_status = N'GRANT' AND s.is_user_process = 1 AND l.request_session_id <> @@SPID;";

    /// <summary>The logins of the user sessions, other than the asking one, that are in the database or hold a lock on it.</summary>
    public static string LoginsStatement(int databaseId)
    {
        var id = databaseId.ToString(CultureInfo.InvariantCulture);
        return "SELECT DISTINCT s.original_login_name FROM sys.dm_exec_sessions AS s WHERE s.is_user_process = 1 AND s.session_id <> @@SPID " +
            $"AND (s.database_id = {id} OR EXISTS (SELECT 1 FROM sys.dm_tran_locks AS l WHERE l.request_session_id = s.session_id " +
            $"AND l.resource_type = N'DATABASE' AND l.resource_database_id = {id}));";
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>One batch: the check that the session still holds the single-user database, and the <c>KILL</c>.</summary>
    private static string KillStatement(FolderDatabase database, int sessionId)
    {
        var session = sessionId.ToString(CultureInfo.InvariantCulture);
        return CheckDatabase(database) +
            "BEGIN TRY IF EXISTS (SELECT 1 FROM sys.databases AS d JOIN sys.dm_tran_locks AS l ON l.resource_database_id = d.database_id " +
            "JOIN sys.dm_exec_sessions AS s ON s.session_id = l.request_session_id " +
            $"WHERE {DatabaseIdentity(database)} AND d.user_access = 1 " +
            $"AND l.resource_type = N'DATABASE' AND l.request_status = N'GRANT' AND l.request_session_id = {session} AND s.is_user_process = 1) " +
            $"KILL {session}; END TRY BEGIN CATCH IF ERROR_NUMBER() <> 6106 THROW; END CATCH;";
    }

    private static string CheckDatabase(FolderDatabase database) =>
        $"IF NOT EXISTS (SELECT 1 FROM sys.databases AS d WHERE {DatabaseIdentity(database)}) " +
        $"THROW {DatabaseChanged.ToString(CultureInfo.InvariantCulture)}, 'The database changed during removal.', 1; ";

    /// <summary>
    /// The eviction's check: the name still belongs to the database that was found. It reads no catalog view on purpose. A batch
    /// with <c>ALTER DATABASE</c> is compiled each time, and with the full check in it that took long enough for an ended holder
    /// to reconnect and take the single-user database back, every time.
    /// </summary>
    private static string CheckName(FolderDatabase database) =>
        $"IF ISNULL(DB_ID({Quoting.Literal(database.Name)}), 0) <> {database.Id.ToString(CultureInfo.InvariantCulture)} " +
        $"THROW {DatabaseChanged.ToString(CultureInfo.InvariantCulture)}, 'The database changed during removal.', 1; ";

    private static string DatabaseIdentity(FolderDatabase database)
    {
        // Compare catalog names and paths exactly, independent of the server collation.
        var primary = database.PrimaryFile is { } path ? $"= CONVERT(varbinary(max), {Quoting.Literal(path)})" : "IS NULL";
        return $"d.database_id = {database.Id.ToString(CultureInfo.InvariantCulture)} " +
            $"AND CONVERT(varbinary(max), d.name) = CONVERT(varbinary(max), {Quoting.Literal(database.Name)}) " +
            "AND (SELECT CONVERT(varbinary(max), f.physical_name) FROM sys.master_files AS f " +
            $"WHERE f.database_id = d.database_id AND f.file_id = 1) {primary} " +
            "AND EXISTS (SELECT 1 FROM sys.master_files AS f WHERE f.database_id = d.database_id " +
            $"AND CONVERT(varbinary(max), f.physical_name) = CONVERT(varbinary(max), {Quoting.Literal(database.FolderFile)}))";
    }

    /// <summary>
    /// Drops the branch's database, however it is named. Throws, having dropped nothing, when a database that is not provably
    /// the branch's has a file in its folder; and when the database is not gone before <paramref name="deadline"/>.
    /// </summary>
    public async Task RemoveAsync(string branch, string? primaryPath, RemovalDeadline deadline, CancellationToken cancellationToken)
    {
        IEngineSession? session = null;
        var left = $"the database of the branch '{branch}'";
        Exception? last = null;
        var immediately = false;
        var seen = new Seen();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline.Expired)
                {
                    throw new SqlBranchException(ErrorCodes.OperationFailed,
                        $"{left} could not be removed within {deadline.Limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds and is left. " +
                        $"{seen.Hint()}{(last is null ? string.Empty : " Last error: " + last.Message)}", last);
                }

                var afterKill = immediately;
                immediately = false;
                try
                {
                    session ??= await RunAsync(deadline, t => connector.ConnectKeptAsync(endpoint, password, t), cancellationToken).ConfigureAwait(false);
                    var open = session;
                    var found = await RunAsync(deadline, t => BranchDatabases.FindAsync(open, branch, primaryPath, t), cancellationToken).ConfigureAwait(false);
                    var others = found.Where(d => !d.IsBranchs).ToArray();
                    if (others.Length > 0)
                    {
                        throw new NotTheBranchsException(
                            $"The database {string.Join(", ", others.Select(d => $"'{d.Name}'"))} has a file in {BranchPaths.Branch(branch)} and is not " +
                            $"provably the database of the branch '{branch}', so nothing was dropped or deleted. Move its file elsewhere, then run the command again.");
                    }

                    if (found.Count == 0)
                    {
                        return;
                    }

                    left = "The database " + string.Join(", ", found.Select(d => $"'{d.Name}'"));
                    foreach (var database in found)
                    {
                        await DropAsync(open, database, deadline, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (EngineSqlException ex) when (ex.Has(DatabaseChanged) && !ex.OutcomeUnknown)
                {
                    // The catalog changed between discovery and the statement. Start discovery again.
                }
                catch (NotTheBranchsException ex)
                {
                    throw new SqlBranchException(ErrorCodes.OperationFailed, ex.Message);
                }
#pragma warning disable CA1031 // Any failure of a round is tried again, on a new session, until the deadline.
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    last = ex;
                    if (session is not null)
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        session = null;
                    }

                    // A holder takes the single-user database again within milliseconds, so the eviction is tried again right
                    // after its session was ended. Only once, so that a round that ends one without success still pauses.
                    (session, var ended, var holderFailure) = await EndHoldersAsync(branch, primaryPath, seen, deadline, cancellationToken).ConfigureAwait(false);
                    last = holderFailure ?? last;
                    immediately = ended && !afterKill;
                }

                if (!immediately && !deadline.Expired)
                {
                    await Task.Delay(Pause, _time, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task DropAsync(IEngineSession session, FolderDatabase database, RemovalDeadline deadline, CancellationToken cancellationToken)
    {
        var name = Quoting.Identifier(database.Name);

        // An offline or unrecovered database cannot be altered, and nobody can use it.
        if (database.State is "ONLINE" or "EMERGENCY")
        {
            await ExecuteAsync(session, $"{CheckName(database)}ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;", deadline, cancellationToken).ConfigureAwait(false);
        }

        await ExecuteAsync(session, $"{CheckDatabase(database)}DROP DATABASE {name};", deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// After an eviction or a drop that failed: looks the database up again, on a new session, and ends each session that
    /// still holds it while it is <c>SINGLE_USER</c>. Notes the logins that are in it. Returns that session for the next try, and whether there was a holder.
    /// </summary>
    private async Task<(IEngineSession? Session, bool Ended, Exception? Failure)> EndHoldersAsync(
        string branch, string? primaryPath, Seen seen, RemovalDeadline deadline, CancellationToken cancellationToken)
    {
        IEngineSession? session = null;
        var ended = false;
        var returned = false;
        try
        {
            if (deadline.Expired)
            {
                return (null, false, null);
            }

            session = await RunAsync(deadline, t => connector.ConnectKeptAsync(endpoint, password, t), cancellationToken).ConfigureAwait(false);
            var open = session;
            var found = await RunAsync(deadline, t => BranchDatabases.FindAsync(open, branch, primaryPath, t), cancellationToken).ConfigureAwait(false);
            if (found.Any(d => !d.IsBranchs))
            {
                // The next round says which, and drops nothing.
                returned = true;
                return (session, false, null);
            }

            foreach (var database in found)
            {
                await NoteLoginsAsync(open, database.Id, seen, deadline, cancellationToken).ConfigureAwait(false);
                var holders = await RunAsync(deadline, t => open.QueryAsync(HoldersStatement(database.Id), t), cancellationToken).ConfigureAwait(false);
                foreach (var holder in holders)
                {
                    await ExecuteAsync(open, KillStatement(database, Convert.ToInt32(holder[0], CultureInfo.InvariantCulture)), deadline, cancellationToken)
                        .ConfigureAwait(false);
                    ended = true;
                }
            }

            returned = true;
            return (session, ended, null);
        }
        catch (EngineSqlException ex) when (ex.Has(DatabaseChanged) && !ex.OutcomeUnknown)
        {
            returned = true;
            return (session, false, null);
        }
#pragma warning disable CA1031 // The next round starts over, until the deadline.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return (null, false, ex);
        }
        finally
        {
            if (!returned && session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task NoteLoginsAsync(
        IEngineSession session, int databaseId, Seen seen, RemovalDeadline deadline, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await RunAsync(deadline, t => session.QueryAsync(LoginsStatement(databaseId), t), cancellationToken).ConfigureAwait(false);
            seen.Read = true;
            seen.Logins.UnionWith(rows.Select(r => r[0]).OfType<string>());
        }
#pragma warning disable CA1031 // The names only help the message; the holders are ended with or without them.
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
        }
    }

    private static async Task ExecuteAsync(IEngineSession session, string sql, RemovalDeadline deadline, CancellationToken cancellationToken)
    {
        using var source = deadline.Token(StatementWait, cancellationToken);
        source.Token.ThrowIfCancellationRequested();
        await session.ExecuteAsync(sql, source.Token).ConfigureAwait(false);
    }

    private static async Task<T> RunAsync<T>(RemovalDeadline deadline, Func<CancellationToken, Task<T>> run, CancellationToken cancellationToken)
    {
        using var source = deadline.Token(cancellationToken);
        source.Token.ThrowIfCancellationRequested();
        return await run(source.Token).ConfigureAwait(false);
    }

    /// <summary>What one removal saw in the database, for the message when it gives up.</summary>
    private sealed class Seen
    {
        public bool Read { get; set; }

        public SortedSet<string> Logins { get; } = new(StringComparer.Ordinal);

        public string Hint()
        {
            if (Logins.Count > 0)
            {
                return $"Sessions of these logins were in it: {string.Join(", ", Logins.Select(l => $"'{l}'"))}. " +
                    "Stop the program that connects with such a login, then run the command again.";
            }

            return (Read ? "No session of a login was seen in it. " : "SqlBranch could not read which login is in it. ") +
                "Stop any program that connects to this branch, then run the command again.";
        }
    }

    private sealed class NotTheBranchsException(string message) : Exception(message);
}
