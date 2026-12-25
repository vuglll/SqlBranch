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
            async () => await PauseTriggers.RefuseAsync(await SessionAsync(engine), CancellationToken.None));

        Assert.Equal(ErrorCodes.UnsupportedFeature, error.Code);
        Assert.Contains("audit_ddl", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_such_a_trigger_nothing_is_refused()
    {
        var engine = new FakeEngineConnector { SaPassword = "pw", QueryHandler = _ => [] };

        await PauseTriggers.RefuseAsync(await SessionAsync(engine), CancellationToken.None);

        Assert.Equal([PauseTriggers.Sql], engine.Statements);
    }

    [Fact]
    public void Only_enabled_triggers_for_alter_database_are_asked_for()
    {
        Assert.Contains("sys.server_triggers", PauseTriggers.Sql, StringComparison.Ordinal);
        Assert.Contains("is_disabled = 0", PauseTriggers.Sql, StringComparison.Ordinal);
        Assert.Contains("e.type_desc = N'ALTER_DATABASE'", PauseTriggers.Sql, StringComparison.Ordinal);
    }
}
