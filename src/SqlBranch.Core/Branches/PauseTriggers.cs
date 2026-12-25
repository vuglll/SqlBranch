using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;

namespace SqlBranch.Core.Branches;

/// <summary>
/// A server trigger for <c>ALTER_DATABASE</c> runs inside the statement that pauses a database, while it is already
/// paused. Sending a notification to a queue in the paused branch can also block the statement (design D2).
/// </summary>
internal static class PauseTriggers
{
    /// <summary><c>sys.server_trigger_events</c> lists the single events of an event group, so groups are found too.</summary>
    internal const string Sql =
        "SELECT t.name FROM sys.server_triggers t JOIN sys.server_trigger_events e ON e.object_id = t.object_id " +
        "WHERE t.is_disabled = 0 AND e.type_desc = N'ALTER_DATABASE' ORDER BY t.name;";

    // Copies of one image can share their broker's id. Only one of them can have the broker on, and that one gets the
    // messages; a database with the broker off is not held back, even when it has the queue (measured on 2022 and 2025).
    internal const string NotificationsSql =
        "SELECT n.name FROM sys.server_event_notifications n JOIN sys.server_events e ON e.object_id = n.object_id " +
        "JOIN sys.databases d ON TRY_CONVERT(uniqueidentifier, n.broker_instance) = d.service_broker_guid " +
        "WHERE d.name = @database AND d.is_broker_enabled = 1 AND e.type_desc = N'ALTER_DATABASE' ORDER BY n.name;";

    internal static async Task RefuseAsync(IEngineSession session, string database, CancellationToken cancellationToken)
    {
        var names = (await session.QueryAsync(Sql, cancellationToken).ConfigureAwait(false)).Select(row => (string)row[0]!).ToList();
        if (names.Count > 0)
        {
            throw new SqlBranchException(ErrorCodes.UnsupportedFeature,
                $"The engine has an enabled server trigger on ALTER DATABASE: {string.Join(", ", names)}. It would run while writes are " +
                "paused and can block them. Disable or drop it, then run the command again.");
        }

        var notifications = await session.QueryRowsAsync(NotificationsSql,
            new Dictionary<string, object?> { ["database"] = database }, cancellationToken).ConfigureAwait(false);
        if (notifications.Count > 0)
        {
            throw new SqlBranchException(ErrorCodes.UnsupportedFeature,
                $"The engine has a server event notification on ALTER DATABASE: {string.Join(", ", notifications.Select(row => row["name"]))}. " +
                $"It sends to a queue in branch {database} while writes are paused and can block them. Drop it, or create it again with its queue in another database, then run the command again.");
        }
    }
}
