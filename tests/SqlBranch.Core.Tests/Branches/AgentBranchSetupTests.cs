using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Branches;

/// <summary>Task 1.1 of add-mcp-server: the order of the setup's statements and what it does when it cannot go on.</summary>
public sealed class AgentBranchSetupTests
{
    private const string Drop = "DROP DATABASE [agent-0000000a];";

    private readonly AgentEngine _engine = new();

    private async Task<SqlBranchException> RefusedAsync(AgentRefusalCause cause, AgentBranchSetup? setup = null)
    {
        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RunSetupAsync(setup));
        Assert.NotNull(failure.Refusal);
        Assert.Equal(cause, failure.Refusal.Cause);
        Assert.Empty(_engine.Databases);
        return failure;
    }

    [Fact]
    public async Task The_statements_run_in_the_order_of_the_design()
    {
        _engine.Triggers.Add("a]b");

        var user = await _engine.RunSetupAsync();

        Assert.Equal("sqlbranch_0123456789ab", user);
        string[] order =
        [
            "sh: chmod 440 -- '/pool/branches/agent-0000000a/data/shop.mdf' '/pool/branches/agent-0000000a/data/shop.ldf'",
            "FOR ATTACH WITH RESTRICTED_USER", "USE [agent-0000000a]; ALTER DATABASE CURRENT SET SINGLE_USER WITH ROLLBACK IMMEDIATE;",
            "N'UserOfLogin'", "sh: chmod 640 -- ", "ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;", "SELECT DB_ID(), DB_NAME()",
            "desired_state_desc", "SET RECOVERY SIMPLE;", "SET PAGE_VERIFY CHECKSUM;", "SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE);",
            "create login", "DISABLE TRIGGER [a]]b] ON DATABASE;", "ALTER DATABASE CURRENT SET MULTI_USER WITH ROLLBACK IMMEDIATE;",
            "USE master;", "HAS_DBACCESS",
        ];
        var positions = order.Select(_engine.IndexOf).ToArray();
        Assert.True(positions.All(p => p >= 0) && positions.SequenceEqual(positions.Order()), string.Join('\n', _engine.Log));
        Assert.Equal(2, _engine.Count("N'UserOfLogin'"));
        var access = _engine.Log[_engine.IndexOf("DISABLE TRIGGER")];
        Assert.True(access.IndexOf("BEGIN TRANSACTION", StringComparison.Ordinal) < access.IndexOf("DISABLE TRIGGER", StringComparison.Ordinal));
        Assert.True(access.IndexOf("CREATE USER", StringComparison.Ordinal) < access.IndexOf("ENABLE TRIGGER [a]]b]", StringComparison.Ordinal));
        Assert.EndsWith("COMMIT TRANSACTION;';", access, StringComparison.Ordinal);
        Assert.Equal(-1, _engine.IndexOf("DROP DATABASE"));
    }

    [Theory]
    [InlineData("UserOfLogin", "bob", "bob", "the user 'bob' of the login 'bob'")]
    [InlineData("Owner", "", null, "an owner that is not sa")]
    [InlineData("GuestRole", "db_owner", null, "guest in the role 'db_owner'")]
    [InlineData("GuestPermission", "INSERT", null, "guest with the permission INSERT")]
    [InlineData("PublicPermission", "CONTROL", null, "public with the permission CONTROL")]
    public async Task A_finding_of_the_check_refuses_the_image_and_drops_the_database_from_the_same_connection(string kind, string name, string? login, string named)
    {
        _engine.Findings.Add([kind, name, login]);

        var failure = await RefusedAsync(AgentRefusalCause.ImageAccess);

        Assert.Contains(named, failure.Message, StringComparison.Ordinal);
        Assert.Equal(kind, failure.Refusal!.Findings.Single().Kind.ToString());
        Assert.True(_engine.IndexOf("USE master;") < _engine.IndexOf(Drop));
        Assert.Equal(-1, _engine.IndexOf("chmod 640"));
        Assert.Equal(-1, _engine.IndexOf("create login"));
    }

    [Fact]
    public async Task A_finding_of_the_second_check_refuses_too()
    {
        var setup = new AgentBranchSetup(_engine.Connector, EngineEndpoint.Loopback(1433), "pw", (_, _) => Task.FromResult(FakeContainerRuntime.Ok()), _engine.Clock)
        {
            AfterStep = (step, _, _) =>
            {
                if (step == "writable")
                {
                    _engine.Findings.Add(["GuestRole", "db_owner", null]);
                }

                return Task.CompletedTask;
            },
        };

        // The fake's state still says read only, because this script runner writes nothing.
        await RefusedAsync(AgentRefusalCause.Interrupted, setup);
        Assert.Equal(-1, _engine.IndexOf("create login"));
    }

    [Fact]
    public async Task A_denied_connect_has_its_own_cause()
    {
        _engine.Findings.Add(["PublicPermission", "DENY CONNECT", null]);

        Assert.Contains("CONNECT", (await RefusedAsync(AgentRefusalCause.ConnectDenied)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_user_that_cannot_connect_after_the_opening_is_not_handed_out()
    {
        _engine.Access = false;

        await RefusedAsync(AgentRefusalCause.ConnectDenied);

        Assert.True(_engine.IndexOf("SET MULTI_USER") < _engine.IndexOf(Drop));
    }

    [Fact]
    public async Task An_attach_that_is_writable_refuses_the_pool()
    {
        _engine.ReadOnlyAttach = false;

        await RefusedAsync(AgentRefusalCause.PoolIgnoresModes);
    }

    [Fact]
    public async Task An_attach_that_the_server_refuses_says_to_build_the_image_again()
    {
        _engine.Fail = sql => sql.StartsWith("CREATE DATABASE", StringComparison.Ordinal) ? AgentEngine.Refusal(3415) : null;

        Assert.Contains("Build the image again", (await RefusedAsync(AgentRefusalCause.ImageFiles)).Message, StringComparison.Ordinal);
        Assert.Equal(-1, _engine.IndexOf("DROP DATABASE"));
    }

    [Fact]
    public async Task An_image_without_a_log_is_refused_before_anything_is_touched()
    {
        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RunSetupAsync(manifest: AgentEngine.Manifest(log: false)));

        Assert.Equal(AgentRefusalCause.ImageFiles, failure.Refusal!.Cause);
        Assert.Empty(_engine.Log);
    }

    [Fact]
    public async Task A_924_at_the_opening_is_tried_again()
    {
        var failures = 3;
        _engine.Fail = sql => sql.Contains("SET MULTI_USER", StringComparison.Ordinal) && failures-- > 0 ? AgentEngine.Refusal(924) : null;

        await _engine.RunSetupAsync();

        Assert.Equal(4, _engine.Count("SET MULTI_USER"));
        Assert.Equal(1, _engine.Count("USE master;"));
    }

    [Fact]
    public async Task A_924_that_stays_for_ten_seconds_drops_the_branch_without_giving_up_the_database_first()
    {
        _engine.Fail = sql => sql.Contains("SET MULTI_USER", StringComparison.Ordinal) ? AgentEngine.Refusal(924) : null;

        await RefusedAsync(AgentRefusalCause.Interrupted);

        Assert.Equal(51, _engine.Count("SET MULTI_USER"));
        Assert.True(_engine.IndexOf("USE master;") > _engine.Log.FindLastIndex(l => l.Contains("SET MULTI_USER", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_lost_answer_at_the_opening_drops_the_database_that_may_be_open()
    {
        _engine.Fail = sql =>
        {
            if (!sql.Contains("SET MULTI_USER", StringComparison.Ordinal))
            {
                return null;
            }

            _engine.KeptLost = true;
            return AgentEngine.Lost();
        };

        await RefusedAsync(AgentRefusalCause.Interrupted);

        // The kept connection is gone, so the removal evicts and drops.
        Assert.True(_engine.IndexOf("ALTER DATABASE [agent-0000000a] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;") < _engine.IndexOf(Drop));
        Assert.Equal(-1, _engine.IndexOf("HAS_DBACCESS"));
    }

    [Fact]
    public async Task A_cancelled_setup_drops_the_branch_and_reports_the_cancel()
    {
        using var source = new CancellationTokenSource();
        _engine.Fail = sql =>
        {
            if (!sql.Contains("READ_WRITE WITH ROLLBACK", StringComparison.Ordinal))
            {
                return null;
            }

            source.Cancel();
            return new EngineSqlException("Operation cancelled by user.", [0], 11);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.RunSetupAsync(cancellationToken: source.Token));

        Assert.Empty(_engine.Databases);
    }

    [Fact]
    public async Task A_cleanup_that_runs_out_of_time_keeps_the_cause_and_names_what_is_left()
    {
        _engine.Findings.Add(["Owner", "", null]);
        _engine.Fail = sql => sql == Drop ? AgentEngine.Refusal(3702) : null;

        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => _engine.RunSetupAsync());

        Assert.Equal(AgentRefusalCause.ImageAccess, failure.Refusal!.Cause);
        Assert.Contains("The database 'agent-0000000a' could not be removed within 30 seconds", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_take_that_does_not_end_is_given_up_after_10_seconds_and_the_branch_is_dropped()
    {
        _engine.Fail = sql =>
        {
            if (!sql.StartsWith("USE [agent-0000000a]; ALTER DATABASE CURRENT SET SINGLE_USER", StringComparison.Ordinal))
            {
                return null;
            }

            _engine.Clock.Expire(AgentBranchSetup.TakeLimit);
            return new EngineSqlException("Operation cancelled by user.", [5069, 0], 16);
        };

        var failure = await RefusedAsync(AgentRefusalCause.Interrupted);

        Assert.Contains("could not take the new database for itself within 10 seconds", failure.Message, StringComparison.Ordinal);
        Assert.Equal(-1, _engine.IndexOf("N'UserOfLogin'"));
        Assert.Equal(-1, _engine.IndexOf("chmod 640"));
    }

    // ---- step 1 ----

    [Theory]
    [InlineData("SQLBRANCH_MODES=honoured\n", 0, true)]
    [InlineData("SQLBRANCH_MODES=ignored\n", 0, false)]
    [InlineData("SQLBRANCH_MODES=unclear\n", 0, false)]
    [InlineData("", 0, false)]
    [InlineData("honoured\n", 0, false)]
    [InlineData("SQLBRANCH_MODES=honoured\nSQLBRANCH_MODES=ignored\n", 0, false)]
    [InlineData("SQLBRANCH_MODES=honoured\n", 1, false)]
    public void Only_a_clear_refusal_of_the_append_accepts_the_pool(string output, int exit, bool accepted)
    {
        var probe = new ContainerResult(exit, output, string.Empty);
        if (accepted)
        {
            AgentBranchSetup.RequireModesHonoured(probe);
            return;
        }

        var failure = Assert.Throws<SqlBranchException>(() => AgentBranchSetup.RequireModesHonoured(probe));
        Assert.Equal(AgentRefusalCause.PoolIgnoresModes, failure.Refusal!.Cause);
        Assert.Contains("managed pool", failure.Message, StringComparison.Ordinal);
    }
}
