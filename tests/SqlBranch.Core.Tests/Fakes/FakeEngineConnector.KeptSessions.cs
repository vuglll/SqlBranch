using SqlBranch.Core.Engine;

namespace SqlBranch.Core.Tests.Fakes;

internal sealed partial class FakeEngineConnector
{
    public int KeptSessions { get; private set; }

    Task<IEngineSession> IEngineConnector.ConnectKeptAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken)
    {
        KeptSessions++;
        return ConnectAsync(endpoint, password, cancellationToken);
    }
}
