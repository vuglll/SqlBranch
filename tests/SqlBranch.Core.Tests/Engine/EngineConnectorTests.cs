using Microsoft.Data.SqlClient;
using SqlBranch.Core.Engine;

namespace SqlBranch.Core.Tests.Engine;

public sealed class EngineConnectorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_a_kept_session_disables_idle_connection_recovery(bool kept)
    {
        var settings = SqlClientEngineConnector.ConnectionSettings(EngineEndpoint.Loopback(1433), "sa", "pw", "master", kept);

        Assert.Equal(kept ? 0 : new SqlConnectionStringBuilder().ConnectRetryCount, settings.ConnectRetryCount);
    }
}
