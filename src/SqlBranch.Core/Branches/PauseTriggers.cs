using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;

namespace SqlBranch.Core.Branches;

/// <summary>
/// A server trigger for <c>ALTER_DATABASE</c> runs inside the statement that pauses a database, while it is already
/// paused, so it can block the pause (design D2). Event notifications run later and outside the statement.
/// </summary>
internal static class PauseTriggers
{
    /// <summary><c>sys.server_trigger_events</c> lists the single events of an event group, so groups are found too.</summary>
    internal const string Sql =
        "SELECT t.name FROM sys.server_triggers t JOIN sys.server_trigger_events e ON e.object_id = t.object_id " +
        "WHERE t.is_disabled = 0 AND e.type_desc = N'ALTER_DATABASE' ORDER BY t.name;";

    internal static async Task RefuseAsync(IEngineSession session, CancellationToken cancellationToken)
    {
        var names = (await session.QueryAsync(Sql, cancellationToken).ConfigureAwait(false)).Select(row => (string)row[0]!).ToList();
        if (names.Count > 0)
        {
            throw new SqlBranchException(ErrorCodes.UnsupportedFeature,
                $"The engine has an enabled server trigger on ALTER DATABASE: {string.Join(", ", names)}. It would run while writes are " +
                "paused and can block them. Disable or drop it, then run the command again.");
        }
    }
}
