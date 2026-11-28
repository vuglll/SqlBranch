using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Secrets;

namespace SqlBranch.Core.Images;

/// <summary>Prunes unreferenced image versions on a format-2 pool.</summary>
public sealed class ImagePruner(
    IContainerRuntime runtime, IEngineConnector connector, SecretRedactor redactor, string engineName = ContainerLabels.EngineName)
{
    /// <summary>Checks that the running engine is on a finished format-2 pool before pruning versions.</summary>
    public async Task CheckPrerequisitesAsync(FoundPool pool, int fallbackPort, CancellationToken cancellationToken)
    {
        await using var engine = await BranchEngine.OpenAsync(runtime, connector, redactor, engineName, pool, fallbackPort,
            requireFormat2: true, cancellationToken).ConfigureAwait(false);
        await engine.RequireWritableAsync(cancellationToken).ConfigureAwait(false);
    }
}
