using SqlBranch.Core.Containers;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>The staging folder of <c>image build</c> (design D1, D3) on the fake runtime.</summary>
public sealed class StagingFolderTests
{
    private const long Gib = 1L << 30;
    private const string Id = "0123456789ab";
    private const string Token = "00112233445566778899aabbccddeeff";

    private readonly FakeContainerRuntime _runtime = new();

    public StagingFolderTests() =>
        _runtime.Containers[ContainerLabels.EngineName] = new ContainerInfo(
            ContainerLabels.EngineName, "img", true, new Dictionary<string, string> { [ContainerLabels.Managed] = "true" }, []);

    [Fact]
    public async Task The_folder_is_made_as_root_owned_by_root_and_the_engines_group_with_mode_0710()
    {
        _runtime.ExecHandler = (_, _) => FakeContainerRuntime.Ok("SQLBRANCH_GROUP=10001\n");

        var owner = await StagingFolder.CreateAsync(_runtime, ContainerLabels.EngineName, CancellationToken.None);

        Assert.Equal("0:10001", owner);
        var script = Assert.Single(_runtime.RootExecs).Command[2];
        Assert.Contains("id -g mssql", script, StringComparison.Ordinal);
        Assert.Contains("mkdir -p /sqlbranch-staging && chown 0:\"$g\" /sqlbranch-staging && chmod 710 /sqlbranch-staging", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_without_a_group_or_a_failed_command_throws()
    {
        _runtime.ExecHandler = (_, _) => FakeContainerRuntime.Ok();
        await Assert.ThrowsAsync<SqlBranchException>(() => StagingFolder.CreateAsync(_runtime, ContainerLabels.EngineName, CancellationToken.None));

        _runtime.ExecHandler = (_, _) => FakeContainerRuntime.Fail(1, "no");
        await Assert.ThrowsAsync<SqlBranchException>(() => StagingFolder.CreateAsync(_runtime, ContainerLabels.EngineName, CancellationToken.None));
    }

    [Fact]
    public async Task The_listing_is_a_root_command_that_keeps_only_names_of_staged_copies()
    {
        _runtime.ExecHandler = (_, _) => FakeContainerRuntime.Ok(string.Join('\n',
            $"SQLBRANCH_STAGED|{Id}-{Token}.bak|123",
            "SQLBRANCH_STAGED|notes.txt|5",
            $"SQLBRANCH_STAGED|{Id}-{Token[..31]}.bak|5",
            $"SQLBRANCH_STAGED|{Id.ToUpperInvariant()}-{Token}.bak|5",
            $"SQLBRANCH_STAGED|{Id}-{Token}.bak|x"));

        var copies = await StagingFolder.ListAsync(_runtime, ContainerLabels.EngineName, CancellationToken.None);

        Assert.Equal(new StagedCopy($"{Id}-{Token}.bak", Id, 123), Assert.Single(copies));
        Assert.Contains("[ ! -d /sqlbranch-staging ]", Assert.Single(_runtime.RootExecs).Command[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_file_is_deleted_as_root_and_its_path_is_an_argument()
    {
        var path = StagingFolder.CopyPath(StagingFolder.Root, Id, Token);

        await StagingFolder.DeleteAsync(_runtime, ContainerLabels.EngineName, path, CancellationToken.None);

        Assert.Equal(["sh", "-c", "rm -f -- \"$1\"", "sh", $"/sqlbranch-staging/{Id}-{Token}.bak"], Assert.Single(_runtime.RootExecs).Command);
    }

    [Theory]
    [InlineData("/sqlbranch-staging/../etc/passwd")]
    [InlineData("/sqlbranch-staging/0123456789ab-00112233445566778899aabbccddeeff.bak; rm -rf /")]
    [InlineData("/sqlbranch-staging/0123456789AB-00112233445566778899aabbccddeeff.bak")]
    [InlineData("/pool/images/shop/0123456789ab-00112233445566778899aabbccddeeff.bak")]
    [InlineData("/pool/build/0123456789ab/shop.mdf")]
    public async Task A_path_that_is_not_a_staged_copy_is_refused_before_any_command(string path)
    {
        await Assert.ThrowsAsync<SqlBranchException>(() => StagingFolder.DeleteAsync(_runtime, ContainerLabels.EngineName, path, CancellationToken.None));

        Assert.Empty(_runtime.RootExecs);
    }

    [Theory]
    [InlineData("0123456789a")]
    [InlineData("0123456789ab/..")]
    [InlineData("';true;'")]
    public void A_bad_build_id_or_token_is_refused(string bad)
    {
        Assert.Throws<SqlBranchException>(() => StagingFolder.CopyPath(StagingFolder.Root, bad, Token));
        Assert.Throws<SqlBranchException>(() => StagingFolder.CopyPath(StagingFolder.Root, Id, bad));
    }

    [Fact]
    public void Tokens_are_128_random_bits_in_hex()
    {
        var first = StagingFolder.NewToken();

        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.NotEqual(first, StagingFolder.NewToken());
    }

    // Every row of the table in design D3, at the exact limit and one byte below. 15 GiB backup, 50 GiB of files.
    [Theory]
    // A managed pool shares the engine's disk, whatever df says: backup + restored + 1 GiB.
    [InlineData(true, false, true, 66 * Gib, true)]
    [InlineData(true, false, true, 66 * Gib - 1, false)]
    [InlineData(true, true, true, 66 * Gib, true)]
    // A plain pool with the same numbers as the engine's disk.
    [InlineData(false, true, true, 66 * Gib, true)]
    [InlineData(false, true, true, 66 * Gib - 1, false)]
    // Shared disk, size not known: never.
    [InlineData(true, false, false, 1000 * Gib, false)]
    [InlineData(false, true, false, 1000 * Gib, false)]
    // A separate disk: backup + 1 GiB, size known or not.
    [InlineData(false, false, true, 16 * Gib, true)]
    [InlineData(false, false, true, 16 * Gib - 1, false)]
    [InlineData(false, false, false, 16 * Gib, true)]
    [InlineData(false, false, false, 16 * Gib - 1, false)]
    public void The_place_of_the_copy(bool managed, bool sameNumbers, bool sizeKnown, long engineFree, bool engineDisk)
    {
        var engine = new Disk(2000 * Gib, engineFree);
        var pool = sameNumbers ? engine : new Disk(500 * Gib, 100 * Gib);

        Assert.Equal(engineDisk, StagingFolder.UseEngineDisk(managed, engine, pool, 15 * Gib, sizeKnown ? 50 * Gib : null));
    }

    [Theory]
    [InlineData("SQLBRANCH_DF=10 5\nSQLBRANCH_DF=20 7", true)]
    [InlineData("SQLBRANCH_DF=10 5", false)]
    [InlineData("SQLBRANCH_DF=10 5\nSQLBRANCH_DF=- -", false)]
    public async Task Both_disks_come_from_one_df_call(string output, bool ok)
    {
        _runtime.ExecHandler = (_, _) => FakeContainerRuntime.Ok(output);

        var read = () => StagingFolder.ReadDisksAsync(_runtime, ContainerLabels.EngineName, CancellationToken.None);

        if (ok)
        {
            Assert.Equal((new Disk(10, 5), new Disk(20, 7)), await read());
        }
        else
        {
            await Assert.ThrowsAsync<SqlBranchException>(read);
        }

        Assert.Single(_runtime.Calls, c => c.StartsWith("exec", StringComparison.Ordinal));
    }
}
