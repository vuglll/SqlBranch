using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Branches;

public class PauseTriggersTests
{
    private static async Task<IEngineSession> SessionAsync(FakeEngineConnector engine) =>
        await engine.ConnectAsync(EngineEndpoint.Loopback(14330), "pw", CancellationToken.None);

    [Fact]
    public async Task An_enabled_server_trigger_is_refused_by_name()
    {
        var engine = new FakeEngineConnector { SaPassword = "pw", QueryHandler = _ => [["audit_ddl"]] };

        var error = await Assert.ThrowsAsync<SqlBranchException>(
            async () => await PauseTriggers.RefuseAsync(await SessionAsync(engine), "dev1", CancellationToken.None));

        Assert.Equal(ErrorCodes.UnsupportedFeature, error.Code);
        Assert.Contains("audit_ddl", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_such_a_trigger_nothing_is_refused()
    {
        var engine = new FakeEngineConnector { SaPassword = "pw", QueryHandler = _ => [] };

        await PauseTriggers.RefuseAsync(await SessionAsync(engine), "dev1", CancellationToken.None);

        Assert.Equal([PauseTriggers.Sql, PauseTriggers.NotificationsSql], engine.Statements);
    }

    [Fact]
    public async Task An_event_notification_with_its_queue_in_the_branch_is_refused_by_name()
    {
        var engine = new FakeEngineConnector
        {
            SaPassword = "pw",
            QueryHandler = _ => [],
            RowsHandler = (_, parameters) =>
            {
                Assert.Equal("dev1", parameters["database"]);
                return [new Dictionary<string, object?> { ["name"] = "audit_events" }];
            },
        };

        var error = await Assert.ThrowsAsync<SqlBranchException>(
            async () => await PauseTriggers.RefuseAsync(await SessionAsync(engine), "dev1", CancellationToken.None));

        Assert.Equal(ErrorCodes.UnsupportedFeature, error.Code);
        Assert.Contains("audit_events", error.Message, StringComparison.Ordinal);
        Assert.Contains("queue in branch dev1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_enabled_triggers_for_alter_database_are_asked_for()
    {
        Assert.Contains("sys.server_triggers", PauseTriggers.Sql, StringComparison.Ordinal);
        Assert.Contains("is_disabled = 0", PauseTriggers.Sql, StringComparison.Ordinal);
        Assert.Contains("e.type_desc = N'ALTER_DATABASE'", PauseTriggers.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Notifications_are_asked_for_by_event_and_by_the_broker_of_their_queue()
    {
        Assert.Contains("sys.server_events e ON e.object_id = n.object_id", PauseTriggers.NotificationsSql, StringComparison.Ordinal);
        Assert.Contains("TRY_CONVERT(uniqueidentifier, n.broker_instance) = d.service_broker_guid", PauseTriggers.NotificationsSql, StringComparison.Ordinal);
        Assert.Contains("d.name = @database AND d.is_broker_enabled = 1 AND e.type_desc = N'ALTER_DATABASE'", PauseTriggers.NotificationsSql, StringComparison.Ordinal);
    }
}
