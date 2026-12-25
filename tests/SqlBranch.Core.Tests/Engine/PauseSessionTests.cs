using Microsoft.Data.SqlClient;
using SqlBranch.Core.Engine;

namespace SqlBranch.Core.Tests.Engine;

public class PauseSessionTests
{
    [Fact]
    public void The_pause_session_is_an_unpooled_sa_session_in_master_that_never_reconnects()
    {
        var settings = new SqlConnectionStringBuilder(SqlClientEngineConnector.PauseConnectionString(EngineEndpoint.Loopback(14330), "pw"));

        Assert.False(settings.Pooling);
        Assert.Equal(0, settings.ConnectRetryCount);
        Assert.Equal("master", settings.InitialCatalog);
        Assert.Equal("sa", settings.UserID);
    }

    [Fact]
    public void The_pause_batch_has_no_command_timeout()
    {
        using var command = SqlClientEngineConnector.PauseCommand("SELECT 1", null);

        Assert.Equal(0, command.CommandTimeout);
    }

    [Theory]
    [InlineData("sqlbranch pause held")]
    [InlineData("sqlbranch pause limit")]
    [InlineData("sqlbranch pause lost")]
    [InlineData("sqlbranch pause failed 5069 ALTER DATABASE statement failed.")]
    public void The_answer_of_the_batch_is_the_message_that_ended_the_session(string message)
    {
        Assert.Equal(message, SqlClientEngineConnector.EndingMessage(
            [(50000, 20, message), (0, 20, "A severe error occurred on the current command.")]));
    }

    [Fact]
    public void A_lost_connection_has_no_answer()
    {
        Assert.Null(SqlClientEngineConnector.EndingMessage([(10054, 20, "A transport-level error has occurred.")]));
        Assert.Null(SqlClientEngineConnector.EndingMessage([(50000, 16, "An error that leaves the session open.")]));
    }
}
