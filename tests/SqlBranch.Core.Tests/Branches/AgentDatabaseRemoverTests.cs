using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Tests.Fakes;
using Database = SqlBranch.Core.Tests.Fakes.AgentEngine.Database;

namespace SqlBranch.Core.Tests.Branches;

/// <summary>Task 1.1 of add-mcp-server: the removal of a database that someone may hold.</summary>
public sealed class AgentDatabaseRemoverTests
{
    private const string Single = "ALTER DATABASE [agent-0000000a] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;";
    private const string Drop = "DROP DATABASE [agent-0000000a];";

    private readonly AgentEngine _engine = new();

    private void Add(string name, params string[] files) =>
        _engine.Databases.Add(new Database(7 + _engine.Databases.Count, name, "ONLINE", files));

    [Fact]
    public async Task Eviction_and_drop_need_no_session_number()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Holders.Add(60);

        await _engine.RemoveAsync();

        Assert.Empty(_engine.Databases);
        Assert.Equal(1, _engine.Connector.KeptSessions);
        Assert.True(_engine.IndexOf(Single) < _engine.IndexOf(Drop));
        Assert.Equal(-1, _engine.IndexOf("KILL"));
        Assert.Equal(-1, _engine.IndexOf("dm_tran_locks"));
    }

    [Fact]
    public async Task A_holder_of_the_single_user_database_is_ended_in_one_batch_with_its_check_and_one_that_is_gone_stops_nothing()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Holders.AddRange([60, 61]);
        _engine.Waiting.Add(62);
        var held = true;
        _engine.Fail = sql =>
        {
            if (sql.EndsWith(Single, StringComparison.Ordinal) && held)
            {
                return AgentEngine.Refusal(5064);
            }

            if (sql.Contains("KILL 60;", StringComparison.Ordinal))
            {
                return AgentEngine.Refusal(6106);
            }

            held &= !sql.Contains("KILL 61;", StringComparison.Ordinal);
            return null;
        };

        await _engine.RemoveAsync();

        Assert.Empty(_engine.Databases);
        var kill = _engine.Log[_engine.IndexOf("KILL 61;")];
        AssertIdentityCheck(kill);
        Assert.Contains("d.user_access = 1", kill, StringComparison.Ordinal);
        Assert.Contains("l.request_status = N'GRANT' AND l.request_session_id = 61", kill, StringComparison.Ordinal);
        Assert.Contains("IF ERROR_NUMBER() <> 6106 THROW;", kill, StringComparison.Ordinal);
        Assert.Equal(-1, _engine.IndexOf("KILL 62;"));
        Assert.Equal(2, _engine.Count("KILL "));
    }

    [Fact]
    public async Task An_unexpected_kill_error_stops_the_holder_round_and_is_reported()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Holders.AddRange([60, 61]);
        _engine.Fail = sql =>
        {
            if (sql.EndsWith(Single, StringComparison.Ordinal))
            {
                return AgentEngine.Refusal(5064);
            }

            if (sql.Contains("KILL 60;", StringComparison.Ordinal))
            {
                _engine.Clock.Advance(RemovalDeadline.Default);
                return new EngineSqlException("KILL permission denied", [6102]);
            }

            return null;
        };

        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RemoveAsync());

        Assert.Equal(-1, _engine.IndexOf("KILL 61;"));
        Assert.Contains("Last error: KILL permission denied", failure.Message, StringComparison.Ordinal);
        Assert.Single(_engine.Databases);
    }

    [Fact]
    public async Task After_a_statement_that_ran_into_its_limit_the_database_is_looked_up_again_before_a_holder_is_ended()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Holders.Add(60);
        var first = true;
        _engine.Fail = sql =>
        {
            if (!sql.EndsWith(Single, StringComparison.Ordinal) || !first)
            {
                return null;
            }

            // What a held database really gives: error 5064 together with the cancel.
            first = false;
            return new SqlBranch.Core.Engine.EngineSqlException("cancelled", [5064, 0], 16);
        };

        await _engine.RemoveAsync();

        var failed = _engine.IndexOf(Single);
        var lookup = _engine.Log.FindIndex(failed + 1, l => l == BranchDatabases.FilesSql);
        Assert.True(failed < lookup && lookup < _engine.IndexOf("dm_tran_locks") && lookup < _engine.IndexOf("KILL 60;"), string.Join('\n', _engine.Log));
        Assert.Empty(_engine.Databases);
    }

    [Fact]
    public async Task A_holder_that_comes_back_is_tried_again_at_once_only_every_other_time()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Holders.Add(60);
        _engine.Fail = sql => sql.EndsWith(Single, StringComparison.Ordinal) ? AgentEngine.Refusal(5064) : null;

        await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RemoveAsync());

        // Two tries for each pause of 200 ms in the 30 seconds.
        Assert.InRange(_engine.Count("KILL 60;"), 298, 300);
    }

    [Theory]
    [InlineData(new[] { "sqlbranch_mcp_agent-0000000b", "reporting" }, "Sessions of these logins were in it: 'reporting', 'sqlbranch_mcp_agent-0000000b'.")]
    [InlineData(new string[0], "No session of a login was seen in it.")]
    [InlineData(null, "SqlBranch could not read which login is in it.")]
    public async Task A_removal_that_a_returning_login_blocks_gives_up_in_time_and_says_who_was_in_it(string[]? logins, string said)
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Logins = logins?.ToList();
        // What the engine does while a login keeps coming back: the eviction only ends when it is cancelled.
        _engine.Fail = sql =>
        {
            if (!sql.EndsWith(Single, StringComparison.Ordinal))
            {
                return null;
            }

            _engine.Clock.Advance(AgentDatabaseRemover.StatementWait);
            return AgentEngine.Refusal(5069);
        };
        var started = _engine.Clock.GetTimestamp();

        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RemoveAsync());

        Assert.Contains(said, failure.Message, StringComparison.Ordinal);
        Assert.Contains("within 30 seconds and is left", failure.Message, StringComparison.Ordinal);
        Assert.Contains("run the command again", failure.Message, StringComparison.Ordinal);
        Assert.InRange(_engine.Clock.GetElapsedTime(started), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(34));
        Assert.Equal(-1, _engine.IndexOf("DROP DATABASE"));
        Assert.Equal(-1, _engine.IndexOf("KILL"));
    }

    [Theory]
    [InlineData("OFFLINE")]
    [InlineData("RECOVERY_PENDING")]
    [InlineData("SUSPECT")]
    public async Task A_database_that_cannot_be_altered_is_dropped_directly(string state)
    {
        _engine.Databases.Add(new Database(7, AgentEngine.Branch, state, AgentEngine.Primary));

        await _engine.RemoveAsync();

        Assert.Empty(_engine.Databases);
        Assert.Equal(-1, _engine.IndexOf("SINGLE_USER"));
    }

    [Fact]
    public async Task A_renamed_database_is_found_by_its_primary_file_and_one_with_only_the_name_is_left_alone()
    {
        const string Primary = "/pool/branches/agent-0000000a/data/shop's.mdf";
        const string DropRenamed = "DROP DATABASE [ren]]a'med];";
        Add("ren]a'med", Primary);
        Add(AgentEngine.Branch, "/var/opt/mssql/data/other.mdf");

        await _engine.RemoveAsync(Primary);

        Assert.Equal([AgentEngine.Branch], _engine.Databases.Select(d => d.Name));
        var drop = _engine.Log[_engine.IndexOf(DropRenamed)];
        Assert.Contains("N'/pool/branches/agent-0000000a/data/shop''s.mdf'", drop, StringComparison.Ordinal);
        Assert.Contains("N'ren]a''med'", drop, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Single)]
    [InlineData(Drop)]
    public async Task A_name_replaced_after_discovery_is_left_alone_and_the_renamed_database_is_found(string operation)
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        var replaced = false;
        _engine.Fail = sql =>
        {
            if (replaced || !sql.EndsWith(operation, StringComparison.Ordinal))
            {
                return null;
            }

            replaced = true;
            _engine.Databases[0] = _engine.Databases[0] with { Name = "renamed" };
            Add(AgentEngine.Branch, "/var/opt/mssql/data/other.mdf");
            // Model the server's refusal when the batch checks the identity it discovered.
            return sql.Contains("THROW 51000", StringComparison.Ordinal) ? AgentEngine.Refusal(51000) : null;
        };

        await _engine.RemoveAsync();

        var stale = _engine.IndexOf(operation);
        if (operation == Drop)
        {
            AssertIdentityCheck(_engine.Log[stale]);
        }
        else
        {
            // Cheap to compile, or an ended holder is back before the eviction asks for its lock.
            Assert.StartsWith($"IF ISNULL(DB_ID(N'{AgentEngine.Branch}'), 0) <> 7 THROW 51000", _engine.Log[stale], StringComparison.Ordinal);
            Assert.DoesNotContain("sys.", _engine.Log[stale], StringComparison.Ordinal);
        }

        var rediscovery = _engine.Log.FindIndex(stale + 1, sql => sql == BranchDatabases.FilesSql);
        Assert.InRange(rediscovery, stale + 1, _engine.IndexOf("DROP DATABASE [renamed];") - 1);
        Assert.Equal(AgentEngine.Branch, Assert.Single(_engine.Databases).Name);
    }

    private static void AssertIdentityCheck(string sql)
    {
        Assert.StartsWith("IF NOT EXISTS (SELECT 1 FROM sys.databases AS d WHERE d.database_id = 7", sql, StringComparison.Ordinal);
        Assert.Contains($"CONVERT(varbinary(max), d.name) = CONVERT(varbinary(max), N'{AgentEngine.Branch}')", sql, StringComparison.Ordinal);
        Assert.Contains($"f.file_id = 1) = CONVERT(varbinary(max), N'{AgentEngine.Primary}')", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/pool/branches/agent-0000000a/data/extra.ndf", AgentEngine.Primary)]
    [InlineData("/pool/branches/agent-0000000a/data/SHOP.mdf", AgentEngine.Primary)]
    [InlineData(AgentEngine.Primary, null)]
    public async Task A_database_that_is_not_provably_the_branchs_stops_the_removal_before_any_drop(string file, string? primary)
    {
        Add(AgentEngine.Branch, "/pool/branches/agent-0000000a/data/mine.mdf");
        Add("other", file);

        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RemoveAsync(primary));

        Assert.Contains("'other'", failure.Message, StringComparison.Ordinal);
        Assert.Equal(2, _engine.Databases.Count);
        Assert.Equal(-1, _engine.IndexOf("DROP DATABASE"));
        Assert.Equal(-1, _engine.IndexOf("SINGLE_USER"));
    }

    [Fact]
    public async Task A_removal_that_runs_out_of_30_seconds_succeeds_when_run_again()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        var stuck = true;
        _engine.Fail = sql => stuck && sql.EndsWith(Drop, StringComparison.Ordinal) ? AgentEngine.Refusal(3702) : null;
        var started = _engine.Clock.GetTimestamp();

        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RemoveAsync());

        Assert.Contains("within 30 seconds", failure.Message, StringComparison.Ordinal);
        Assert.Contains("'agent-0000000a'", failure.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), _engine.Clock.GetElapsedTime(started));
        Assert.Single(_engine.Databases);

        stuck = false;
        await _engine.RemoveAsync();
        Assert.Empty(_engine.Databases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_during_the_holder_round_disposes_the_new_sa_session(bool duringHolderQuery)
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        _engine.Fail = sql => sql.EndsWith(Single, StringComparison.Ordinal) ? AgentEngine.Refusal(5064) : null;
        using var source = new CancellationTokenSource();
        var read = _engine.Connector.RowsHandler!;
        var query = _engine.Connector.QueryHandler!;
        _engine.Connector.RowsHandler = (sql, parameters) =>
        {
            if (!duringHolderQuery && _engine.Connector.SessionsOpened == 2)
            {
                source.Cancel();
                source.Token.ThrowIfCancellationRequested();
            }

            return read(sql, parameters);
        };
        _engine.Connector.QueryHandler = sql =>
        {
            if (duringHolderQuery && sql.StartsWith("SELECT DISTINCT l.request_session_id", StringComparison.Ordinal))
            {
                source.Cancel();
                source.Token.ThrowIfCancellationRequested();
            }

            return query(sql);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.Remover().RemoveAsync(
            AgentEngine.Branch, AgentEngine.Primary, new RemovalDeadline(_engine.Clock, RemovalDeadline.Default), source.Token));

        Assert.Equal(2, _engine.Connector.SessionsOpened);
        Assert.Equal(2, _engine.Connector.SessionsDisposed);
    }

    [Fact]
    public async Task A_cancelled_removal_stops()
    {
        Add(AgentEngine.Branch, AgentEngine.Primary);
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.Remover().RemoveAsync(
            AgentEngine.Branch, AgentEngine.Primary, new RemovalDeadline(_engine.Clock, RemovalDeadline.Default), source.Token));

        Assert.Single(_engine.Databases);
    }
}
