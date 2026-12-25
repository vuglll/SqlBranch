using System.Globalization;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Branches;

/// <summary>
/// What the pause of one database needs to know. <c>Database</c> is the database to pause; a branch's database has the
/// branch's name. <c>BuildId</c> names the application lock that means "still copying". <c>TotalBytes</c> is the total
/// size of the database's files. <c>Limit</c> replaces the limit of <see cref="PauseLimit"/>; only tests set it.
/// </summary>
internal sealed record PauseRequest(string Database, string BuildId, long TotalBytes, CloneMode Mode, TimeSpan? Limit = null);

/// <summary>The copy made while the writes are paused.</summary>
internal interface IPauseCopy
{
    /// <summary>Copies the files and returns the exit code of the worker.</summary>
    Task<int> RunAsync(CancellationToken cancellationToken);

    /// <summary>Stops the worker and waits for it. Called only after the pause has ended, and only when the copy is discarded.</summary>
    Task StopAsync();
}

/// <summary>
/// Pauses the writes of one database while its files are copied (design D2). The engine ends the pause, not the client:
/// one batch on a session of its own pauses the database, waits for an application lock that the main session holds, and
/// ends its session with an error of severity 20. The copy counts only when the client released the lock itself, after a
/// worker that returned 0, and the batch then answered <c>held</c>. It never sends
/// <c>SUSPEND_FOR_SNAPSHOT_BACKUP = OFF</c>, which would end the pause of any session.
/// </summary>
internal sealed class BranchPause(IEngineConnector connector, TimeProvider clock)
{
    private const string Prefix = "sqlbranch pause ";
    private const string FailedPrefix = "failed ";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>How long after the release, or after the limit, the batch may take to answer before its session is killed.</summary>
    internal static readonly TimeSpan StallGrace = TimeSpan.FromSeconds(10);

    internal const string HoldsSql =
        "SELECT COUNT(*) FROM sys.dm_server_suspend_status " +
        "WHERE db_id = DB_ID(@database) AND suspend_session_id = @session AND is_write_io_frozen = 1;";

    internal const string OwnerSql = "SELECT TOP (1) suspend_session_id FROM sys.dm_server_suspend_status WHERE db_id = DB_ID(@database);";

    internal static string Resource(string buildId) => "sqlbranch:pause:" + buildId;

    /// <summary>The batch of design D2. Every path ends in the error of severity 20, which ends the session and so the pause.</summary>
    internal static string Batch(string database, string buildId, TimeSpan limit)
    {
        var name = "[" + database.Replace("]", "]]", StringComparison.Ordinal) + "]";
        var literal = "N'" + database.Replace("'", "''", StringComparison.Ordinal) + "'";
        var resource = "N'" + Resource(buildId).Replace("'", "''", StringComparison.Ordinal) + "'";
        var milliseconds = (int)Math.Min(limit.TotalMilliseconds, int.MaxValue);
        return string.Create(CultureInfo.InvariantCulture, $"""
            SET NOCOUNT ON; SET LOCK_TIMEOUT 10000;
            DECLARE @r int, @result nvarchar(2000) = N'failed';
            BEGIN TRY
              ALTER DATABASE {name} SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY);
              EXEC @r = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Shared',
                                          @LockOwner = 'Session', @LockTimeout = {milliseconds};
              SET @result = CASE
                WHEN NOT EXISTS (SELECT 1 FROM sys.dm_server_suspend_status
                                 WHERE db_id = DB_ID({literal}) AND suspend_session_id = @@SPID AND is_write_io_frozen = 1) THEN N'lost'
                WHEN @r IN (0, 1) THEN N'held'
                WHEN @r = -1 THEN N'limit'
                ELSE CONCAT(N'failed lock ', @r) END;
            END TRY
            BEGIN CATCH
              SET @result = CONCAT(N'failed ', ERROR_NUMBER(), N' ', ERROR_MESSAGE());
            END CATCH;
            SET @result = CONCAT(N'{Prefix}', @result);
            RAISERROR(N'%s', 20, 1, @result) WITH LOG;
            """);
    }

