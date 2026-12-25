using System.Text.Json;
using SqlBranch.Cli;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ReplaceBuildIntegrationTests(ImageEngineFixture fixture, ITestOutputHelper output) : IClassFixture<ImageEngineFixture>
{
    private static readonly DateTimeOffset First = new(2026, 12, 1, 2, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromMinutes(2);

    private EngineWorld World => fixture.World!;
    private BranchKit Branches => new(fixture, output);

    [IntegrationFact]
    public async Task Publish_a_replacement()
    {
        RequireFormat2();
        const string image = "publish";
        var oldBackup = await fixture.MakeBackupAsync("PublishOld", rows: 3);
        var newBackup = await fixture.MakeBackupAsync("PublishNew", rows: 7);
        var first = Build(image, "--from-bak", oldBackup);
        Assert.Equal("publish@20261201T020000000Z", first);
        var hashes = await Branches.ImageHashesAsync(image);
        Assert.Equal(first, await CreateAsync("publish-old", image));

        var next = Build(image, "--from-bak", newBackup, "--replace");

        Assert.Equal("publish@20261202T020000000Z", next);
        await AssertCatalogAsync(image, first, next);
        Assert.Equal(hashes, await Branches.ImageHashesAsync(image));
        Assert.Equal(next, await CreateAsync("publish-new", image));
        Assert.Equal(3, await RowsAsync("publish-old"));
        Assert.Equal(7, await RowsAsync("publish-new"));
        var rows = Json(World.RunCli("branch", "list", "--format", "json")).GetProperty("branches").EnumerateArray();
        Assert.Equal(first, rows.Single(row => row.GetProperty("name").GetString() == "publish-old").GetProperty("imageVersion").GetString());
        var old = rows.Single(row => row.GetProperty("name").GetString() == "publish-old");
        Assert.True(old.GetProperty("outdated").GetBoolean());
        Assert.False(rows.Single(row => row.GetProperty("name").GetString() == "publish-new").GetProperty("outdated").GetBoolean());
        var versions = Json(World.RunCli("image", "list", "--versions", "--format", "json")).GetProperty("versions").EnumerateArray()
            .Where(row => row.GetProperty("name").GetString() == image).ToList();
        Assert.Equal([next, first], versions.Select(row => row.GetProperty("version").GetString()));
        Assert.Equal([true, false], versions.Select(row => row.GetProperty("current").GetBoolean()));
        Assert.Equal([1, 1], versions.Select(row => row.GetProperty("branches").GetInt32()));
    }

    [IntegrationFact]
    public async Task Branch_in_use_during_masking()
    {
        RequireFormat2();
        const string image = "mask";
        const string resource = "sqlbranch-it-mask";
        const string take = $"DECLARE @result int; EXEC @result = tempdb.sys.sp_getapplock @Resource = N'{resource}', @LockMode = 'Exclusive', @LockOwner = 'Session'";
        const string check = "IF @result < 0 THROW 50000, 'Could not acquire the masking barrier.', 1;";
        const string release = $"EXEC tempdb.sys.sp_releaseapplock @Resource = N'{resource}', @LockOwner = 'Session'";
        var backup = await fixture.MakeBackupAsync("MaskSource", rows: 3);
        var first = Build(image, "--from-bak", backup);
        Assert.Equal(first, await CreateAsync("mask-old", image));
        var script = Path.Combine(fixture.ClientFolder, "mask.sql");
        await File.WriteAllTextAsync(script, $"{take}, @LockTimeout = 120000;\n{check}\n{release};\nDELETE dbo.Item WHERE Id > 1;");
        await using var control = await Branches.ConnectAsync("master");
        await using var attached = await Branches.ConnectAsync("mask-old");
        await BranchKit.ExecuteAsync(control, take + ", @LockTimeout = 0; " + check);
        var replacing = Task.Run(() => Build(image, "--from-bak", backup, "--post-script", script, "--replace"));
        string next;
        try
        {
            using var deadline = new CancellationTokenSource(BarrierTimeout);
            while (await BranchKit.CountAsync(control, $"""
                SELECT COUNT(*) FROM sys.dm_tran_locks
                WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID('tempdb')
                  AND resource_description LIKE N'%{resource}%' AND request_session_id <> @@SPID
                """) == 0)
            {
                if (replacing.IsCompleted)
                {
                    await replacing;
                    Assert.Fail("The replacement finished without waiting at the masking barrier.");
                }

                await Task.Delay(100, deadline.Token);
            }

            Assert.Equal(3, await BranchKit.CountAsync(attached, "SELECT COUNT(*) FROM dbo.Item"));
            await BranchKit.ExecuteAsync(attached, "BEGIN TRAN; INSERT dbo.Item VALUES (42, N'local'); COMMIT;");
            Assert.Equal(4, await BranchKit.CountAsync(attached, "SELECT COUNT(*) FROM dbo.Item"));
            Assert.Equal(first, await CreateAsync("mask-during", image));
            Assert.Equal(3, await RowsAsync("mask-during"));
            Assert.False(replacing.IsCompleted);
        }
        finally
        {
            await BranchKit.ExecuteAsync(control, release);
            next = await replacing.WaitAsync(BarrierTimeout);
        }

        Assert.Equal(next, await CreateAsync("mask-after", image));
        Assert.Equal(1, await RowsAsync("mask-after"));
        Assert.Equal(4, await BranchKit.CountAsync(attached, "SELECT COUNT(*) FROM dbo.Item"));
    }

    [IntegrationFact]
    public async Task Create_during_a_nightly_restore()
    {
        RequireFormat2();
        const string image = "restore";
        var oldBackup = await fixture.MakeBackupAsync("RestoreOld", rows: 3);
        var newBackup = await fixture.MakeBackupAsync("RestoreNew", rows: 7);
        var first = Build(image, "--from-bak", oldBackup);
        var barrier = new RestoreBarrier();
        var replacing = Task.Run(() => BuildWithRestoreBarrier(barrier, image, newBackup));
        try
        {
            var reached = await Task.WhenAny(barrier.Reached.Task, replacing).WaitAsync(BarrierTimeout);
            await reached;
            Assert.True(barrier.Reached.Task.IsCompleted, "The replacement finished before reaching its RESTORE command.");
            Assert.Equal(first, await CreateAsync("restore-during", image));
            var reset = Json(World.RunCli("branch", "reset", "restore-during", "--format", "json"));
            Assert.Equal(first, reset.GetProperty("branch").GetProperty("imageVersion").GetString());
            Assert.Equal(3, await RowsAsync("restore-during"));
            Assert.False(replacing.IsCompleted);
        }
        finally
        {
            barrier.Release.TrySetResult();
            await replacing.WaitAsync(BarrierTimeout);
        }

        var next = await replacing;
        Assert.Equal("restore@20261202T020000000Z", next);
        Assert.Equal(next, await CreateAsync("restore-after", image));
        Assert.Equal(7, await RowsAsync("restore-after"));
    }

    [IntegrationFact]
    public async Task Overlapping_replacements()
    {
        RequireFormat2();
        const string image = "overlap";
        var oldBackup = await fixture.MakeBackupAsync("OverlapOld", rows: 3);
        var newBackup = await fixture.MakeBackupAsync("OverlapNew", rows: 7);
        var first = Build(image, "--from-bak", oldBackup);
        var barrier = new RestoreBarrier();
        var replacing = Task.Run(() => BuildWithRestoreBarrier(barrier, image, newBackup));
        try
        {
            var reached = await Task.WhenAny(barrier.Reached.Task, replacing).WaitAsync(BarrierTimeout);
            await reached;
            Assert.True(barrier.Reached.Task.IsCompleted, "The first replacement finished before reaching its RESTORE command.");

            var second = World.RunCliAt(new FixedClock(First.AddDays(2)),
                ["image", "build", image, "--from-bak", newBackup, "--replace", "--format", "json"]);
            output.WriteLine(second.Out + second.Err);

            Assert.Equal(1, second.Exit);
            var error = BranchKit.Parse(second.Out).GetProperty("error");
            Assert.Equal("image_exists", error.GetProperty("code").GetString());
        }
        finally
        {
            barrier.Release.TrySetResult();
            await replacing.WaitAsync(BarrierTimeout);
        }

        var next = await replacing;
        await AssertCatalogAsync(image, first, next);
        var status = World.RunCli("status", "--format", "json");
        Assert.True(status.Exit == 0, status.Out + status.Err);
    }

    [IntegrationFact]
    public async Task Replacement_from_each_source()
    {
        RequireFormat2();
        var oldBackup = await fixture.MakeBackupAsync("SourcesOld", rows: 3);
        var newBackup = await fixture.MakeBackupAsync("SourcesNew", rows: 7);
        var scripts = Directory.CreateDirectory(Path.Combine(fixture.ClientFolder, "sources")).FullName;
        await File.WriteAllTextAsync(Path.Combine(scripts, "01.sql"),
            "CREATE TABLE dbo.Item (Id int NOT NULL PRIMARY KEY); INSERT dbo.Item VALUES (1), (2);");
        foreach (var (image, option, source, count) in new[]
        {
            ("source-bak", "--from-bak", newBackup, 7),
            ("source-scripts", "--from-scripts", scripts, 2),
        })
        {
            var first = Build(image, "--from-bak", oldBackup);
            var next = Build(image, option, source, "--replace");
            await AssertCatalogAsync(image, first, next);
            Assert.Equal(next, await CreateAsync(image + "-branch", image));
            Assert.Equal(count, await RowsAsync(image + "-branch"));
        }
    }

    private void RequireFormat2()
    {
        var run = World.RunCli("pool", "upgrade", "--yes");
        Assert.True(run.Exit == 0, run.Out + run.Err);
    }

    private string Build(string image, params string[] options)
    {
        var clock = new FixedClock(options.Contains("--replace", StringComparer.Ordinal) ? First.AddDays(1) : First);
        return Version(Json(World.RunCliAt(clock, ["image", "build", image, .. options, "--format", "json"])));
    }

    private async Task<string?> CreateAsync(string branch, string image) =>
        (await Branches.CreateAsync(branch, image)).GetProperty("imageVersion").GetString();

    private async Task<long> RowsAsync(string branch)
    {
        await using var connection = await Branches.ConnectAsync(branch);
        return await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item");
    }

    private async Task AssertCatalogAsync(string image, string first, string next)
    {
        // Read the on-pool catalog until the versions listing is implemented.
        var catalog = ImageCatalogFile.TryParse(await Branches.InPoolAsync($"cat {ImageCatalogFile.Path(image)}"));
        Assert.NotNull(catalog);
        Assert.Equal(next, catalog.Current);
        Assert.Equal([new(first, "."), new(next, $"versions/{next}")], catalog.Versions);
        var images = Json(World.RunCli("image", "list", "--format", "json")).GetProperty("images").EnumerateArray();
        Assert.Equal(next, images.Single(row => row.GetProperty("name").GetString() == image).GetProperty("version").GetString());
    }

    private JsonElement Json((int Exit, string Out, string Err, TimeSpan Elapsed) run)
    {
        output.WriteLine(run.Out + run.Err);
        Assert.True(run.Exit == 0, run.Out + run.Err);
        return BranchKit.Parse(run.Out);
    }

    private static string Version(JsonElement json) => json.GetProperty("image").GetProperty("version").GetString()!;

    private string BuildWithRestoreBarrier(RestoreBarrier barrier, string image, string backup)
    {
        var services = new CliServices(World.Runtime, barrier, World.Environment, Environment.CurrentDirectory,
            World.HomeDirectory, World.Paths, EngineTimings.Default, World.EngineName, PoolVolume: World.PoolVolume,
            Clock: new FixedClock(First.AddDays(1)));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = CliApp.CreateDefault(World.Redactor, services).Run(
            ["image", "build", image, "--from-bak", backup, "--replace", "--format", "json"], stdout, stderr);
        return Version(Json((exit, stdout.ToString(), stderr.ToString(), TimeSpan.Zero)));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RestoreBarrier : IEngineConnector
    {
        private readonly SqlClientEngineConnector _inner = new();

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IEngineSession> ConnectAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            new Session(await _inner.ConnectAsync(endpoint, password, cancellationToken), this);

        public Task<IEngineSession> ConnectLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
            _inner.ConnectLoginAsync(endpoint, login, password, database, cancellationToken);

        public Task<IEnginePauseSession> ConnectPauseAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            _inner.ConnectPauseAsync(endpoint, password, cancellationToken);

        private sealed class Session(IEngineSession inner, RestoreBarrier barrier) : IEngineSession
        {
            public async Task ExecuteAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
            {
                if (sql.StartsWith("RESTORE DATABASE ", StringComparison.Ordinal))
                {
                    barrier.Reached.TrySetResult();
                    await barrier.Release.Task.WaitAsync(BarrierTimeout, cancellationToken);
                }
                await inner.ExecuteAsync(sql, parameters, cancellationToken);
            }

            public Task ExecuteAsync(string sql, CancellationToken cancellationToken) =>
                inner.ExecuteAsync(sql, cancellationToken);
            public Task<object?> ScalarAsync(string sql, CancellationToken cancellationToken) =>
                inner.ScalarAsync(sql, cancellationToken);
            public Task<object?> ScalarAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
                inner.ScalarAsync(sql, parameters, cancellationToken);
            public Task<IReadOnlyList<object?[]>> QueryAsync(string sql, CancellationToken cancellationToken) =>
                inner.QueryAsync(sql, cancellationToken);
            public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryRowsAsync(
                string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
                inner.QueryRowsAsync(sql, parameters, cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
