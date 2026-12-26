using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Branches;

public class BranchPauseTests
{
    private const string Held = "sqlbranch pause held";

    /// <summary>What the engine answers for a pause that exists already or a running backup, as measured: 3081 is hidden.</summary>
    private const string Refused = "sqlbranch pause failed 5069 ALTER DATABASE statement failed.";

    private const string BackupMessage =
        "SQL Server refused to pause branch dev1 (error 5069). A backup or another ALTER DATABASE of it is probably running.";

    [Fact]
    public async Task A_copy_under_the_pause_runs_in_order_and_succeeds()
    {
        var world = new PauseWorld();

        await world.RunAsync();

        Assert.Equal(["take", "batch", "poll", "copy", "release"], world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task The_batch_pauses_one_database_and_every_path_ends_the_session()
    {
        var world = new PauseWorld();

        await world.RunAsync();

        var batch = world.Batch;
        Assert.Contains("ALTER DATABASE [dev1] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY);", batch, StringComparison.Ordinal);
        Assert.Contains("@Resource = N'sqlbranch:pause:7f3a', @LockMode = 'Shared'", batch, StringComparison.Ordinal);
        Assert.Contains("WHEN @r IN (0, 1) THEN N'held'", batch, StringComparison.Ordinal);
        Assert.Contains("WHEN @r = -1 THEN N'limit'", batch, StringComparison.Ordinal);
        Assert.Contains("RAISERROR(N'%s', 20, 1, @result) WITH LOG;", batch, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CloneMode.Thin, 500L << 30, 30_000)]
    [InlineData(CloneMode.Copy, 100L << 20, 60_000)]
    [InlineData(CloneMode.Copy, 10L << 30, 1_024_000)]
    public async Task The_batch_carries_the_limit(CloneMode mode, long bytes, int milliseconds)
    {
        var world = new PauseWorld { Request = new PauseRequest("dev1", "7f3a", bytes, mode) };

        await world.RunAsync();

        Assert.Contains($"@LockTimeout = {milliseconds};", world.Batch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_sessions_work_in_master()
    {
        var world = new PauseWorld();

        await world.RunAsync();

        Assert.All(world.Engine.Statements.Where(s => s.Contains("applock", StringComparison.Ordinal) && s != world.Batch),
            s => Assert.StartsWith("USE master;", s, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_release_before_the_pause_session_asks_for_the_lock_is_held()
    {
        // The batch asks only after the client released: the engine then grants the lock at once (@r = 0) and says held.
        var world = new PauseWorld();
        world.OnRelease = () => world.Answer(Held);

        await world.RunAsync();

        Assert.Equal(["take", "batch", "poll", "copy", "release"], world.Events);
        world.AssertNothingLeft();
    }

    [Theory]
    [InlineData("sqlbranch pause limit", "took longer than the copy limit of 30 s")]
    [InlineData("sqlbranch pause lost", "was ended by another session")]
    [InlineData("sqlbranch pause failed 50000 100% bad %s %d here", "could not pause writes to branch dev1: failed 50000 100% bad %s %d here")]
    [InlineData("sqlbranch pause failed lock -2", "failed lock -2")]
    [InlineData(null, "A connection to the engine failed")]
    public async Task Any_other_answer_discards_the_copy(string? answer, string message)
    {
        var world = new PauseWorld();
        world.OnRelease = () => world.Answer(answer);

        var error = await world.FailsAsync();

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_batch_that_fails_without_ending_the_session_discards_the_copy()
    {
        var world = new PauseWorld();
        world.OnRelease = () => world.Reply.SetException(new EngineSqlException("refused", [102], 15));

        var error = await world.FailsAsync();

        Assert.Contains("A connection to the engine failed", error.Message, StringComparison.Ordinal);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_batch_that_ends_while_the_files_are_copied_stops_the_copy()
    {
        var world = new PauseWorld();
        world.Copy.OnRun = () =>
        {
            world.Holds = false;
            world.Answer("sqlbranch pause limit");
            return world.Copy.UntilStopped();
        };

        var error = await world.FailsAsync();

        Assert.Contains("copy limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(["take", "batch", "poll", "copy", "release", "stop"], world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_failed_copy_ends_the_pause_and_then_stops_the_worker()
    {
        var world = new PauseWorld();
        world.Copy.OnRun = () => Task.FromResult(1);

        var error = await world.FailsAsync();

        Assert.Contains("failed with exit code 1", error.Message, StringComparison.Ordinal);
        Assert.Equal(["take", "batch", "poll", "copy", "release", "stop"], world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_copy_that_throws_is_reported_as_itself()
    {
        var world = new PauseWorld();
        world.Copy.OnRun = () => throw new SqlBranchException(ErrorCodes.PoolFull, "No room.");

        var error = await world.FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task Without_the_lock_nothing_is_paused()
    {
        var world = new PauseWorld();
        world.Engine.HeldLocks.Add("sqlbranch:pause:7f3a");

        var error = await world.FailsAsync();

        Assert.Contains("writes were not paused", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("batch", world.Events);
        Assert.Equal(world.Engine.PauseSessionsOpened, world.Engine.PauseSessionsDisposed);
    }

    [Fact]
    public async Task A_release_that_is_not_acknowledged_discards_the_copy()
    {
        var world = new PauseWorld();
        world.Engine.ReleaseResult = -999;

        var error = await world.FailsAsync();

        Assert.Contains("did not end as expected", error.Message, StringComparison.Ordinal);
        Assert.Contains("stop", world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_paused_branch_is_named_with_its_session_and_the_client_does_not_wait()
    {
        var world = new PauseWorld { Holds = false, Owner = 61 };
        world.OnBatch = () => world.Answer(Refused);

        var error = await world.FailsAsync();

        Assert.Contains("already paused by session 61", error.Message, StringComparison.Ordinal);
        Assert.Contains("not a backup before you run 'KILL 61'", error.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, world.Clock.Elapsed);
        Assert.DoesNotContain("copy", world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_refusal_of_a_changed_branch_says_that_it_changed()
    {
        var world = new PauseWorld { Holds = false, Changed = true };
        world.OnBatch = () => world.Answer(Refused);

        var error = await world.FailsAsync();

        Assert.Equal("Branch dev1 changed while the snapshot started; run it again.", error.Message);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_refusal_without_a_pause_or_a_change_names_a_backup()
    {
        var world = new PauseWorld { Holds = false };
        world.OnBatch = () => world.Answer(Refused);

        var error = await world.FailsAsync();

        Assert.Equal(BackupMessage, error.Message);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_client_that_goes_on_after_the_limit_copies_nothing()
    {
        var world = new PauseWorld { Holds = false };
        world.OnBatch = () =>
        {
            world.Clock.Advance(TimeSpan.FromMinutes(5));
            world.Answer("sqlbranch pause limit");
        };

        var error = await world.FailsAsync();

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Contains("copy limit", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("copy", world.Events);
        Assert.Empty(world.Kills);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_main_session_that_fails_ends_the_attempt()
    {
        var world = new PauseWorld { PollFailure = new InvalidOperationException("The connection was lost.") };

        var error = await world.FailsAsync();

        Assert.Contains("A connection to the engine failed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("copy", world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_cancel_while_polling_releases_the_lock_and_copies_nothing()
    {
        var world = new PauseWorld { Holds = false };
        world.OnPoll = world.Cancellation.Cancel;

        await Assert.ThrowsAsync<OperationCanceledException>(world.RunAsync);

        Assert.DoesNotContain("copy", world.Events);
        Assert.Equal("release", world.Events[^1]);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_cancel_between_two_files_is_final_and_the_pause_ends_before_the_copy_is_stopped()
    {
        var world = new PauseWorld();
        world.Copy.OnRun = () =>
        {
            world.Events.Add("file 1");
            world.Cancellation.Cancel();
            world.Events.Add("file 2");
            return Task.FromResult(0);
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(world.RunAsync);

        Assert.Contains("cancelled", error.Message, StringComparison.Ordinal);
        Assert.Equal(["take", "batch", "poll", "copy", "file 1", "file 2", "release", "stop"], world.Events);
        Assert.True(world.Reply.Task.IsCompletedSuccessfully, "The batch is waited for, never cancelled.");
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_batch_that_does_not_answer_after_the_release_is_killed_10_s_later()
    {
        var world = new PauseWorld { OnRelease = null, KillSends = true };

        var error = await world.FailsAsync();

        Assert.Equal(TimeSpan.FromSeconds(10), world.Clock.Elapsed);
        Assert.Equal(["2026-12-25 10:00:00.000"], world.Kills);
        Assert.Contains("did not end in time", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("trigger", error.Message, StringComparison.OrdinalIgnoreCase);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_pause_that_never_begins_is_killed_10_s_after_the_limit()
    {
        var world = new PauseWorld { Holds = false, OnRelease = null, KillSends = true };

        var error = await world.FailsAsync();

        Assert.Equal(TimeSpan.FromSeconds(40), world.Clock.Elapsed);
        Assert.Single(world.Kills);
        Assert.Contains("did not end in time", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("copy", world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_copy_that_is_still_running_10_s_after_the_limit_is_killed_and_stopped()
    {
        var world = new PauseWorld { OnRelease = null, KillSends = true };
        world.Copy.OnRun = world.Copy.UntilStopped;

        var error = await world.FailsAsync();

        // Taken at the KILL: the wait for the worker afterwards moves the fake clock, or does not, as its threads run.
        Assert.Equal([TimeSpan.FromSeconds(40)], world.KilledAt);
        Assert.Contains("did not end in time", error.Message, StringComparison.Ordinal);
        Assert.Equal(["take", "batch", "poll", "copy", "kill", "release", "stop"], world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_session_id_used_again_is_not_ended()
    {
        // The KILL batch finds another login time under the id, so it sends nothing and returns 0.
        var world = new PauseWorld { OnRelease = null, KillSends = false };

        var error = await world.FailsAsync();

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        // Nothing had that id and login time any more, so our session is gone and there is nothing to recover from.
        Assert.Contains("Run the command again.", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sqlbranch engine stop", error.Message, StringComparison.Ordinal);
        Assert.Single(world.Kills);
        world.AssertNothingLeft();
    }

    /// <summary>A test that waits for a statement that never answers fails instead of hanging.</summary>
    private static Task WithinAsync(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_poll_that_does_not_answer_is_given_up_and_the_kill_uses_a_new_connection()
    {
        var world = new PauseWorld { OnRelease = null, KillSends = true };
        world.Engine.Stall = sql => sql == BranchPause.HoldsSql ? new TaskCompletionSource<object?>().Task : null;

        var run = world.RunAsync();
        await Assert.ThrowsAsync<SqlBranchException>(() => WithinAsync(run));

        Assert.Single(world.Kills);
        Assert.Equal(2, world.Engine.SessionsOpened);
        Assert.True(world.Clock.Elapsed <= TimeSpan.FromSeconds(40), $"{world.Clock.Elapsed}");
        Assert.DoesNotContain("release", world.Events);
        Assert.Equal(1, world.Engine.PauseSessionsDisposed);
    }

    [Fact]
    public async Task A_release_that_does_not_answer_is_killed_10_s_after_it_was_sent()
    {
        var world = new PauseWorld { OnRelease = null, KillSends = true };
        world.Engine.Stall = sql => sql == EngineLocks.ReleaseSql ? new TaskCompletionSource<object?>().Task : null;

        var run = world.RunAsync();
        var error = await Assert.ThrowsAsync<SqlBranchException>(() => WithinAsync(run));

        Assert.Equal(TimeSpan.FromSeconds(10), world.Clock.Elapsed);
        Assert.Single(world.Kills);
        Assert.Equal(2, world.Engine.SessionsOpened);
        Assert.Contains("ended its own pausing session", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_main_session_that_died_leaves_the_kill_to_a_new_connection()
    {
        var world = new PauseWorld { OnRelease = null, KillSends = true, PollFailure = new InvalidOperationException("The connection was lost.") };
        world.DeadMain = true;

        var error = await world.FailsAsync();

        Assert.Contains("ended its own pausing session", error.Message, StringComparison.Ordinal);
        Assert.Single(world.Kills);
        Assert.Equal(2, world.Engine.SessionsOpened);
    }

    [Fact]
    public async Task The_pause_session_is_closed_before_the_worker_is_stopped()
    {
        var world = new PauseWorld();
        world.Engine.OnPauseDispose = () =>
        {
            world.Events.Add("close");
            return ValueTask.CompletedTask;
        };
        // The batch fails with its session still open, and the worker never ends.
        world.OnRelease = () => world.Reply.SetException(new EngineSqlException("refused", [102], 15));
        world.Copy.OnRun = () => Task.FromResult(1);
        world.Copy.OnStop = () => new TaskCompletionSource().Task;

        var run = world.RunAsync();
        await Assert.ThrowsAsync<SqlBranchException>(() => WithinAsync(run));

        Assert.Equal(["take", "batch", "poll", "copy", "release", "kill", "close", "stop"], world.Events);
    }

    [Fact]
    public async Task A_worker_that_cannot_be_stopped_does_not_hold_the_command()
    {
        var world = new PauseWorld();
        var never = new TaskCompletionSource<int>();
        world.Copy.OnRun = () =>
        {
            world.Answer("sqlbranch pause limit");
            return never.Task;
        };
        world.Copy.OnStop = () => throw new InvalidOperationException("The worker could not be reached.");

        var run = world.RunAsync();
        var error = await Assert.ThrowsAsync<SqlBranchException>(() => WithinAsync(run));

        Assert.Contains("copy limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(10), world.Clock.Elapsed);
    }

    [Fact]
    public async Task A_cancel_while_the_pause_session_closes_is_still_a_cancel()
    {
        var world = new PauseWorld();
        world.Engine.OnPauseDispose = () =>
        {
            world.Cancellation.Cancel();
            return ValueTask.CompletedTask;
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(world.RunAsync);

        Assert.Contains("Writes to branch dev1 go on.", error.Message, StringComparison.Ordinal);
        Assert.Contains("stop", world.Events);
    }

    [Fact]
    public async Task A_cancel_whose_kill_does_not_work_says_how_to_recover()
    {
        var world = new PauseWorld { Holds = false, OnRelease = null, KillFails = true };
        world.OnPoll = world.Cancellation.Cancel;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(world.RunAsync);

        Assert.DoesNotContain("go on", error.Message, StringComparison.Ordinal);
        Assert.Contains("sqlbranch engine stop", error.Message, StringComparison.Ordinal);
        Assert.Contains("KILL the session", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_poll_answered_before_the_client_stopped_starts_no_copy_after_the_limit()
    {
        var world = new PauseWorld();
        // The client is stopped between the engine's answer to the poll and reading it; the batch's answer is still on its way.
        world.OnPoll = () => world.Clock.Advance(TimeSpan.FromSeconds(31));
        world.OnRelease = () => world.Answer("sqlbranch pause limit");

        var error = await world.FailsAsync();

        Assert.Contains("copy limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(["take", "batch", "poll", "release"], world.Events);
        world.AssertNothingLeft();
    }

    [Fact]
    public async Task A_huge_copy_has_one_limit_for_the_batch_the_clock_and_the_message()
    {
        var world = new PauseWorld { Request = new PauseRequest("dev1", "7f3a", long.MaxValue, CloneMode.Copy) };
        world.OnRelease = () => world.Answer("sqlbranch pause limit");

        var error = await world.FailsAsync();

        Assert.Contains("@LockTimeout = 2147483000;", world.Batch, StringComparison.Ordinal);
        Assert.Contains("copy limit of 2147483 s", error.Message, StringComparison.Ordinal);
        Assert.Equal(PauseLimit.Maximum, PauseLimit.For(CloneMode.Copy, long.MaxValue));
        world.AssertNothingLeft();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pause_connection_that_breaks_is_no_proof_the_session_ended(bool faulted)
    {
        var world = new PauseWorld { OnRelease = null };
        // Sent for the KILL itself, and nothing left under that id when asked again.
        world.KillAnswers.Enqueue(1);
        world.KillAnswers.Enqueue(0);
        world.Copy.OnRun = () =>
        {
            if (faulted)
            {
                world.Reply.SetException(new EngineSqlException("The connection was lost.", [64], 20));
            }
            else
            {
                world.Answer(null);
            }

            return world.Copy.UntilStopped();
        };

        var error = await world.FailsAsync();

        Assert.Equal(2, world.Kills.Count);
        Assert.Contains("A connection to the engine failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("Run the command again.", error.Message, StringComparison.Ordinal);
        world.AssertNothingLeft();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_kill_that_cannot_be_confirmed_after_a_broken_connection_says_how_to_recover(bool stillThere)
    {
        // Either the session is still there when asked again, or the KILL cannot be sent at all.
        var world = new PauseWorld { OnRelease = null, KillSends = stillThere, KillFails = !stillThere };
        world.Copy.OnRun = () =>
        {
            world.Answer(null);
            return world.Copy.UntilStopped();
        };

        var error = await world.FailsAsync();

        Assert.Contains("could not be confirmed", error.Message, StringComparison.Ordinal);
        Assert.Contains("sqlbranch engine stop", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(100, false)]
    public async Task A_killed_session_is_asked_for_until_it_is_gone_for_at_most_1_s(int stillThere, bool gone)
    {
        var world = new PauseWorld { OnRelease = null, KillSends = true };
        for (var i = 0; i < stillThere; i++)
        {
            world.KillAnswers.Enqueue(1);
        }

        if (gone)
        {
            world.KillAnswers.Enqueue(0);
        }

        world.Copy.OnRun = () =>
        {
            world.Answer(null);
            world.Cancellation.Cancel();
            return world.Copy.UntilStopped();
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(world.RunAsync);

        if (gone)
        {
            Assert.Equal(stillThere + 1, world.Kills.Count);
            Assert.Contains("Writes to branch dev1 go on.", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(TimeSpan.FromSeconds(1), world.KilledAt[^1] - world.KilledAt[0]);
            Assert.Contains("sqlbranch engine stop", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_control_connection_that_cannot_open_says_how_to_recover_if_the_engine_stopped()
    {
        var world = new PauseWorld { OnRelease = null };
        world.Copy.OnRun = () =>
        {
            world.DeadMain = true;
            world.Engine.OnConnect = () => throw new InvalidOperationException("The engine stopped.");
            world.Answer(null);
            return world.Copy.UntilStopped();
        };

        var error = await world.FailsAsync();

        Assert.Contains("The engine cannot be reached", error.Message, StringComparison.Ordinal);
        Assert.Contains("If it stopped, the pause ended with it and 'sqlbranch engine start' is enough.", error.Message, StringComparison.Ordinal);
        Assert.Contains("If it still runs: That its session 57 ended could not be confirmed", error.Message, StringComparison.Ordinal);
        Assert.Contains("sqlbranch engine stop", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_pause_keeps_its_message_when_the_question_after_it_fails(bool ownerFails)
    {
        var world = new PauseWorld { Holds = false, OnRelease = null };
        world.OnPoll = () => world.Answer("sqlbranch pause failed 5069 ALTER DATABASE statement failed.");
        if (ownerFails)
        {
            world.OwnerFailure = new InvalidOperationException("The connection was lost.");
        }
        else
        {
            world.ChangedCheck = _ => throw new InvalidOperationException("The connection was lost.");
        }

        var error = await world.FailsAsync();

        Assert.Contains("(error 5069)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancel_during_the_question_after_a_refusal_is_a_cancel_and_reaches_it()
    {
        var world = new PauseWorld { Holds = false, OnRelease = null };
        world.OnPoll = () => world.Answer("sqlbranch pause failed 5069 ALTER DATABASE statement failed.");
        var reached = false;
        world.ChangedCheck = token =>
        {
            world.Cancellation.Cancel();
            reached = token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
            return false;
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(world.RunAsync);

        Assert.True(reached, "The check got another token than the command's.");
        Assert.Contains("Writes to branch dev1 go on.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_check_of_session_and_login_time_and_the_kill_are_one_batch() =>
        Assert.Equal(
            "IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE session_id = 57 AND CONVERT(varchar(27), login_time, 121) = @login) " +
            "BEGIN KILL 57; SELECT 1; END ELSE SELECT 0;",
            BranchPause.KillSql(57));

    [Fact]
    public void Names_are_escaped_in_the_batch()
    {
        var batch = BranchPause.Batch("a]'b", "7f3a", TimeSpan.FromSeconds(30));

        Assert.Contains("ALTER DATABASE [a]]'b] ", batch, StringComparison.Ordinal);
        Assert.Contains("DB_ID(N'a]''b')", batch, StringComparison.Ordinal);
    }

    private sealed class FakeCopy(List<string> events) : IPauseCopy
    {
        private readonly TaskCompletionSource<int> _stopped = new();

        public Func<Task<int>>? OnRun { get; set; }

        public Func<Task>? OnStop { get; set; }

        public Task<int> UntilStopped() => _stopped.Task;

        public Task<int> RunAsync(CancellationToken cancellationToken)
        {
            events.Add("copy");
            return OnRun?.Invoke() ?? Task.FromResult(0);
        }

        public Task StopAsync()
        {
            events.Add("stop");
            _stopped.TrySetResult(137);
            return OnStop?.Invoke() ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// A fake engine for one pause. By default the pause holds at the first poll and the batch answers <c>held</c> when
    /// the lock is released, as the real engine does.
    /// </summary>
    private sealed class PauseWorld
    {
        public PauseWorld()
        {
            Copy = new FakeCopy(Events);
            OnRelease = () => Answer(Held);
            Engine.PauseBatch = _ =>
            {
                Events.Add("batch");
                OnBatch?.Invoke();
                return Reply.Task;
            };
            Engine.OnTakeLock = _ => Events.Add("take");
            Engine.OnReleaseLock = _ =>
            {
                Events.Add("release");
                OnRelease?.Invoke();
            };
            Engine.ParameterizedScalarHandler = Scalar;
        }

        public FakeEngineConnector Engine { get; } = new() { SaPassword = "pw", TrackSessionLocks = true };

        public AdvancingClock Clock { get; } = new();

        public List<string> Events { get; } = [];

        public List<object?> Kills { get; } = [];

        /// <summary>The <c>KILL</c> batch fails instead of answering.</summary>
        public bool KillFails { get; init; }

        /// <summary>What the <c>KILL</c> batch answers, one per call, before <see cref="KillSends"/> counts.</summary>
        public Queue<int> KillAnswers { get; } = new();

        public List<TimeSpan> KilledAt { get; } = [];

        public FakeCopy Copy { get; }

        public TaskCompletionSource<string?> Reply { get; } = new();

        public CancellationTokenSource Cancellation { get; } = new();

        public PauseRequest Request { get; init; } = new("dev1", "7f3a", 100 << 20, CloneMode.Thin);

        public bool Holds { get; set; } = true;

        public int? Owner { get; init; }

        public Exception? OwnerFailure { get; set; }

        public Func<CancellationToken, bool>? ChangedCheck { get; set; }

        public bool Changed { get; init; }

        public bool KillSends { get; init; }

        public Exception? PollFailure { get; init; }

        /// <summary>Every statement of the first main session fails, as on a connection that is gone.</summary>
        public bool DeadMain { get; set; }

        public Action? OnBatch { get; set; }

        public Action? OnPoll { get; set; }

        public Action? OnRelease { get; set; }

        public string Batch => Engine.Statements.Single(s => s.Contains("SUSPEND_FOR_SNAPSHOT_BACKUP", StringComparison.Ordinal));

        public void Answer(string? message) => Reply.TrySetResult(message);

        public async Task RunAsync()
        {
            var endpoint = EngineEndpoint.Loopback(14330);
            await using var main = await Engine.ConnectAsync(endpoint, "pw", CancellationToken.None);
            await new BranchPause(Engine, Clock).RunAsync(
                main, endpoint, "pw", Request, Copy, token => Task.FromResult(ChangedCheck?.Invoke(token) ?? Changed), Cancellation.Token);
        }

        public Task<SqlBranchException> FailsAsync() => Assert.ThrowsAsync<SqlBranchException>(RunAsync);

        /// <summary>The pause lock is free, the pause session is closed, and no pause was ended with <c>OFF</c>.</summary>
        public void AssertNothingLeft()
        {
            Assert.Empty(Engine.HeldLocks);
            Assert.Equal(Engine.PauseSessionsOpened, Engine.PauseSessionsDisposed);
            Assert.DoesNotContain(Engine.Statements, s => s.Contains("SNAPSHOT_BACKUP = OFF", StringComparison.OrdinalIgnoreCase));
        }

        private object? Scalar(string sql, IReadOnlyDictionary<string, object?> parameters)
        {
            if (sql == BranchPause.HoldsSql)
            {
                // Only the first poll is recorded; a pause that does not hold is polled many times.
                if (!Events.Contains("poll"))
                {
                    Events.Add("poll");
                }

                OnPoll?.Invoke();
                if (PollFailure is not null)
                {
                    throw PollFailure;
                }

                Assert.Equal(57, parameters["session"]);
                return Holds ? 1 : 0;
            }

            if (sql == BranchPause.OwnerSql)
            {
                return OwnerFailure is null ? Owner : throw OwnerFailure;
            }

            Assert.Equal(BranchPause.KillSql(57), sql);
            if (DeadMain && Engine.SessionsOpened == 1)
            {
                throw new InvalidOperationException("The connection was lost.");
            }
            Kills.Add(parameters["login"]);
            KilledAt.Add(Clock.Elapsed);
            Events.Add("kill");
            if (KillFails)
            {
                throw new InvalidOperationException("The KILL could not be sent.");
            }

            if (KillAnswers.TryDequeue(out var answer))
            {
                return answer;
            }

            if (KillSends)
            {
                Answer(null);
            }

            return KillSends ? 1 : 0;
        }
    }
}
