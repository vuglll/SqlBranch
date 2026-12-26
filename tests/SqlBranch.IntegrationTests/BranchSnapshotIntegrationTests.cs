using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlBranch.Core;
using SqlBranch.Core.Images;
using SqlBranch.Core.Images.Archive;
using SqlBranch.Core.Output;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class BranchSnapshot2022IntegrationTests(SnapshotFixture2022 fixture, ITestOutputHelper output)
    : BranchSnapshotIntegrationTests(fixture, output), IClassFixture<SnapshotFixture2022>;

[Trait("Category", "Integration")]
public sealed class BranchSnapshot2025IntegrationTests(SnapshotFixture2025 fixture, ITestOutputHelper output)
    : BranchSnapshotIntegrationTests(fixture, output), IClassFixture<SnapshotFixture2025>;

/// <summary>
/// <c>branch snapshot</c> on a real engine (task 2.6). The pool is thin, or copy with <c>SQLBRANCH_IT_POOL_BACKEND=plain</c>;
/// every test runs in both unless it says otherwise.
/// </summary>
public abstract class BranchSnapshotIntegrationTests(SnapshotFixture fixture, ITestOutputHelper output) : IAsyncLifetime, IAsyncDisposable
{
    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        await _kit.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static readonly string Mode = EngineWorld.PlainRequested ? "copy" : "thin";

    private readonly SnapshotKit _kit = new(fixture, output);

    private EngineWorld World => _kit.World;

    private static string DataFolder(string branch) => $"/pool/branches/{branch}/data";

    [IntegrationFact]
    public async Task A_saved_state_is_branched_from_and_does_not_follow_the_source()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync(dev, "CREATE TABLE dbo.extra (id int NOT NULL)", "INSERT dbo.extra VALUES (1), (2), (3)");
        var image = kit.NewImage();

        var json = kit.SnapshotOk(dev, image);

        Assert.Equal(Mode, json.GetProperty("cloneMode").GetString());
        Assert.Equal("branch", json.GetProperty("sourceType").GetString());
        Assert.Equal(dev, json.GetProperty("sourceDatabase").GetString());
        Assert.Equal("disabled", json.GetProperty("serviceBroker").GetString());
        Assert.True(json.GetProperty("logRebuilt").GetBoolean());
        Assert.True(kit.Listed(image));
        kit.Kit.AssertStatusIsClean();
        await kit.SqlAsync(dev, "DELETE dbo.extra");
        var copy = await kit.BranchAsync(image);
        Assert.Equal(3, await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.extra"));
        Assert.Equal(100, await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.Item"));
        Assert.Equal(0, await kit.CountAsync("master", $"SELECT CAST(is_broker_enabled AS int) FROM sys.databases WHERE name = N'{copy}'"));
        await kit.CheckDbAsync(copy);
        await kit.AssertUsableAsync(dev);
    }

    [IntegrationFact]
    public async Task Service_Broker_and_trustworthy_stay_on_in_the_source_and_are_off_in_the_copy()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync("master",
            $"ALTER DATABASE [{dev}] SET ENABLE_BROKER",
            $"ALTER DATABASE [{dev}] SET TRUSTWORTHY ON");
        var image = kit.NewImage();

        kit.SnapshotOk(dev, image);

        var copy = await kit.BranchAsync(image);
        var manifest = ImageManifest.FromJson(await kit.Kit.InPoolAsync($"cat /pool/images/{image}/manifest.json"));
        Assert.Equal("disabled", manifest.ServiceBroker);
        Assert.Equal(0, await kit.CountAsync("master", $"SELECT CAST(is_broker_enabled AS int) FROM sys.databases WHERE name = N'{copy}'"));
        Assert.Equal(0, await kit.CountAsync("master", $"SELECT CAST(is_trustworthy_on AS int) FROM sys.databases WHERE name = N'{copy}'"));
        Assert.Equal(1, await kit.CountAsync("master", $"SELECT CAST(is_broker_enabled AS int) FROM sys.databases WHERE name = N'{dev}'"));
        Assert.Equal(1, await kit.CountAsync("master", $"SELECT CAST(is_trustworthy_on AS int) FROM sys.databases WHERE name = N'{dev}'"));
    }

