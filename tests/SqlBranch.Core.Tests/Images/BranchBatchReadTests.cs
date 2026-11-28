using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>The batched branch read on a pool that has no branch records, as the real <c>tar</c> prints it.</summary>
public sealed class BranchBatchReadTests
{
    [Fact]
    public async Task Pool_without_branches_reads_as_no_records()
    {
        // GNU tar -c with an empty -T list still writes an end-of-archive marker: 10240 zero bytes.
        var world = new CliWorld();
        world.WithEngine();
        var empty = Convert.ToBase64String(new byte[10240]);
        world.Runtime.ExecHandler = (_, _) => FakeContainerRuntime.Ok($"SQLBRANCH_BRANCHTAR|{empty}\nSQLBRANCH_BRANCHCOUNT|0\n");

        var read = await new ImageCatalog(world.Runtime).ReadBranchRecordsAsync(CancellationToken.None);

        Assert.Empty(read.Records);
        Assert.Equal(0, read.Expected);
    }

    [Fact]
    public async Task Pool_with_no_output_from_tar_reads_as_no_records()
    {
        var world = new CliWorld();
        world.WithEngine();
        world.Runtime.ExecHandler = (_, _) => FakeContainerRuntime.Ok("SQLBRANCH_BRANCHTAR|\nSQLBRANCH_BRANCHCOUNT|0\n");

        var read = await new ImageCatalog(world.Runtime).ReadBranchRecordsAsync(CancellationToken.None);

        Assert.Empty(read.Records);
        Assert.Equal(0, read.Expected);
    }
}
