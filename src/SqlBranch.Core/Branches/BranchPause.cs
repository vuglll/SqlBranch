using System.Globalization;
using System.Runtime.ExceptionServices;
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
    private static readonly TimeSpan ConfirmLimit = TimeSpan.FromSeconds(1);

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
        var milliseconds = (int)limit.TotalMilliseconds;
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
        var cancelled = new TaskCompletionSource();
        using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        using var copyCancellation = new CancellationTokenSource();
        Attempt? attempt = null;
        Task<int>? copying = null;
        var released = false;
        var normal = false;
        var tooLate = false;
        ExceptionDispatchInfo? failure = null;

        var pause = await connector.ConnectPauseAsync(endpoint, password, cancellationToken).ConfigureAwait(false);
        try
        {
            var identity = await pause.IdentifyAsync(cancellationToken).ConfigureAwait(false);
            if (!await EngineLocks.TryTakeAsync(main, resource, cancellationToken).ConfigureAwait(false))
            {
                throw Failed($"Could not take the lock that keeps branch {request.Database} paused, so writes were not paused. Run the command again.");
            }

            attempt = new Attempt(main, identity, limit, clock, token => connector.ConnectAsync(endpoint, password, token));
            attempt.Batch = pause.RunToEndAsync(Batch(request.Database, request.BuildId, limit));
            try
            {
                if (await WaitForPauseAsync(attempt, request.Database, cancelled.Task, cancellationToken).ConfigureAwait(false))
                {
                    // A client that was stopped can see the pause in an answer that is older than the limit.
                    tooLate = attempt.LimitReached;
                    if (!tooLate)
                    {
                        copying = CopyAsync(copy, copyCancellation.Token);
                        Observe(copying);
                        await attempt.WaitAsync(attempt.Remaining, copying, attempt.Batch, cancelled.Task).ConfigureAwait(false);
                    }
                }

                if (attempt.Remaining == TimeSpan.Zero)
                {
                    await attempt.KillAsync().ConfigureAwait(false);
                }

                normal = copying is { IsCompletedSuccessfully: true, Result: 0 } && !attempt.Batch.IsCompleted &&
                    !attempt.KillAttempted && !cancellationToken.IsCancellationRequested;
            }
            finally
            {
                // Writes resume first; only then is the copy stopped. The batch itself is never cancelled.
                released = await attempt.ReleaseAsync(resource).ConfigureAwait(false);
                await attempt.EndBatchAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        // A batch can fail, or stay unanswered, with its session still open. Closing the connection ends the pause, so
        // it comes before any wait for the worker.
        try
        {
            await pause.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (attempt is null)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
            else
            {
                attempt.ConnectionFailure ??= ex;
            }
        }

        var held = normal && released && attempt!.ConnectionFailure is null && attempt.Reply == Prefix + "held" &&
            !cancellationToken.IsCancellationRequested;
        if (copying is not null && !held)
        {
            await StopAsync(copy, copying, copyCancellation).ConfigureAwait(false);
        }

        // A cancel is final: nothing after it turns the attempt into a success.
        if (cancellationToken.IsCancellationRequested)
        {
            var outcome = attempt is null ? "Writes were not paused."
                : attempt.EndConfirmed ? $"Writes to branch {request.Database} go on."
                : Recovery(attempt);
            throw new OperationCanceledException($"The snapshot was cancelled, so the copy was discarded. {outcome}", cancellationToken);
        }

        failure?.Throw();
        if (attempt!.Stalled && (attempt.KillSent || !attempt.EndConfirmed))
        {
            throw Failed(attempt.EndConfirmed
                ? $"The pause of branch {request.Database} did not end in time, so sqlbranch ended its own pausing session and discarded the copy. " +
                  $"Check that writes to {request.Database} work and run the command again."
                : $"The pause of branch {request.Database} did not end in time, so the copy was discarded. {Recovery(attempt)}");
        }

        var reply = attempt.Reply;
        if (attempt.ConnectionFailure is not null || reply is null || !reply.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"A connection to the engine failed while branch {request.Database} was paused, so the copy was discarded. " +
                (attempt.EndConfirmed ? "Run the command again." : Recovery(attempt)),
                attempt.ConnectionFailure ?? attempt.Batch.Exception?.InnerException);
        }

        var result = reply[Prefix.Length..];
        if (result == "limit" || (result == "held" && tooLate))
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
            throw await RefusedAsync(main, request.Database, changedSinceFirstCheck, cancellationToken).ConfigureAwait(false);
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

        if (!held)
        {
            throw Failed($"The pause of branch {request.Database} did not end as expected, so the copy was discarded. Run the command again.");
        }
    }

    private static SqlBranchException Failed(string message) => new(ErrorCodes.OperationFailed, message);

    private static string Recovery(Attempt attempt) =>
        (attempt.ControlUnavailable
            ? "The engine cannot be reached. If it stopped, the pause ended with it and 'sqlbranch engine start' is enough. If it still runs: "
            : string.Empty) + string.Create(CultureInfo.InvariantCulture,
            $"That its session {attempt.Identity.SessionId} ended could not be confirmed, so writes may still wait. See sys.dm_server_suspend_status, then run 'sqlbranch engine stop' and 'sqlbranch engine start', or KILL the session after you checked that it is this one.");

    /// <summary>
    /// Polls until the pause session holds the pause. It stops, and returns false, when the batch ends, the main session
    /// fails, a cancel comes or the batch has stalled: then the attempt is over.
    /// </summary>
    private static async Task<bool> WaitForPauseAsync(Attempt attempt, string database, Task cancelled, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, object?> { ["database"] = database, ["session"] = attempt.Identity.SessionId };
        while (!attempt.Batch.IsCompleted && !cancellationToken.IsCancellationRequested && attempt.Remaining > TimeSpan.Zero)
        {
            var held = await attempt.HoldsAsync(parameters).ConfigureAwait(false);
            if (held is null)
            {
                return false;
            }

            if (held.Value)
            {
                return !attempt.Batch.IsCompleted && !cancellationToken.IsCancellationRequested;
            }

            var remaining = attempt.Remaining;
            await attempt.WaitAsync(remaining < PollInterval ? remaining : PollInterval, attempt.Batch, cancelled).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<int> CopyAsync(IPauseCopy copy, CancellationToken cancellationToken) =>
        await copy.RunAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Stops the worker, and waits for it for at most <see cref="StallGrace"/>.</summary>
    private async Task StopAsync(IPauseCopy copy, Task<int> copying, CancellationTokenSource copyCancellation)
    {
        // Each part runs whatever the others do: a callback of the cancel or the stop that throws skips none of them.
        var shutdown = Task.WhenAll(copyCancellation.CancelAsync(), StopWorkerAsync(copy), copying);
        Observe(shutdown);
        try
        {
            await shutdown.WaitAsync(StallGrace, clock).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The reason the copy is discarded is reported; the copy keeps its own record of what it could not remove.
        }
    }

    private static async Task StopWorkerAsync(IPauseCopy copy) => await copy.StopAsync().ConfigureAwait(false);

    /// <summary>A task that is given up on may fail later; its failure has been reported already, or says nothing new.</summary>
    private static void Observe(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// 5069 is a general failure of <c>ALTER DATABASE</c>, so the client looks once before it words the message.
    /// </summary>
    private static async Task<SqlBranchException> RefusedAsync(
        IEngineSession main, string database, Func<CancellationToken, Task<bool>> changedSinceFirstCheck, CancellationToken cancellationToken)
    {
        try
        {
            var owner = await main.ScalarAsync(OwnerSql, new Dictionary<string, object?> { ["database"] = database }, cancellationToken)
                .ConfigureAwait(false);
            if (owner is not null)
            {
                var session = Convert.ToInt32(owner, CultureInfo.InvariantCulture);
                return Failed(string.Create(CultureInfo.InvariantCulture,
                    $"SQL Server refused to pause branch {database}: it is already paused by session {session} (sys.dm_server_suspend_status). Check that this is a stuck SqlBranch snapshot and not a backup before you run 'KILL {session}'."));
            }

            if (await changedSinceFirstCheck(cancellationToken).ConfigureAwait(false))
            {
                return Failed($"Branch {database} changed while the snapshot started; run it again.");
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // These questions only pick the message; a failure of one must not hide the refusal.
        }
        catch (Exception ex)
        {
            throw new OperationCanceledException(
                $"The snapshot was cancelled, so the copy was discarded. Writes to branch {database} go on.", ex, cancellationToken);
        }

        return Failed($"SQL Server refused to pause branch {database} (error 5069). A backup or another ALTER DATABASE of it is probably running.");
    }

    /// <summary>
    /// The state of one pause: the running batch, when it counts as stalled, and the commands that watch and end it.
    /// Every command has a time limit of its own, so none can hold the watchdog back.
    /// </summary>
    private sealed class Attempt(IEngineSession main, PauseSessionId identity, TimeSpan limit, TimeProvider clock,
        Func<CancellationToken, Task<IEngineSession>> connectControl)
    {
        private readonly long _started = clock.GetTimestamp();
        private TimeSpan? _released;

        /// <summary>A command on the main session was given up on: the session may still be running it.</summary>
        private bool _mainLost;

        /// <summary>What the <c>KILL</c> batch answered; unknown when it could not be sent or did not answer.</summary>
        private Kill _kill = Kill.Unknown;

        private enum Kill
        {
            Unknown,
            Sent,
            Gone,
        }

        public PauseSessionId Identity { get; } = identity;

        public Task<string?> Batch { get; set; } = null!;

        public string? Reply => Batch.IsCompletedSuccessfully ? Batch.Result : null;

        public bool KillAttempted { get; private set; }

        /// <summary>The batch had not answered and not failed when the <c>KILL</c> was decided on.</summary>
        public bool Stalled { get; private set; }

        public bool KillSent => _kill == Kill.Sent;

        /// <summary>
        /// Only our own answer proves the end of the pause session: the batch also completes when nothing but its
        /// connection breaks, and then the session and its pause can live on.
        /// </summary>
        private bool Answered => Reply?.StartsWith(Prefix, StringComparison.Ordinal) == true;

        /// <summary>
        /// True when the pause session is known to be gone: it answered, it was not there for the <c>KILL</c>, or a batch
        /// that was still running ended after the <c>KILL</c>.
        /// </summary>
        public bool EndConfirmed => Answered || _kill == Kill.Gone || (KillSent && Stalled && Batch.IsCompleted);

        public bool LimitReached => Elapsed >= limit;

        public Exception? ConnectionFailure { get; set; }

        public bool ControlUnavailable { get; private set; }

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

        /// <summary>Asks whether the pause session holds the pause; null when the main session did not answer.</summary>
        public async Task<bool?> HoldsAsync(IReadOnlyDictionary<string, object?> parameters)
        {
            try
            {
                var remaining = Remaining;
                var count = await OnMainAsync(token => main.ScalarAsync(HoldsSql, parameters, token),
                    remaining < StallGrace ? remaining : StallGrace).ConfigureAwait(false);
                return Convert.ToInt32(count, CultureInfo.InvariantCulture) > 0;
            }
            catch (Exception ex)
            {
                ConnectionFailure ??= ex;
                return null;
            }
        }

        /// <summary>
        /// Releases the lock the batch waits for, and returns true when the engine acknowledged it. The 10 s after the
        /// release count from before it is sent.
        /// </summary>
        public async Task<bool> ReleaseAsync(string resource)
        {
            _released = Elapsed;
            if (_mainLost)
            {
                return false;
            }

            try
            {
                var result = await OnMainAsync(token => main.ScalarAsync(EngineLocks.ReleaseSql,
                    new Dictionary<string, object?> { [EngineLocks.ResourceParameter] = resource }, token),
                    // Past the deadline the KILL has been sent already, and the release still gets its turn.
                    Remaining > TimeSpan.Zero ? Remaining : StallGrace).ConfigureAwait(false);
                return Convert.ToInt32(result, CultureInfo.InvariantCulture) == 0;
            }
            catch (Exception ex)
            {
                // A main session that failed has lost the lock anyway; the batch then ends without a normal release.
                ConnectionFailure ??= ex;
                return false;
            }
        }

        /// <summary>
        /// Ends the pause session with <c>KILL</c> when session id and login time are still its own: from the main session,
        /// or from a new connection when the main session cannot be used. Once, and not after the batch has answered.
        /// </summary>
        public async Task KillAsync()
        {
            if (KillAttempted || Answered)
            {
                return;
            }

            KillAttempted = true;
            Stalled = !Batch.IsCompleted;
            _kill = await SendKillAsync().ConfigureAwait(false);
            if (KillSent && !Stalled)
            {
                await ConfirmGoneAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The batch failed before the <c>KILL</c>, so it cannot show its effect. <c>KILL</c> is asynchronous: this asks
        /// for the same session until it is gone, for at most 1 s. A cancel does not stop it, because the outcome
        /// decides what the user is told to do.
        /// </summary>
        private async Task ConfirmGoneAsync()
        {
            var asked = clock.GetTimestamp();
            do
            {
                await Task.Delay(PollInterval, clock).ConfigureAwait(false);
                var answer = await SendKillAsync().ConfigureAwait(false);
                if (answer != Kill.Sent)
                {
                    _kill = answer == Kill.Gone ? Kill.Gone : _kill;
                    return;
                }
            }
            while (clock.GetElapsedTime(asked) < ConfirmLimit);
        }

        /// <summary>Waits for the batch to answer, and ends its session when it has stalled or failed.</summary>
        public async Task EndBatchAsync()
        {
            Observe(Batch);
            await WaitAsync(Remaining, Batch).ConfigureAwait(false);
            if (!Answered)
            {
                await KillAsync().ConfigureAwait(false);
                await WaitAsync(StallGrace, Batch).ConfigureAwait(false);
            }
        }

        private async Task<Kill> SendKillAsync()
        {
            if (!_mainLost)
            {
                try
                {
                    return Result(await OnMainAsync(token => KillOnAsync(main, token), StallGrace).ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    ConnectionFailure ??= ex;
                }
            }

            var controlOpened = false;
            try
            {
                return Result(await BoundedAsync(async token =>
                {
                    var control = await connectControl(token).ConfigureAwait(false);
                    controlOpened = true;
                    await using (control.ConfigureAwait(false))
                    {
                        return await KillOnAsync(control, token).ConfigureAwait(false);
                    }
                }, StallGrace).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                // An engine that cannot be reached cannot end the session either.
                ControlUnavailable = !controlOpened;
                ConnectionFailure ??= ex;
                return Kill.Unknown;
            }

            static Kill Result(object? answer) => Convert.ToInt32(answer, CultureInfo.InvariantCulture) == 1 ? Kill.Sent : Kill.Gone;
        }

        private Task<object?> KillOnAsync(IEngineSession session, CancellationToken token) =>
            session.ScalarAsync(KillSql(Identity.SessionId), new Dictionary<string, object?> { ["login"] = Identity.LoginTime }, token);

        private async Task<object?> OnMainAsync(Func<CancellationToken, Task<object?>> run, TimeSpan timeout)
        {
            try
            {
                return await BoundedAsync(run, timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _mainLost = true;
                throw;
            }
        }

        /// <summary>Runs a command and gives it up after <paramref name="timeout"/>, also one that ignores its token.</summary>
        private async Task<object?> BoundedAsync(Func<CancellationToken, Task<object?>> run, TimeSpan timeout)
        {
            using var cancellation = new CancellationTokenSource();
            var command = run(cancellation.Token);
            Observe(command);
            try
            {
                return await command.WaitAsync(timeout, clock).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Not awaited: cancelling a command of a dead connection can block too.
                Observe(cancellation.CancelAsync());
                throw;
            }
        }
    }
}
