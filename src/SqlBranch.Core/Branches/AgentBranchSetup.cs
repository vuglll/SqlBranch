using System.Data.Common;
using System.Globalization;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;

namespace SqlBranch.Core.Branches;

/// <summary>
/// Steps 1 to 9 of design D3 of add-mcp-server. The clone's files are not writable for the engine when they are attached,
/// <c>sa</c> takes the database for itself and checks who may act as its owner, and only then makes it writable, gives
/// the agent its access with the image's database triggers off, and opens it. If setup fails, it tries to remove the database.
/// </summary>
internal sealed class AgentBranchSetup(
    IEngineConnector connector,
    EngineEndpoint endpoint,
    string password,
    Func<string, CancellationToken, Task<ContainerResult>> runScript,
    TimeProvider? time = null)
{
    /// <summary>The names of the steps, as <see cref="AfterStep"/> sees them.</summary>
    public static readonly IReadOnlyList<string> StepNames = ["attach", "take", "check", "writable", "options", "access", "open"];

    /// <summary>How long the opening step may run, including retries.</summary>
    public static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the take may run. A login that keeps re-entering the database makes SQL Server wait for it, not fail.
    /// </summary>
    public static readonly TimeSpan TakeLimit = TimeSpan.FromSeconds(10);

    private const string ModesTag = "SQLBRANCH_MODES=";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Runs after each step with the step's name and the kept connection. A test fails or kills it here.</summary>
    public Func<string, IEngineSession, CancellationToken, Task>? AfterStep { get; init; }

    /// <summary>Lets a test add to the statements of the access transaction, to stop it halfway.</summary>
    public Func<IReadOnlyList<string>, IReadOnlyList<string>>? RewriteAccess { get; init; }

    public Func<string> NewUserName { get; init; } = AgentAccess.NewUserName;

    // ---- step 1 ----

    /// <summary>
    /// A shell fragment that finds out whether the pool honours file modes: it makes a file of mode 440 in
    /// <paramref name="directory"/>, tries to append to it as the engine's user, and deletes it. Only a clear refusal counts.
    /// </summary>
    public static string ModeProbeScript(string directory)
    {
        var file = Quoting.Shell(directory + "/.modeprobe");
        return $"f={file}; r=unclear; if [ \"$(id -u)\" != 0 ] && : > \"$f\" && chmod 440 \"$f\" && [ \"$(stat -c %a \"$f\")\" = 440 ]; then " +
            "if (printf x >> \"$f\") 2>/dev/null; then r=ignored; elif [ -f \"$f\" ] && [ ! -s \"$f\" ]; then r=honoured; fi; fi; " +
            $"rm -f \"$f\"; echo {ModesTag}$r";
    }

    /// <summary>Refuses the pool unless the output of <see cref="ModeProbeScript"/> says that the append was refused.</summary>
    public static void RequireModesHonoured(ContainerResult probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var answers = probe.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith(ModesTag, StringComparison.Ordinal)).Select(l => l[ModesTag.Length..]).ToArray();
        if (!probe.Succeeded || answers is not ["honoured"])
        {
            throw Refused(AgentRefusalCause.PoolIgnoresModes,
                "The pool does not clearly honour file modes, as a folder shared from macOS does not, so an agent branch cannot be set up safely on it. " +
                "Use the managed pool.");
        }
    }

    // ---- steps 2 to 9 ----

    /// <summary>
    /// Attaches the cloned files of <paramref name="branch"/> and returns the name of the agent's user in it, with the database
    /// open. <paramref name="createLogin"/> makes the agent's login and returns its name. On failure it tries to remove the
    /// database within <paramref name="cleanup"/> and throws the failure with details of anything left.
    /// </summary>
    public async Task<string> RunAsync(
        string branch, ImageManifest manifest, Func<CancellationToken, Task<string>> createLogin, RemovalDeadline cleanup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(createLogin);
        ArgumentNullException.ThrowIfNull(cleanup);
        if (!manifest.Files.Any(f => f.Type == "log"))
        {
            throw Refused(AgentRefusalCause.ImageFiles, "The image has no log file. Build the image again on this engine.");
        }

        var data = BranchPaths.Data(branch);
        foreach (var file in manifest.Files)
        {
            BranchFiles.RequireSafeFileName(file.FileName, manifest.Name);
        }

        var paths = string.Join(' ', manifest.Files.Select(f => Quoting.Shell($"{data}/{f.FileName}")));
        await ModeAsync("440", paths, cancellationToken).ConfigureAwait(false);

        var session = await connector.ConnectKeptAsync(endpoint, password, cancellationToken).ConfigureAwait(false);
        var run = new Run(session, branch);
        try
        {
            try
            {
                return await StepsAsync(run, manifest, data, paths, createLogin, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Release the single-user slot before undo looks for the database.
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Whatever failed, the database is dropped and then the failure is reported.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var leftover = await AbandonAsync(run, BranchDatabases.PrimaryPath(branch, manifest), cleanup).ConfigureAwait(false);
            var cleanupFailure = leftover is null ? string.Empty : $" The cleanup failed too: {leftover.Message}";
            // SqlClient reports a cancelled statement as a SQL error.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The setup was cancelled." + cleanupFailure, ex, cancellationToken);
            }

            var failure = ex is EngineSqlException or DbException or InvalidOperationException ? Wrap(run, ex) : ex;
            if (leftover is not null)
            {
                if (failure is OperationCanceledException cancelled)
                {
                    throw new OperationCanceledException(cancelled.Message + cleanupFailure, cancelled, cancelled.CancellationToken);
                }

                throw new SqlBranchException(ErrorCodes.OperationFailed, failure.Message + cleanupFailure, failure)
                {
                    Refusal = (failure as SqlBranchException)?.Refusal,
                };
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }

    private sealed class Run(IEngineSession session, string branch)
    {
        public IEngineSession Session { get; } = session;

        public string Branch { get; } = branch;

        /// <summary>The database this run attached, once it is known.</summary>
        public int? DatabaseId { get; set; }

        public bool AttachStarted { get; set; }

        public bool Attached { get; set; }
    }

    private async Task<string> StepsAsync(
        Run run, ImageManifest manifest, string data, string paths, Func<CancellationToken, Task<string>> createLogin, CancellationToken cancellationToken)
    {
        var (session, branch) = (run.Session, run.Branch);
        var database = Quoting.Identifier(branch);

        // 2. Attach read only.
        run.AttachStarted = true;
        await session.ExecuteAsync(AgentAccess.AttachStatement(branch, BranchFiles.AttachFiles(manifest, data)), cancellationToken).ConfigureAwait(false);
        run.Attached = true;

        // 3. The options the next steps lose.
        var rows = await session.QueryRowsAsync(
            "SELECT database_id AS id, recovery_model_desc AS recovery, page_verify_option_desc AS page_verify, is_read_only AS read_only " +
            "FROM sys.databases WHERE name = @n;",
            new Dictionary<string, object?> { ["n"] = branch }, cancellationToken).ConfigureAwait(false);
        var noted = rows.Count == 1 ? rows[0] : throw Interrupted("The new database is gone right after the attach.");
        run.DatabaseId = Convert.ToInt32(noted["id"], CultureInfo.InvariantCulture);
        if (!Convert.ToBoolean(noted["read_only"], CultureInfo.InvariantCulture))
        {
            throw Refused(AgentRefusalCause.PoolIgnoresModes, "The attach is not read only, so the pool does not honour file modes. Use the managed pool.");
        }

        var recovery = Option((string)noted["recovery"]!, "FULL", "SIMPLE", "BULK_LOGGED");
        var pageVerify = Option((string)noted["page_verify"]!, "CHECKSUM", "TORN_PAGE_DETECTION", "NONE");
        await DoneAsync("attach", session, cancellationToken).ConfigureAwait(false);

        // 4. Take the database. This connection is not left until the database is open.
        await TakeAsync(session, database, cancellationToken).ConfigureAwait(false);
        await DoneAsync("take", session, cancellationToken).ConfigureAwait(false);

        // 5. Check.
        await RequireNoForeignOwnersAsync(session, cancellationToken).ConfigureAwait(false);
        await DoneAsync("check", session, cancellationToken).ConfigureAwait(false);

        // 6. Make it writable.
        await ModeAsync("640", paths, cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync("ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE;", cancellationToken).ConfigureAwait(false);
        await DoneAsync("writable", session, cancellationToken).ConfigureAwait(false);

        // 7. Check again, then the options.
        var state = await session.QueryAsync(
            "SELECT DB_ID(), DB_NAME(), user_access_desc, is_read_only FROM sys.databases WHERE database_id = DB_ID();", cancellationToken).ConfigureAwait(false);
        if (state.Count != 1 || Convert.ToInt32(state[0][0], CultureInfo.InvariantCulture) != run.DatabaseId || (string?)state[0][1] != branch ||
            (string?)state[0][2] != "SINGLE_USER" || Convert.ToBoolean(state[0][3], CultureInfo.InvariantCulture))
        {
            throw Interrupted("The new database is not the one that was attached, or SqlBranch no longer holds it alone.");
        }

        await RequireNoForeignOwnersAsync(session, cancellationToken).ConfigureAwait(false);
        var store = (string?)await session.ScalarAsync("SELECT desired_state_desc FROM sys.database_query_store_options;", cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync($"ALTER DATABASE CURRENT SET RECOVERY {recovery};", cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync($"ALTER DATABASE CURRENT SET PAGE_VERIFY {pageVerify};", cancellationToken).ConfigureAwait(false);
        if (store is "READ_WRITE" or "READ_ONLY")
        {
            await session.ExecuteAsync($"ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = {store});", cancellationToken).ConfigureAwait(false);
        }

        await DoneAsync("options", session, cancellationToken).ConfigureAwait(false);

        // 8. Give access, in one transaction, with the image's enabled database triggers off.
        var login = await createLogin(cancellationToken).ConfigureAwait(false);
        var user = await GrantAsync(session, branch, login, cancellationToken).ConfigureAwait(false);
        await DoneAsync("access", session, cancellationToken).ConfigureAwait(false);

        // 9. Open. Two batches: in one, a failed MULTI_USER would give up a database that is still SINGLE_USER.
        await OpenAsync(session, branch, login, cancellationToken).ConfigureAwait(false);
        await DoneAsync("open", session, cancellationToken).ConfigureAwait(false);
        return user;
    }

    private async Task<string> GrantAsync(IEngineSession session, string branch, string login, CancellationToken cancellationToken)
    {
        var securables = await AgentAccess.ReadSecurablesAsync(session, branch, cancellationToken).ConfigureAwait(false);
        var taken = new HashSet<string>(securables.Principals, StringComparer.OrdinalIgnoreCase);
        string user;
        do
        {
            user = NewUserName();
        }
        while (taken.Contains(user));

        var triggers = (await session.QueryAsync(
                "SELECT name FROM sys.triggers WHERE parent_class = 0 AND is_disabled = 0 ORDER BY name;", cancellationToken).ConfigureAwait(false))
            .Select(r => (string)r[0]!).ToArray();
        IReadOnlyList<string> statements =
        [
            .. triggers.Select(AgentAccess.DisableTriggerStatement),
            .. AgentAccess.SetupStatements(user, login, securables),
            .. triggers.Select(AgentAccess.EnableTriggerStatement),
        ];
        await session.ExecuteAsync(AgentAccess.SetupBatch(branch, RewriteAccess?.Invoke(statements) ?? statements), cancellationToken).ConfigureAwait(false);
        return user;
    }

    private async Task TakeAsync(IEngineSession session, string database, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(TakeLimit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await session.ExecuteAsync($"USE {database}; ALTER DATABASE CURRENT SET SINGLE_USER WITH ROLLBACK IMMEDIATE;", linked.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // SqlClient reports a cancelled statement in more than one way.
        catch (Exception ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"SqlBranch could not take the new database for itself within {TakeLimit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds, " +
                "as happens when a program keeps connecting to it.", ex)
            {
                Refusal = new AgentRefusal(AgentRefusalCause.Interrupted, []),
            };
        }
    }

    private async Task OpenAsync(IEngineSession session, string branch, string login, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(OpenLimit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    await session.ExecuteAsync("ALTER DATABASE CURRENT SET MULTI_USER WITH ROLLBACK IMMEDIATE;", linked.Token).ConfigureAwait(false);
                    break;
                }
                catch (EngineSqlException ex) when (ex.Has(924) && !ex.OutcomeUnknown)
                {
                    await Task.Delay(AgentDatabaseRemover.Pause, _time, linked.Token).ConfigureAwait(false);
                }
            }

            linked.Token.ThrowIfCancellationRequested();
            await session.ExecuteAsync("USE master;", linked.Token).ConfigureAwait(false);
            var hasAccess = await AgentAccess.HasAccessAsync(session, branch, login, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (!hasAccess)
            {
                throw Refused(AgentRefusalCause.ConnectDenied, "The image does not let the new user connect. Remove the DENY CONNECT and build the image again.");
            }
        }
#pragma warning disable CA1031 // SqlClient reports a cancelled statement in more than one way.
        catch (Exception ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"SqlBranch could not open the new database within {OpenLimit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds. Try again, or check the image.", ex)
            {
                Refusal = new AgentRefusal(AgentRefusalCause.Interrupted, []),
            };
        }
    }

    /// <summary>The check of step 5, run inside the branch's database.</summary>
    private static async Task RequireNoForeignOwnersAsync(IEngineSession session, CancellationToken cancellationToken)
    {
        var rows = await session.QueryAsync(CheckSql, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return;
        }

        var found = rows.Select(r => new AgentFinding(
            Enum.Parse<AgentFindingKind>((string)r[0]!), r[1] as string ?? string.Empty, r[2] as string)).ToArray();
        if (found.Any(f => f.Kind == AgentFindingKind.PublicPermission && f.Name == DeniedConnect))
        {
            throw Refused(AgentRefusalCause.ConnectDenied, "The image denies CONNECT to public, so the new user cannot connect. Remove the DENY and build the image again.",
                [.. found]);
        }

        throw Refused(AgentRefusalCause.ImageAccess,
            $"The image gives others the rights of an owner: {string.Join(", ", found.Select(f => f.ToString()))}. " +
            "Take the rights away or drop the user, and build the image again.", found);
    }

    private const string DeniedConnect = "DENY CONNECT";

    /// <summary>One row for each finding: its kind, a name, and a login. No rows: the check passes.</summary>
    public const string CheckSql =
        "SELECT N'UserOfLogin', p.name COLLATE DATABASE_DEFAULT, s.name COLLATE DATABASE_DEFAULT FROM sys.database_principals AS p " +
        "JOIN master.sys.server_principals AS s ON s.sid = p.sid " +
        "WHERE p.type <> 'R' AND s.type <> 'R' AND ISNULL(IS_SRVROLEMEMBER('sysadmin', s.name), 0) = 0 " +
        "UNION ALL SELECT N'Owner', N'', NULL FROM sys.databases WHERE database_id = DB_ID() AND owner_sid <> 0x01 " +
        "UNION ALL SELECT N'GuestRole', USER_NAME(role_principal_id), NULL FROM sys.database_role_members WHERE member_principal_id = 2 " +
        "UNION ALL SELECT N'GuestPermission', permission_name COLLATE DATABASE_DEFAULT, NULL FROM sys.database_permissions " +
        "WHERE grantee_principal_id = 2 AND state IN ('G', 'W') AND permission_name <> N'CONNECT' " +
        "UNION ALL SELECT N'PublicPermission', permission_name COLLATE DATABASE_DEFAULT, NULL FROM sys.database_permissions " +
        "WHERE grantee_principal_id = 0 AND state IN ('G', 'W') AND (permission_name IN (N'CONTROL', N'TAKE OWNERSHIP', N'ALTER', N'IMPERSONATE') " +
        "OR (class = 0 AND (permission_name LIKE N'ALTER ANY%' OR permission_name LIKE N'CREATE%'))) " +
        "UNION ALL SELECT N'PublicPermission', N'DENY CONNECT', NULL FROM sys.database_permissions " +
        "WHERE grantee_principal_id = 0 AND class = 0 AND state = 'D' AND permission_name = N'CONNECT';";

    // ---- failure ----

    /// <summary>Removes the new database by its files and returns why removal failed, if it did.</summary>
    private async Task<Exception?> AbandonAsync(Run run, string? primaryPath, RemovalDeadline cleanup)
    {
        if (!run.AttachStarted)
        {
            return null;
        }

        try
        {
            await new AgentDatabaseRemover(connector, endpoint, password, _time)
                .RemoveAsync(run.Branch, primaryPath, cleanup, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (SqlBranchException ex)
        {
            return ex;
        }
    }

    /// <summary>A refused attach says something about the image's files; anything later, or an unclear answer, does not.</summary>
    private static SqlBranchException Wrap(Run run, Exception failure) => run.Attached || failure is not EngineSqlException { OutcomeUnknown: false }
        ? Interrupted($"The new branch could not be set up ({failure.Message}). Try again, or check the image.")
        : Refused(AgentRefusalCause.ImageFiles,
            $"The image's files could not be attached read only ({failure.Message}). Build the image again on this engine.");

    private static SqlBranchException Interrupted(string message) => Refused(AgentRefusalCause.Interrupted, message);

    private static SqlBranchException Refused(AgentRefusalCause cause, string message, IReadOnlyList<AgentFinding>? found = null) =>
        new(ErrorCodes.OperationFailed, message) { Refusal = new AgentRefusal(cause, found ?? []) };

    private static string Option(string value, params string[] known) =>
        known.Contains(value, StringComparer.Ordinal) ? value : throw Interrupted("The new database has a setting SqlBranch does not know.");

    private async Task ModeAsync(string mode, string paths, CancellationToken cancellationToken)
    {
        var result = await runScript($"chmod {mode} -- {paths}", cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new SqlBranchException($"The engine could not do this step (setting the file modes), {BranchEngine.Detail(result)}.");
        }
    }

    private async Task DoneAsync(string step, IEngineSession session, CancellationToken cancellationToken)
    {
        if (AfterStep is { } hook)
        {
            await hook(step, session, cancellationToken).ConfigureAwait(false);
        }
    }
}