    /// <summary>The check of session id and login time and the <c>KILL</c>, as one batch. It returns 1 when it sent the <c>KILL</c>.</summary>
    internal static string KillSql(int session) => string.Create(CultureInfo.InvariantCulture,
        $"IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE session_id = {session} AND CONVERT(varchar(27), login_time, 121) = @login) " +
        $"BEGIN KILL {session}; SELECT 1; END ELSE SELECT 0;");

    /// <summary>
    /// Pauses the database, runs <paramref name="copy"/> and ends the pause. It returns only when the copy holds one moment
    /// in time. Every other way out throws, after the pause has ended or could not be ended. <c>main</c> is the session
    /// that holds the command's locks, in <c>master</c>. <c>changedSinceFirstCheck</c> is true when the database is no
    /// longer as the checks before the pause saw it.
    /// </summary>
    internal async Task RunAsync(
        IEngineSession main, EngineEndpoint endpoint, string password, PauseRequest request, IPauseCopy copy,
        Func<CancellationToken, Task<bool>> changedSinceFirstCheck, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = request.Limit ?? PauseLimit.For(request.Mode, request.TotalBytes);
        var resource = Resource(request.BuildId);
        var pause = await connector.ConnectPauseAsync(endpoint, password, cancellationToken).ConfigureAwait(false);
        await using (pause.ConfigureAwait(false))
        {
            var identity = await pause.IdentifyAsync(cancellationToken).ConfigureAwait(false);
            if (!await EngineLocks.TryTakeAsync(main, resource, cancellationToken).ConfigureAwait(false))
            {
                throw Failed($"Could not take the lock that keeps branch {request.Database} paused, so writes were not paused. Run the command again.");
            }

            var cancelled = new TaskCompletionSource();
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            using var copyCancellation = new CancellationTokenSource();

            var attempt = new Attempt(main, identity, limit, clock);
            attempt.Batch = pause.RunToEndAsync(Batch(request.Database, request.BuildId, limit));
            Task<int>? copying = null;
            var released = false;
            var normal = false;
            try
            {
                if (await WaitForPauseAsync(attempt, request.Database, cancelled.Task, cancellationToken).ConfigureAwait(false))
                {
                    copying = CopyAsync(copy, copyCancellation.Token);
                    await attempt.WaitAsync(attempt.Remaining, copying, attempt.Batch, cancelled.Task).ConfigureAwait(false);
                    if (!copying.IsCompleted && !attempt.Batch.IsCompleted && !cancellationToken.IsCancellationRequested)
                    {
                        await attempt.KillAsync().ConfigureAwait(false);
                    }
                }

                normal = copying is { IsCompletedSuccessfully: true, Result: 0 } && !attempt.Batch.IsCompleted &&
                    !attempt.KillSent && !cancellationToken.IsCancellationRequested;
            }
            finally
            {
                // Writes resume first; only then is the copy stopped. The batch itself is never cancelled.
                released = await ReleaseAsync(main, resource).ConfigureAwait(false);
                attempt.Released();
                await attempt.EndBatchAsync().ConfigureAwait(false);
                if (copying is not null && !(normal && released))
                {
                    await StopAsync(copy, copying, copyCancellation).ConfigureAwait(false);
                }
            }

            // A cancel is final: nothing after it turns the attempt into a success.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"The snapshot was cancelled, so the copy was discarded. Writes to branch {request.Database} go on.", cancellationToken);
            }

            if (attempt.KillSent || !attempt.Batch.IsCompleted)
            {
                throw Failed(attempt.Batch.IsCompleted
                    ? $"The pause of branch {request.Database} did not end in time, so sqlbranch ended its own pausing session and discarded the copy. " +
                      $"Check that writes to {request.Database} work and run the command again."
                    : $"The pause of branch {request.Database} did not end in time, and its session {identity.SessionId} could not be ended. " +
                      "Writes may still wait. See sys.dm_server_suspend_status, then run 'sqlbranch engine stop' and 'sqlbranch engine start', " +
                      "or KILL the session after you checked that it is this one.");
            }

            var reply = attempt.Batch.IsCompletedSuccessfully ? attempt.Batch.Result : null;
            if (attempt.ConnectionFailure is not null || reply is null || !reply.StartsWith(Prefix, StringComparison.Ordinal))
            {
                throw new SqlBranchException(ErrorCodes.OperationFailed,
                    $"A connection to the engine failed while branch {request.Database} was paused, so the copy was discarded. Run the command again.",
                    attempt.ConnectionFailure ?? attempt.Batch.Exception?.InnerException);
            }

            var result = reply[Prefix.Length..];
            if (result == "limit")
            {
                throw Failed(PauseLimit.Message(request.Mode, request.TotalBytes, limit, request.Database));
            }

            if (result == "lost")
            {
                throw Failed($"The pause of branch {request.Database} was ended by another session, so the copy was discarded. " +
                    "The other session was left alone. Run the command again.");
            }

            if (result.StartsWith(FailedPrefix + "5069 ", StringComparison.Ordinal))
            {
                throw await RefusedAsync(main, request.Database, changedSinceFirstCheck).ConfigureAwait(false);
            }

            if (result != "held")
            {
                throw Failed($"SQL Server could not pause writes to branch {request.Database}: {result}");
            }

            if (copying is { IsFaulted: true } or { IsCanceled: true })
            {
                await copying.ConfigureAwait(false);
            }

            if (copying is { IsCompletedSuccessfully: true } && copying.Result != 0)
            {
                throw Failed(string.Create(CultureInfo.InvariantCulture,
                    $"Copying the files of branch {request.Database} failed with exit code {copying.Result}, so the copy was discarded. Writes go on."));
            }

            if (!(normal && released))
            {
                throw Failed($"The pause of branch {request.Database} did not end as expected, so the copy was discarded. Run the command again.");
            }
        }
    }

    private static SqlBranchException Failed(string message) => new(ErrorCodes.OperationFailed, message);

    /// <summary>
    /// Polls until the pause session holds the pause. It stops, and returns false, when the batch ends, the main session
    /// fails, a cancel comes or the batch has stalled: then the attempt is over.
    /// </summary>
    private static async Task<bool> WaitForPauseAsync(Attempt attempt, string database, Task cancelled, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, object?> { ["database"] = database, ["session"] = attempt.Identity.SessionId };
        while (!attempt.Batch.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            bool held;
            try
            {
                held = Convert.ToInt32(
                    await attempt.Main.ScalarAsync(HoldsSql, parameters, CancellationToken.None).ConfigureAwait(false),
                    CultureInfo.InvariantCulture) > 0;
            }
            catch (Exception ex)
            {
                attempt.ConnectionFailure = ex;
                return false;
            }

            if (held)
            {
                return !attempt.Batch.IsCompleted && !cancellationToken.IsCancellationRequested;
            }

            var remaining = attempt.Remaining;
            if (remaining <= TimeSpan.Zero && !attempt.Batch.IsCompleted)
            {
                await attempt.KillAsync().ConfigureAwait(false);
                return false;
            }

            await attempt.WaitAsync(remaining < PollInterval ? remaining : PollInterval, attempt.Batch, cancelled).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<int> CopyAsync(IPauseCopy copy, CancellationToken cancellationToken) =>
        await copy.RunAsync(cancellationToken).ConfigureAwait(false);

    private static async Task<bool> ReleaseAsync(IEngineSession main, string resource)
    {
        try
        {
            var result = await main.ScalarAsync(EngineLocks.ReleaseSql,
                new Dictionary<string, object?> { [EngineLocks.ResourceParameter] = resource }, CancellationToken.None).ConfigureAwait(false);
            return Convert.ToInt32(result, CultureInfo.InvariantCulture) == 0;
        }
        catch (Exception)
        {
            // A main session that failed has lost the lock anyway; the batch then ends without a normal release.
            return false;
        }
    }

    private static async Task StopAsync(IPauseCopy copy, Task<int> copying, CancellationTokenSource copyCancellation)
    {
        await copyCancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await copy.StopAsync().ConfigureAwait(false);
            await copying.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The reason the copy is discarded is reported; the copy keeps its own record of what it could not remove.
        }
    }

    /// <summary>
    /// 5069 is a general failure of <c>ALTER DATABASE</c>, so the client looks once before it words the message.
    /// </summary>
    private static async Task<SqlBranchException> RefusedAsync(
        IEngineSession main, string database, Func<CancellationToken, Task<bool>> changedSinceFirstCheck)
    {
        var owner = await main.ScalarAsync(OwnerSql, new Dictionary<string, object?> { ["database"] = database }, CancellationToken.None)
            .ConfigureAwait(false);
        if (owner is not null)
        {
            var session = Convert.ToInt32(owner, CultureInfo.InvariantCulture);
            return Failed(string.Create(CultureInfo.InvariantCulture,
                $"SQL Server refused to pause branch {database}: it is already paused by session {session} (sys.dm_server_suspend_status). Check that this is a stuck SqlBranch snapshot and not a backup before you run 'KILL {session}'."));
        }

        return Failed(await changedSinceFirstCheck(CancellationToken.None).ConfigureAwait(false)
            ? $"Branch {database} changed while the snapshot started; run it again."
            : $"SQL Server refused to pause branch {database} (error 5069). A backup or another ALTER DATABASE of it is probably running.");
    }

    /// <summary>The state of one pause: the running batch, and when it counts as stalled.</summary>
    private sealed class Attempt(IEngineSession main, PauseSessionId identity, TimeSpan limit, TimeProvider clock)
    {
        private readonly long _started = clock.GetTimestamp();
        private TimeSpan? _released;

        public IEngineSession Main { get; } = main;

        public PauseSessionId Identity { get; } = identity;

        public Task<string?> Batch { get; set; } = null!;

        public bool KillSent { get; private set; }

        public Exception? ConnectionFailure { get; set; }

        private TimeSpan Elapsed => clock.GetElapsedTime(_started);

        /// <summary>
        /// The time left until the batch has stalled: 10 s after the limit, counted from just before the batch was sent,
        /// or 10 s after the release, whichever comes first.
        /// </summary>
        public TimeSpan Remaining
        {
            get
            {
                var deadline = limit + StallGrace;
                if (_released is { } released && released + StallGrace < deadline)
                {
                    deadline = released + StallGrace;
                }

                var remaining = deadline - Elapsed;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }

        public void Released() => _released = Elapsed;

        /// <summary>Waits for one of the tasks for at most <paramref name="wait"/>.</summary>
        public async Task WaitAsync(TimeSpan wait, params Task[] tasks)
        {
            if (Array.Exists(tasks, task => task.IsCompleted))
            {
                return;
            }

            using var timer = new CancellationTokenSource();
            var delay = Task.Delay(wait, clock, timer.Token);
            await Task.WhenAny([.. tasks, delay]).ConfigureAwait(false);
            await timer.CancelAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Ends the pause session with <c>KILL</c> from the main session, when session id and login time are still its own.
        /// </summary>
        public async Task KillAsync()
        {
            try
            {
                var sent = await Main.ScalarAsync(KillSql(Identity.SessionId),
                    new Dictionary<string, object?> { ["login"] = Identity.LoginTime }, CancellationToken.None).ConfigureAwait(false);
                KillSent |= Convert.ToInt32(sent, CultureInfo.InvariantCulture) == 1;
            }
            catch (Exception ex)
            {
                // The session can end by itself just before; a main session that failed cannot end it.
                ConnectionFailure ??= ex;
            }
        }

        /// <summary>Waits for the batch to answer, and ends its session when it has stalled.</summary>
        public async Task EndBatchAsync()
        {
            await WaitAsync(Remaining, Batch).ConfigureAwait(false);
            if (!Batch.IsCompleted)
            {
                if (!KillSent)
                {
                    await KillAsync().ConfigureAwait(false);
                }

                await WaitAsync(StallGrace, Batch).ConfigureAwait(false);
            }

            // Whatever a batch that is still not answered ends with later has been reported already.
            _ = Batch.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }
}
