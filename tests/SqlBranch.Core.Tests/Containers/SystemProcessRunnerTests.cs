using SqlBranch.Core.Containers;
using SqlBranch.Core.Tests.Images;

namespace SqlBranch.Core.Tests.Containers;

public sealed class SystemProcessRunnerTests
{
    [UnixFact]
    public async Task A_process_that_ends_before_it_reads_its_input_reports_its_own_error()
    {
        // More than a pipe holds, so the write is still going on when the process ends.
        var input = new string('x', 4 << 20);

        var result = await new SystemProcessRunner().RunAsync("/bin/sh", ["-c", "echo 'no such container' >&2; exit 3"], null, CancellationToken.None, input);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("no such container", result.StdErr, StringComparison.Ordinal);
    }
}
