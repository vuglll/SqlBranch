using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;

namespace SqlBranch.Core.Tests.Fakes;

/// <summary>
/// The engine as the setup of an agent branch and the removal of its database see it: databases with their files, what the
/// check finds, and every statement and script in one list.
/// </summary>
internal sealed class AgentEngine
{
    public const string Branch = "agent-0000000a";
    public const string Primary = "/pool/branches/agent-0000000a/data/shop.mdf";

    public AgentEngine()
    {
        Connector.SaPassword = "pw";
        Connector.RowsHandler = (sql, _) => Rows(sql);
        Connector.QueryHandler = Query;
        Connector.ScalarHandler = sql => sql.Contains("query_store", StringComparison.Ordinal) ? "READ_WRITE"
            : sql.Contains("HAS_DBACCESS", StringComparison.Ordinal) ? (Access ? 1 : 0) : null;
        Connector.ExecuteHandler = Execute;
    }

    public FakeEngineConnector Connector { get; } = new();

    public List<string> Log => Connector.Statements;

    public PauseClock Clock { get; } = new();

    public sealed record Database(int Id, string Name, string State, params string[] Files);

    public List<Database> Databases { get; } = [];

    /// <summary>Rows of the check: kind, name, login.</summary>
    public List<object?[]> Findings { get; } = [];

    public List<int> Holders { get; } = [];

    public List<int> Waiting { get; } = [];

    /// <summary>The logins with a session in the database; null: reading them fails.</summary>
    public List<string>? Logins { get; set; } = [];

    public List<string> Triggers { get; } = [];

    public bool Access { get; set; } = true;

    public bool ReadOnlyAttach { get; set; } = true;

    /// <summary>Throws for a statement, before it takes effect.</summary>
    public Func<string, Exception?>? Fail { get; set; }

    /// <summary>The kept connection is gone: its next question about itself fails.</summary>
    public bool KeptLost { get; set; }

    private bool _writable;

    public static EngineSqlException Refusal(int number) => new("refused", [number], 16);

    public static EngineSqlException Lost() => new("lost", [64], 20);

    public static ImageManifest Manifest(bool log = true) => new(
        ImageManifest.CurrentFormat, "shop", "Shop", "16.0",
        [new ImageFile("Shop", "shop.mdf", "data", 1), .. log ? new[] { new ImageFile("Shop_log", "shop.ldf", "log", 1) } : []],
        "FULL", "SIMPLE", 1, false, DateTimeOffset.UnixEpoch, null, null, new Dictionary<string, string>());

    public AgentBranchSetup Setup(Func<string, IEngineSession, CancellationToken, Task>? afterStep = null) => new(Connector, EngineEndpoint.Loopback(1433), "pw", (script, _) =>
    {
        Log.Add("sh: " + script);
        _writable |= script.StartsWith("chmod 640", StringComparison.Ordinal);
        return Task.FromResult(FakeContainerRuntime.Ok());
    }, Clock) { NewUserName = () => "sqlbranch_0123456789ab", AfterStep = afterStep };

    public Task<string> RunSetupAsync(AgentBranchSetup? setup = null, ImageManifest? manifest = null, CancellationToken cancellationToken = default) =>
        (setup ?? Setup()).RunAsync(Branch, manifest ?? Manifest(), _ =>
        {
            Log.Add("create login");
            return Task.FromResult("sqlbranch_mcp_" + Branch);
        }, new RemovalDeadline(Clock, RemovalDeadline.Default), cancellationToken);

    public AgentDatabaseRemover Remover() => new(Connector, EngineEndpoint.Loopback(1433), "pw", Clock);

    public Task RemoveAsync(string? primary = Primary) =>
        Remover().RemoveAsync(Branch, primary, new RemovalDeadline(Clock, RemovalDeadline.Default), CancellationToken.None);

    public int IndexOf(string part) => Log.FindIndex(l => l.Contains(part, StringComparison.Ordinal));

    public int Count(string part) => Log.Count(l => l.Contains(part, StringComparison.Ordinal));

    private void Execute(string sql)
    {
        if (Fail?.Invoke(sql) is { } failure)
        {
            if (failure is EngineSqlException error && error.Has(6106) &&
                sql.Contains("IF ERROR_NUMBER() <> 6106 THROW", StringComparison.Ordinal))
            {
                return;
            }

            throw failure;
        }

        if (sql.StartsWith("CREATE DATABASE ", StringComparison.Ordinal))
        {
            Databases.Add(new Database(7, Branch, "ONLINE", Primary, "/pool/branches/agent-0000000a/data/shop.ldf"));
        }

        if (sql.Contains("DROP DATABASE [", StringComparison.Ordinal))
        {
            Databases.RemoveAll(d => sql.EndsWith($"DROP DATABASE [{d.Name.Replace("]", "]]", StringComparison.Ordinal)}];", StringComparison.Ordinal));
        }
    }

    private IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(string sql)
    {
        if (sql == BranchDatabases.FilesSql)
        {
            return [.. Databases.SelectMany(d => d.Files.Select((path, i) => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = d.Id,
                ["name"] = d.Name,
                ["state"] = d.State,
                // A test that gives a secondary file first names it '*.ndf'.
                ["file_id"] = path.EndsWith(".ndf", StringComparison.Ordinal) ? 3 + i : 1 + i,
                ["path"] = path,
            }))];
        }

        return [new Dictionary<string, object?> { ["id"] = 7, ["recovery"] = "SIMPLE", ["page_verify"] = "CHECKSUM", ["read_only"] = ReadOnlyAttach }];
    }

    private List<object?[]> Query(string sql)
    {
        if (sql == AgentBranchSetup.CheckSql)
        {
            return [.. Findings];
        }

        if (sql.StartsWith("SELECT DB_ID(), DB_NAME()", StringComparison.Ordinal))
        {
            return KeptLost ? throw new InvalidOperationException("The connection is closed.")
                : [[(short)7, Branch, "SINGLE_USER", !_writable]];
        }

        if (sql.Contains("original_login_name", StringComparison.Ordinal))
        {
            return Logins is null ? throw Refusal(300) : [.. Logins.Select(l => new object?[] { l })];
        }

        if (sql.Contains("FROM sys.triggers", StringComparison.Ordinal))
        {
            return [.. Triggers.Select(t => new object?[] { t })];
        }

        if (!sql.Contains("dm_tran_locks", StringComparison.Ordinal))
        {
            return [];
        }

        var sessions = sql.Contains("l.request_status = N'GRANT'", StringComparison.Ordinal) ? Holders : Holders.Concat(Waiting);
        return [.. sessions.Select(h => new object?[] { h })];
    }

    /// <summary>A short pause passes at once and moves the clock; a timer of a statement's limit never fires.</summary>
    internal sealed class PauseClock : TimeProvider
    {
        private TimeSpan _elapsed;
        private readonly List<(TimeSpan Due, TimerCallback Callback, object? State)> _limits = [];

        /// <summary>Lets the time of a limit of exactly <paramref name="limit"/> run out now.</summary>
        public void Expire(TimeSpan limit)
        {
            Advance(limit);
            foreach (var timer in _limits.Where(t => t.Due == limit).ToArray())
            {
                _limits.Remove(timer);
                timer.Callback(timer.State);
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _elapsed.Ticks;

        public void Advance(TimeSpan duration) => _elapsed += duration;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime <= AgentDatabaseRemover.Pause)
            {
                Advance(dueTime);
                callback(state);
            }
            else
            {
                _limits.Add((dueTime, callback, state));
            }

            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