    [IntegrationFact]
    public async Task A_snapshot_holds_the_durable_commit_and_not_the_open_transaction()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync(dev, "CREATE TABLE dbo.t (id int NOT NULL PRIMARY KEY)", "INSERT dbo.t VALUES (6)");
        await using var open = await kit.Kit.ConnectAsync(dev);
        await BranchKit.ExecuteAsync(open, "BEGIN TRAN; INSERT dbo.t VALUES (7)");
        var image = kit.NewImage();

        kit.SnapshotOk(dev, image);

        var copy = await kit.BranchAsync(image);
        Assert.Equal("6", await kit.TextAsync(copy, "SELECT STRING_AGG(id, ',') WITHIN GROUP (ORDER BY id) FROM dbo.t"));
        await BranchKit.ExecuteAsync(open, "COMMIT");
        Assert.Equal("6,7", await kit.TextAsync(dev, "SELECT STRING_AGG(id, ',') WITHIN GROUP (ORDER BY id) FROM dbo.t"));
        await kit.CheckDbAsync(copy);
    }

    [IntegrationFact]
    public async Task Writers_go_on_without_an_error_and_the_snapshot_holds_one_moment()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync("master",
            $"ALTER DATABASE [{dev}] ADD FILEGROUP second",
            $"ALTER DATABASE [{dev}] ADD FILE (NAME = N'second', FILENAME = N'{DataFolder(dev)}/second.ndf') TO FILEGROUP second");
        await kit.SqlAsync(dev,
            "CREATE TABLE dbo.pair1 (id int NOT NULL PRIMARY KEY)",
            "CREATE TABLE dbo.pair2 (id int NOT NULL PRIMARY KEY) ON second");
        var next = 0;
        using var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var connection = await kit.Kit.ConnectAsync(dev);
            while (!stop.IsCancellationRequested)
            {
                await using var command = new SqlCommand(
                    "SET XACT_ABORT ON; BEGIN TRAN; INSERT dbo.pair1 VALUES (@id); INSERT dbo.pair2 VALUES (@id); COMMIT", connection) { CommandTimeout = 0 };
                command.Parameters.AddWithValue("@id", Interlocked.Increment(ref next));
                await command.ExecuteNonQueryAsync();
            }
        })).ToArray();
        var image = kit.NewImage();
        try
        {
            await UntilAsync(() => Task.FromResult(Volatile.Read(ref next) > 200));

            await Task.Run(() => kit.SnapshotOk(dev, image));

            var after = Volatile.Read(ref next);
            await UntilAsync(() => Task.FromResult(Volatile.Read(ref next) > after + 200));
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromMinutes(2));
        var copy = await kit.BranchAsync(image);
        Assert.Equal(0, await kit.CountAsync(copy,
            "SELECT COUNT(*) FROM dbo.pair1 AS a FULL JOIN dbo.pair2 AS b ON a.id = b.id WHERE a.id IS NULL OR b.id IS NULL"));
        var held = await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.pair1");
        output.WriteLine($"The snapshot holds {held} pairs of {next}.");
        Assert.InRange(held, 1, next);
        await kit.CheckDbAsync(copy);
    }

    [IntegrationFact]
    public async Task A_large_open_transaction_is_left_out_and_can_still_commit()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync(dev, "CREATE TABLE dbo.big (pad char(8000) NOT NULL)");
        await using var open = await kit.Kit.ConnectAsync(dev);
        await BranchKit.ExecuteAsync(open,
            "BEGIN TRAN; INSERT dbo.big SELECT TOP (40000) 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b");
        var log = await BranchKit.CountAsync(open, "SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage");
        Assert.True(log >= 300_000_000, $"The open transaction wrote {log} bytes of log.");
        var image = kit.NewImage();

        kit.SnapshotOk(dev, image);

        var copy = await kit.BranchAsync(image);
        Assert.Equal(0, await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.big"));
        await kit.CheckDbAsync(copy);
        await BranchKit.ExecuteAsync(open, "COMMIT");
        Assert.Equal(40000, await kit.CountAsync(dev, "SELECT COUNT(*) FROM dbo.big"));
    }

    [IntegrationFact]
    public async Task A_snapshot_is_no_backup_of_the_branch()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        var full = $"/var/opt/mssql/data/{dev}-full.bak";
        var difference = $"/var/opt/mssql/data/{dev}-diff.bak";
        var restored = dev + "-restored";
        await kit.SqlAsync("master", $"ALTER DATABASE [{dev}] SET RECOVERY FULL", $"BACKUP DATABASE [{dev}] TO DISK = N'{full}' WITH INIT");
        var backups = $"SELECT COUNT(*) FROM msdb.dbo.backupset WHERE database_name = N'{dev}'";
        var before = await kit.CountAsync("master", backups);

        kit.SnapshotOk(dev, kit.NewImage());

        Assert.Equal(before, await kit.CountAsync("master", backups));
        Assert.Equal("FULL", await kit.TextAsync("master", $"SELECT recovery_model_desc FROM sys.databases WHERE name = N'{dev}'"));
        await kit.SqlAsync(dev, "INSERT dbo.Item (Id, Name) VALUES (101, N'after')");
        await kit.SqlAsync("master", $"BACKUP DATABASE [{dev}] TO DISK = N'{difference}' WITH INIT, DIFFERENTIAL");
        var data = await kit.TextAsync(dev, "SELECT name FROM sys.database_files WHERE type_desc = 'ROWS'");
        var logName = await kit.TextAsync(dev, "SELECT name FROM sys.database_files WHERE type_desc = 'LOG'");
        try
        {
            await kit.SqlAsync("master",
                $"RESTORE DATABASE [{restored}] FROM DISK = N'{full}' WITH NORECOVERY, MOVE N'{data}' TO N'/var/opt/mssql/data/{restored}.mdf', MOVE N'{logName}' TO N'/var/opt/mssql/data/{restored}.ldf'",
                $"RESTORE DATABASE [{restored}] FROM DISK = N'{difference}'");
            Assert.Equal(101, await kit.CountAsync(restored, "SELECT COUNT(*) FROM dbo.Item"));
        }
        finally
        {
            await kit.SqlAsync("master", $"IF DB_ID(N'{restored}') IS NOT NULL DROP DATABASE [{restored}]");
            await kit.Kit.InPoolAsync($"rm -f '{full}' '{difference}'");
        }
    }

    [IntegrationThinFact]
    public async Task Reads_go_on_during_the_pause_except_of_a_row_a_waiting_write_has_locked()
    {
        if (Mode != "copy")
        {
            throw new SkipTestException("The scenario is for copy mode (SQLBRANCH_IT_POOL_BACKEND=plain).");
        }

        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync("master", $"ALTER DATABASE [{dev}] SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE");
        await kit.SqlAsync(dev, "CREATE TABLE dbo.t (id int NOT NULL PRIMARY KEY, v int NOT NULL)", "INSERT dbo.t VALUES (5, 0), (6, 0)");
        await using var writer = await kit.Kit.ConnectAsync(dev);
        await using var other = await kit.Kit.ConnectAsync(dev);
        await using var same = await kit.Kit.ConnectAsync(dev);
        // A read that first has to create or update statistics writes, and would wait like any write.
        await kit.SqlAsync(dev, "UPDATE STATISTICS dbo.t WITH FULLSCAN");
        Assert.Equal(0, await BranchKit.CountAsync(other, "SELECT v FROM dbo.t WHERE id = 6"));
        Assert.Equal(0, await BranchKit.CountAsync(same, "SELECT v FROM dbo.t WHERE id = 5"));
        var image = kit.NewImage();
        var gate = $"/tmp/gate-{image}";
        using var client = World.StartCli(
            new Dictionary<string, string> { ["SQLBRANCH_HARNESS_COPY_GATE"] = gate }, "branch", "snapshot", dev, "--as", image, "--format", "json");
        Task write;
        Task<long> blocked;
        try
        {
            await UntilFileAsync(kit, gate + ".ready", client);
            write = BranchKit.ExecuteAsync(writer, "UPDATE dbo.t SET v = 1 WHERE id = 5");
            // Only the writer's lock counts: SQL Server's ghost cleanup can wait for the pause too and holds row locks of its own.
            var locks = $"SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID(N'{dev}') AND request_session_id = {writer.ServerProcessId} " +
                "AND resource_type IN ('KEY', 'RID') AND request_mode = 'X'";
            await UntilAsync(async () => await kit.CountAsync("master", locks) == 1);

            Assert.Equal(0, await BranchKit.CountAsync(other, "SELECT v FROM dbo.t WHERE id = 6").WaitAsync(TimeSpan.FromSeconds(10)));
            blocked = BranchKit.CountAsync(same, "SELECT v FROM dbo.t WHERE id = 5");
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(write.IsCompleted, "The write waits while the branch is paused.");
            Assert.False(blocked.IsCompleted, "The read of the locked row waits for the write.");
        }
        finally
        {
            await kit.Kit.InPoolAsync($"touch '{gate}'");
        }

        var ended = await client.WaitAsync(TimeSpan.FromMinutes(5));
        output.WriteLine(ended.Out + ended.Err);
        Assert.Equal(0, ended.Exit);
        await write.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await blocked.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [IntegrationFact]
    public async Task A_large_log_in_full_recovery_is_sealed_small_and_the_model_is_kept()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync("master", $"ALTER DATABASE [{dev}] SET RECOVERY FULL");
        var logName = await kit.TextAsync(dev, "SELECT name FROM sys.database_files WHERE type_desc = 'LOG'");
        await kit.SqlAsync("master", $"ALTER DATABASE [{dev}] MODIFY FILE (NAME = N'{logName}', SIZE = 256MB)");
        var image = kit.NewImage();

        var json = kit.SnapshotOk(dev, image);

        Assert.Equal("FULL", json.GetProperty("originalRecoveryModel").GetString());
        Assert.Equal("FULL", json.GetProperty("sealedRecoveryModel").GetString());
        Assert.Equal(256L << 20, json.GetProperty("originalLogSizeBytes").GetInt64());
        var size = long.Parse(await kit.Kit.InPoolAsync($"stat -c %s /pool/images/{image}/data/*.ldf"), CultureInfo.InvariantCulture);
        output.WriteLine($"The log of the image has {size} bytes.");
        Assert.True(size < 8 << 20);
        var copy = await kit.BranchAsync(image);
        Assert.Equal("FULL", await kit.TextAsync("master", $"SELECT recovery_model_desc FROM sys.databases WHERE name = N'{copy}'"));
        Assert.Equal("FULL", await kit.TextAsync("master", $"SELECT recovery_model_desc FROM sys.databases WHERE name = N'{dev}'"));
    }

    [IntegrationFact]
    public async Task Users_travel_with_the_image_and_logins_do_not()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        var login = SnapshotKit.Name("app");
        var image = kit.NewImage();
        var imported = kit.NewImage();
        var archive = Path.Combine(fixture.ClientFolder, image + ".sbimg");
        await kit.SqlAsync("master", $"CREATE LOGIN [{login}] WITH PASSWORD = N'Aa1!{Guid.NewGuid():N}'");
        try
        {
            await kit.SqlAsync(dev, $"CREATE USER [app] FOR LOGIN [{login}]", "GRANT SELECT ON dbo.Item TO [app]");
            const string user = "SELECT CONVERT(nvarchar(200), sid, 1) FROM sys.database_principals WHERE name = N'app'";
            const string grant = "SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = USER_ID(N'app') AND permission_name = N'SELECT'";
            var sid = await kit.TextAsync(dev, user);

            kit.SnapshotOk(dev, image);

            var copy = await kit.BranchAsync(image);
            Assert.Equal(sid, await kit.TextAsync(copy, user));
            Assert.Equal(1, await kit.CountAsync(copy, grant));
            var export = World.RunCli("image", "export", image, "--to", archive, "--format", "json");
            Assert.True(export.Exit == 0, export.Out + export.Err);
            await kit.SqlAsync("master", $"DROP LOGIN [{login}]");
            var import = World.RunCli("image", "import", archive, "--as", imported, "--format", "json");
            Assert.True(import.Exit == 0, import.Out + import.Err);
            await kit.BranchAsync(imported);
            Assert.Equal(0, await kit.CountAsync("master", $"SELECT COUNT(*) FROM sys.server_principals WHERE name = N'{login}'"));
        }
        finally
        {
            await kit.SqlAsync("master", $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]");
            File.Delete(archive);
        }
    }

    [IntegrationFact]
    public async Task A_snapshot_can_be_branched_from_and_imported_after_its_parent_is_removed()
    {
        var kit = _kit;
        var shop = kit.NewImage();
        var image = kit.NewImage();
        var archive = Path.Combine(fixture.ClientFolder, image + ".sbimg");
        var reexport = Path.Combine(fixture.ClientFolder, image + "-again.sbimg");
        var script = Path.Combine(fixture.ClientFolder, shop + "-mask.sql");
        var backup = await fixture.MakeBackupAsync(shop);
        try
        {
            await File.WriteAllTextAsync(script, "UPDATE dbo.Item SET Name = N'masked';");
            var built = Run("image", "build", shop, "--from-bak", backup, "--post-script", script).GetProperty("image");
            Assert.Single(built.GetProperty("postScripts").EnumerateArray());
            var version = built.GetProperty("version").GetString();
            if (EngineWorld.RequestedPoolFormat == 2)
            {
                Assert.NotNull(version);
                Assert.StartsWith(shop + "@", version, StringComparison.Ordinal);
            }
            else
            {
                Assert.Null(version);
            }

            var dev = await kit.BranchAsync(shop);
            await kit.SqlAsync(dev, "INSERT dbo.Item (Id, Name) VALUES (101, N'branch row')");
            var snapshot = kit.SnapshotOk(dev, image);
            Assert.Equal("branch", snapshot.GetProperty("sourceType").GetString());
            Assert.Equal(dev, snapshot.GetProperty("sourceDatabase").GetString());
            Assert.Equal(JsonValueKind.Null, snapshot.GetProperty("backupFile").ValueKind);
            Assert.Empty(snapshot.GetProperty("postScripts").EnumerateArray());
            var parent = snapshot.GetProperty("parent");
            Assert.Equal(dev, parent.GetProperty("branch").GetString());
            Assert.Equal(shop, parent.GetProperty("image").GetString());
            Assert.Equal(version, parent.GetProperty("imageVersion").GetString());
            var expected = new ImageParent(dev, shop, version);
            AssertListedParent(parent);

            Run("image", "export", image, "--to", archive);
            Assert.Equal(expected, await ReadParentAsync(archive));
            Run("branch", "rm", dev);
            Run("image", "rm", shop);
            Assert.False(kit.Listed(shop));
            var beforeImport = await kit.BranchAsync(image);
            Run("branch", "rm", beforeImport);
            Run("image", "rm", image);
            Assert.False(kit.Listed(image));

            var imported = Run("image", "import", archive).GetProperty("image");
            Assert.True(JsonElement.DeepEquals(parent, imported.GetProperty("parent")));
            AssertListedParent(parent);
            var copy = await kit.BranchAsync(image);
            Assert.Equal(100, await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.Item WHERE Name = N'masked'"));
            Assert.Equal("branch row", await kit.TextAsync(copy, "SELECT Name FROM dbo.Item WHERE Id = 101"));
            Run("image", "export", image, "--to", reexport);
            Assert.Equal(expected, await ReadParentAsync(reexport));
        }
        finally
        {
            File.Delete(archive);
            File.Delete(reexport);
            File.Delete(script);
            File.Delete(backup);
        }

        JsonElement Run(params string[] args)
        {
            var result = World.RunCli([.. args, "--format", "json"]);
            Assert.True(result.Exit == 0, result.Out + result.Err);
            return BranchKit.Parse(result.Out);
        }

        void AssertListedParent(JsonElement expected)
        {
            var listed = Assert.Single(Run("image", "list").GetProperty("images").EnumerateArray(),
                entry => entry.GetProperty("name").GetString() == image);
            Assert.True(JsonElement.DeepEquals(expected, listed.GetProperty("parent")));
        }

        static async Task<ImageParent?> ReadParentAsync(string path)
        {
            await using var input = File.OpenRead(path);
            await using var reader = await ImageArchiveReader.OpenAsync(input, CancellationToken.None);
            return reader.Head.Manifest.Parent;
        }
    }

    [IntegrationFact]
    public async Task The_copied_database_trigger_does_not_fire()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        var table = SnapshotKit.Name("fired");
        var server = SnapshotKit.Name("trg");
        await kit.SqlAsync(dev,
            "CREATE TABLE dbo.audit (at datetime2 NOT NULL DEFAULT SYSUTCDATETIME())",
            "CREATE TRIGGER audit_database ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS AS INSERT dbo.audit DEFAULT VALUES");
        await kit.SqlAsync("master",
            $"CREATE TABLE dbo.{table} (at datetime2 NOT NULL DEFAULT SYSUTCDATETIME())",
            $"CREATE TRIGGER {server} ON ALL SERVER FOR CREATE_DATABASE AS INSERT master.dbo.{table} DEFAULT VALUES");
        try
        {
            var before = await kit.CountAsync(dev, "SELECT COUNT(*) FROM dbo.audit");
            var image = kit.NewImage();

            var json = kit.SnapshotOk(dev, image);

            Assert.Equal(["audit_database"], json.GetProperty("ddlTriggers").EnumerateArray().Select(t => t.GetString()));
            Assert.Equal(before, await kit.CountAsync(dev, "SELECT COUNT(*) FROM dbo.audit"));
            output.WriteLine($"The server trigger fired {await kit.CountAsync("master", $"SELECT COUNT(*) FROM dbo.{table}")} times.");
            await kit.SqlAsync("master", $"DISABLE TRIGGER {server} ON ALL SERVER");
            var copy = await kit.BranchAsync(image);
            Assert.Equal(before, await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.audit"));
        }
        finally
        {
            await kit.SqlAsync("master", $"DROP TRIGGER {server} ON ALL SERVER", $"DROP TABLE dbo.{table}");
        }
    }

    /// <summary>Also the first attach with every log named, and the log rebuild that removes both.</summary>
    [IntegrationFact]
    public async Task A_data_file_and_a_second_log_added_in_the_branch_are_in_the_image()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        await kit.SqlAsync("master",
            $"ALTER DATABASE [{dev}] ADD FILEGROUP more",
            $"ALTER DATABASE [{dev}] ADD FILE (NAME = N'more', FILENAME = N'{DataFolder(dev)}/more.ndf') TO FILEGROUP more",
            $"ALTER DATABASE [{dev}] ADD LOG FILE (NAME = N'log2', FILENAME = N'{DataFolder(dev)}/log2.ldf')");
        await kit.SqlAsync(dev, "CREATE TABLE dbo.more (id int NOT NULL) ON more", "INSERT dbo.more VALUES (1), (2)");
        var image = kit.NewImage();

        var json = kit.SnapshotOk(dev, image);

        var files = json.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("fileName").GetString()!).ToList();
        Assert.Contains("more.ndf", files);
        Assert.Single(files, f => f.EndsWith(".ldf", StringComparison.Ordinal));
        var copy = await kit.BranchAsync(image);
        Assert.Equal(2, await kit.CountAsync(copy, "SELECT COUNT(*) FROM dbo.more"));
        await kit.CheckDbAsync(copy);
        await kit.AssertUsableAsync(dev);
    }

    [IntegrationFact]
    public async Task A_data_file_added_between_the_check_and_the_pause_discards_the_snapshot()
    {
        var kit = _kit;
        var dev = await kit.BranchAsync();
        var image = kit.NewImage();

        var error = await Assert.ThrowsAsync<SqlBranchException>(() => kit.BuildAsync(dev, image, async step =>
        {
            if (step == "build-folder")
            {
                await kit.SqlAsync("master", $"ALTER DATABASE [{dev}] ADD FILE (NAME = N'late', FILENAME = N'{DataFolder(dev)}/late.ndf')");
            }
        }));

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Equal($"Branch {dev} changed while the snapshot started; run it again.", error.Message);
        Assert.False(kit.Listed(image));
        Assert.Equal($"{DataFolder(dev)}/late.ndf", await kit.Kit.InPoolAsync($"ls {DataFolder(dev)}/late.ndf"));
        await kit.AssertUsableAsync(dev);
        kit.Kit.AssertStatusIsClean();
    }

    private static async Task UntilFileAsync(SnapshotKit kit, string path, CliProcess client) =>
        await UntilAsync(async () =>
        {
            Assert.False(client.HasExited, "The command ended before its copy.");
            return await kit.Kit.InPoolAsync($"ls '{path}' 2>/dev/null") == path;
        });

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < deadline, "The awaited state did not come.");
            await Task.Delay(100);
        }
    }
}
