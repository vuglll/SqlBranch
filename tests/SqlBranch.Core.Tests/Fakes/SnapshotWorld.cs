using System.Text.RegularExpressions;
using SqlBranch.Core.Branches;

namespace SqlBranch.Core.Tests.Fakes;

/// <summary>One row of <c>sys.master_files</c> of the branch in the fake engine.</summary>
internal sealed record FakeFile(int Id, string Type, string Name, string Path, long Bytes);

/// <summary>
/// A <see cref="BranchWorld"/> with a branch <c>dev1</c> that can be snapshotted: the engine answers the checks of the
/// source, the pause session holds the pause and answers <c>held</c> once the lock is released, and the temporary database
/// is attached, detached and dropped in <see cref="FakeEngineConnector.Databases"/>.
/// </summary>
internal sealed partial class SnapshotWorld
{
    public const string Branch = "dev1";

    public SnapshotWorld(bool withBranch = true)
    {
        World = new BranchWorld();
        if (withBranch)
        {
            World.AddBranch(Branch);
        }

        var connector = Connector;
        connector.RowsHandler = Rows;
        connector.QueryHandler = sql => sql == PauseTriggers.Sql ? [.. ServerTriggers.Select(t => new object?[] { t })] : [];

        var scalar = connector.ParameterizedScalarHandler!;
        connector.ParameterizedScalarHandler = (sql, parameters) =>
            sql == BranchPause.HoldsSql ? 1 :
            sql.Contains("recovery_model_desc", StringComparison.Ordinal) ? "FULL" :
            sql == "SELECT DB_ID(@n)" ? connector.Databases.ContainsKey((string)parameters["n"]!) ? 8 : null :
            sql == BranchPause.OwnerSql ? null : scalar(sql, parameters);

        connector.ParameterizedExecuteHandler = (sql, parameters) =>
        {
            World.Timeline.Add("sql: " + sql);
            OnStatement?.Invoke(sql);
            var attach = Attach().Match(sql);
            if (attach.Success)
            {
                connector.Databases[attach.Groups["n"].Value] = AttachedFiles?.Invoke(Named(sql)) ?? Named(sql);
            }
            else if (sql.Contains("sp_detach_db", StringComparison.Ordinal))
            {
                connector.Databases.Remove((string)parameters["n"]!);
            }
        };

        HookCopy();

        var reply = new TaskCompletionSource<string?>();
        connector.PauseBatch = _ =>
        {
            World.Timeline.Add("pause");
            reply = new TaskCompletionSource<string?>();
            OnPause?.Invoke();
            return reply.Task;
        };
        connector.OnReleaseLock = resource =>
        {
            World.Timeline.Add("release: " + resource);
            if (resource.StartsWith("sqlbranch:pause:", StringComparison.Ordinal))
            {
                reply.TrySetResult(Answer);
            }
        };
    }

    public BranchWorld World { get; }

    public FakeEngineConnector Connector => World.World.Connector;

    public List<string> Timeline => World.Timeline;

    /// <summary>What the batch of the pause answers after the release.</summary>
    public string? Answer { get; set; } = "sqlbranch pause held";

    /// <summary>What the checks read of the branch; a test changes these, also in the middle of a snapshot.</summary>
    public int DatabaseId { get; set; } = 7;

    public DateTime CreateDate { get; set; } = new(2026, 12, 1, 9, 0, 0);

    public string State { get; set; } = "ONLINE";

    public string UserAccess { get; set; } = "MULTI_USER";

    public bool ReadOnly { get; set; }

    public int EncryptionKeys { get; set; }

    public bool DatabaseMissing { get; set; }

    public List<FakeFile> Files { get; } =
    [
        new(1, "ROWS", "Shop", "/pool/branches/dev1/data/Shop.mdf", 8L << 20),
        new(2, "LOG", "Shop_log", "/pool/branches/dev1/data/Shop_log.ldf", 524_288),
    ];

    public List<(int Id, string Name, string Type)> Filegroups { get; } = [(1, "PRIMARY", "FG")];

    public List<string> ServerTriggers { get; } = [];

    public List<string> Notifications { get; } = [];

    public Action? OnPause { get; set; }

    public Action<string>? OnStatement { get; set; }

    /// <summary>Replaces the files the temporary database reports after its attach, from the files the attach named.</summary>
    public Func<List<string>, List<string>>? AttachedFiles { get; set; }

    public List<string> ProgressLines { get; } = [];

    public bool Ran(string marker) => World.Ran(marker);

    public int IndexOf(string marker) => World.IndexOf(marker);

    partial void HookCopy();

    private static List<string> Named(string sql) => [.. FileName().Matches(sql).Select(m => m.Groups["f"].Value.Replace("''", "'", StringComparison.Ordinal))];

    private IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(string sql, IReadOnlyDictionary<string, object?> parameters)
    {
        static IReadOnlyDictionary<string, object?> Row(params (string Name, object? Value)[] values) =>
            values.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);

        if (sql == SnapshotSource.DatabaseSql)
        {
            return DatabaseMissing ? [] :
            [
                Row(("database_id", DatabaseId), ("create_date", CreateDate), ("state_desc", State), ("user_access_desc", UserAccess),
                    ("is_read_only", ReadOnly), ("encryption_keys", EncryptionKeys)),
            ];
        }

        if (sql == SnapshotSource.FilesSql)
        {
            return [.. Files.Select(f => Row(("file_id", f.Id), ("type_desc", f.Type), ("name", f.Name), ("physical_name", f.Path), ("bytes", f.Bytes)))];
        }

        if (sql.Contains("sys.filegroups", StringComparison.Ordinal))
        {
            return [.. Filegroups.Select(g => Row(("data_space_id", g.Id), ("name", g.Name), ("type", g.Type)))];
        }

        if (sql == PauseTriggers.NotificationsSql)
        {
            return [.. Notifications.Select(n => Row(("name", n)))];
        }

        // The files of the temporary database, as the build reads them.
        if (sql.StartsWith("SELECT name, physical_name, type_desc", StringComparison.Ordinal) &&
            Connector.Databases.TryGetValue((string)parameters["n"]!, out var files))
        {
            return [.. files.Select(f => Row(("name", f.EndsWith(".ldf", StringComparison.Ordinal) ? "Shop_log" : "Shop"), ("physical_name", f),
                ("type_desc", f.EndsWith(".ldf", StringComparison.Ordinal) ? "LOG" : "ROWS"), ("bytes", 1L << 20)))];
        }

        return [];
    }

    [GeneratedRegex(@"^CREATE DATABASE \[(?<n>[^\]]+)\] ON ")]
    private static partial Regex Attach();

    [GeneratedRegex(@"FILENAME = N'(?<f>(?:[^']|'')*)'")]
    private static partial Regex FileName();
}
