using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Branches;

public class SnapshotSourceTests
{
    private readonly SnapshotWorld _world = new();

    private async Task<SnapshotState> CheckAsync(string branch = SnapshotWorld.Branch)
    {
        await using var session = await _world.Connector.ConnectAsync(EngineEndpoint.Loopback(14330), CliWorld.StoredPassword, CancellationToken.None);
        var (state, _) = await SnapshotSource.CheckAsync(_world.World.World.Runtime, "sqlbranch-engine", session, branch, CancellationToken.None);
        return state;
    }

    private async Task RefusedAsync(ErrorCode code, string message, string branch = SnapshotWorld.Branch, bool namesBranch = true)
    {
        var error = await Assert.ThrowsAsync<SqlBranchException>(() => CheckAsync(branch));
        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        if (namesBranch)
        {
            Assert.Contains(branch, error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(0, _world.Connector.PauseSessionsOpened);
        Assert.DoesNotContain(_world.Connector.Statements, s => s.Contains("SNAPSHOT_BACKUP", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_healthy_branch_is_read()
    {
        var state = await CheckAsync();

        Assert.Equal((8L << 20) + 524_288, state.TotalBytes);
        Assert.Equal(2, state.Files.Count);
    }

    [Fact]
    public Task A_database_that_is_not_a_branch_is_not_found() => RefusedAsync(ErrorCodes.BranchNotFound, "is not a branch", "scratch");

    [Fact]
    public Task A_record_that_cannot_be_read_is_broken()
    {
        _world.World.Records[SnapshotWorld.Branch] = "not json";
        return RefusedAsync(ErrorCodes.OperationFailed, "cannot be read");
    }

    [Fact]
    public Task A_branch_marked_broken_is_refused()
    {
        _world.World.Records[SnapshotWorld.Branch] = BranchWorld.RecordJson("shop", "thin", BranchRecord.BrokenState);
        return RefusedAsync(ErrorCodes.OperationFailed, "is broken");
    }

    [Fact]
    public Task A_branch_without_a_database_is_broken()
    {
        _world.DatabaseMissing = true;
        return RefusedAsync(ErrorCodes.OperationFailed, "has no database");
    }

    [Theory]
    [InlineData("OFFLINE", "MULTI_USER", false, "OFFLINE")]
    [InlineData("SUSPECT", "MULTI_USER", false, "SUSPECT")]
    [InlineData("ONLINE", "SINGLE_USER", false, "SINGLE_USER")]
    [InlineData("ONLINE", "RESTRICTED_USER", false, "RESTRICTED_USER")]
    [InlineData("ONLINE", "MULTI_USER", true, "READ_ONLY")]
    public async Task A_branch_that_is_not_online_multi_user_and_writable_is_refused_by_name(string state, string access, bool readOnly, string named)
    {
        (_world.State, _world.UserAccess, _world.ReadOnly) = (state, access, readOnly);

        await RefusedAsync(ErrorCodes.OperationFailed, named);
        // Its files cannot be read from the database, and are not asked for.
        Assert.DoesNotContain(_world.Connector.Statements, s => s.Contains("sys.filegroups", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("15.0.4430.1|Developer Edition (64-bit)", "SQL Server 2019")]
    [InlineData("14.0.3490.10|Developer Edition (64-bit)", "14.0.3490.10")]
    public async Task An_engine_older_than_2022_is_unsupported(string version, string named)
    {
        _world.Connector.Version = version;

        var error = await Assert.ThrowsAsync<SqlBranchException>(() => CheckAsync());

        Assert.Equal(ErrorCodes.UnsupportedFeature, error.Code);
        Assert.Contains(named, error.Message, StringComparison.Ordinal);
        Assert.Contains("engineImage", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public Task A_database_encryption_key_is_unsupported()
    {
        _world.EncryptionKeys = 1;
        return RefusedAsync(ErrorCodes.UnsupportedFeature, "TDE");
    }

    [Theory]
    [InlineData("FD", "FILESTREAM")]
    [InlineData("FX", "memory-optimized")]
    public Task A_special_filegroup_is_unsupported(string type, string named)
    {
        _world.Filegroups.Add((2, "special", type));
        return RefusedAsync(ErrorCodes.UnsupportedFeature, named);
    }

    [Theory]
    [InlineData("/var/opt/mssql/data/more.ndf")]
    [InlineData("/pool/branches/dev1/data/sub/more.ndf")]
    [InlineData("/pool/branches/dev10/data/more.ndf")]
    public Task A_file_that_is_not_directly_in_the_data_folder_is_unsupported(string path)
    {
        _world.Files.Add(new FakeFile(3, "ROWS", "more", path, 8L << 20));
        return RefusedAsync(ErrorCodes.UnsupportedFeature, path);
    }

    [Fact]
    public Task A_server_trigger_on_ALTER_DATABASE_is_unsupported()
    {
        _world.ServerTriggers.Add("audit_ddl");
        // The message names the trigger, which belongs to the server and not to the branch.
        return RefusedAsync(ErrorCodes.UnsupportedFeature, "audit_ddl", namesBranch: false);
    }

    [Fact]
    public Task A_blocking_event_notification_is_unsupported()
    {
        _world.Notifications.Add("audit_events");
        return RefusedAsync(ErrorCodes.UnsupportedFeature, "audit_events");
    }

    public static TheoryData<string> Changes() => new("database_id", "create_date", "state", "user_access", "read_only", "encryption",
        "file added", "file removed", "file type", "logical name", "path", "file id", "filegroup added", "filegroup name", "filegroup type");

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Every_compared_value_counts_as_a_change(string change)
    {
        var first = await CheckAsync();
        var file = _world.Files[0];
        switch (change)
        {
            case "database_id": _world.DatabaseId++; break;
            case "create_date": _world.CreateDate = _world.CreateDate.AddSeconds(1); break;
            case "state": _world.State = "OFFLINE"; break;
            case "user_access": _world.UserAccess = "SINGLE_USER"; break;
            case "read_only": _world.ReadOnly = true; break;
            case "encryption": _world.EncryptionKeys = 1; break;
            case "file added": _world.Files.Add(new FakeFile(3, "ROWS", "late", "/pool/branches/dev1/data/late.ndf", 1)); break;
            case "file removed": _world.Files.RemoveAt(1); break;
            case "file type": _world.Files[0] = file with { Type = "LOG" }; break;
            case "logical name": _world.Files[0] = file with { Name = "Other" }; break;
            case "path": _world.Files[0] = file with { Path = "/pool/branches/dev1/data/other.mdf" }; break;
            case "file id": _world.Files[0] = file with { Id = 9 }; break;
            case "filegroup added": _world.Filegroups.Add((2, "extra", "FG")); break;
            case "filegroup name": _world.Filegroups[0] = (1, "renamed", "FG"); break;
            default: _world.Filegroups[0] = (1, "PRIMARY", "FD"); break;
        }

        Assert.False(first.SameAs((await ReadAsync())!));
    }

    [Fact]
    public async Task A_changed_size_is_not_a_change()
    {
        var first = await CheckAsync();
        _world.Files[0] = _world.Files[0] with { Bytes = 1L << 30 };

        Assert.True(first.SameAs((await ReadAsync())!));
    }

    private async Task<SnapshotState?> ReadAsync()
    {
        await using var session = await _world.Connector.ConnectAsync(EngineEndpoint.Loopback(14330), CliWorld.StoredPassword, CancellationToken.None);
        return await SnapshotSource.ReadAsync(session, SnapshotWorld.Branch, CancellationToken.None);
    }
}
