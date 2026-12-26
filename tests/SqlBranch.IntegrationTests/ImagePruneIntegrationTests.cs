using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SqlBranch.Cli;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// F4 tasks 8.1 to 8.3 against a real engine on a format-2 pool (<c>SQLBRANCH_IT_POOL_FORMAT=2</c> or the upgrade each test runs):
/// legacy bases, a removal during a prune, a failed latest reset, an export still reading, the files a prune must not touch, and the
/// exclusive catalog hold at 1,000 branch records.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ImagePruneIntegrationTests(ImageEngineFixture fixture, ITestOutputHelper output) : IClassFixture<ImageEngineFixture>
{
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromMinutes(2);

    private EngineWorld World => fixture.World!;

    private BranchKit Kit => new(fixture, output);

    private JsonElement Json((int Exit, string Out, string Err, TimeSpan Elapsed) run, int exit = 0)
    {
        output.WriteLine(run.Out + run.Err);
        Assert.True(run.Exit == exit, run.Out + run.Err);
        return BranchKit.Parse(run.Out);
    }

    private void RequireFormat2()
    {
        var run = World.RunCli("pool", "upgrade", "--yes");
        Assert.True(run.Exit == 0, run.Out + run.Err);
    }

    private async Task<string> BuildAsync(string image, string source, int rows, bool replace)
    {
        var backup = await fixture.MakeBackupAsync(source, rows: rows);
        string[] args = ["image", "build", image, "--from-bak", backup, .. replace ? new[] { "--replace" } : [], "--format", "json"];
        return Json(World.RunCli([.. args])).GetProperty("image").GetProperty("version").GetString()!;
    }

    private JsonElement Prune(int exit = 0, int keep = 1) =>
        Json(World.RunCli("image", "prune", "--keep", keep.ToString(CultureInfo.InvariantCulture), "--format", "json"), exit);

    /// <summary>
    /// The versions of <paramref name="image"/> a prune removed. A prune covers the whole pool, so a test looks only at its own image.
    /// </summary>
    private static string[] Removed(JsonElement prune, string image) =>
        [.. prune.GetProperty("removed").EnumerateArray().Select(e => e.GetString()!).Where(id => id.StartsWith(image + "@", StringComparison.Ordinal))];

    private static JsonElement[] SkippedOf(JsonElement prune, string image) =>
        [.. prune.GetProperty("skipped").EnumerateArray().Where(e => e.GetProperty("image").GetString() == image)];

    /// <summary>Removes the images a test made, so the next prune of the pool finds nothing of them.</summary>
    private async Task CleanAsync(params string[] images)
    {
        foreach (var image in images)
        {
            var run = World.RunCli("image", "rm", image, "--force", "--format", "json");
            if (run.Exit != 0 && !run.Out.Contains("image_not_found", StringComparison.Ordinal))
            {
                output.WriteLine($"cleanup: image rm {image} exited {run.Exit}: {run.Out}{run.Err}");
                await Kit.RemoveImageFilesAsync(image);
            }
        }
    }

    private string[] ListedVersions(string image) =>
        [.. Json(World.RunCli("image", "list", "--versions", "--format", "json")).GetProperty("versions").EnumerateArray()
            .Where(v => v.GetProperty("name").GetString() == image).Select(v => v.GetProperty("version").GetString()!)];

    private async Task<long> RowsAsync(string branch)
    {
        await using var connection = await Kit.ConnectAsync(branch);
        return await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item");
    }

    private async Task WriteAsync(string branch, string sql)
    {
        await using var connection = await Kit.ConnectAsync(branch);
        await BranchKit.ExecuteAsync(connection, sql);
    }

    [IntegrationFact]
    public async Task Legacy_branch_with_an_unknown_base()
    {
        RequireFormat2();
        const string image = "prunelegacy";
        var first = await BuildAsync(image, "PruneLegacyOne", 3, replace: false);
        await Kit.CreateAsync("prune-old1", image);
        try
        {
            await WriteAsync("prune-old1", "INSERT dbo.Item (Id, Name) VALUES (1000, N'local')");
            // The upgrade could not bind this branch to a version: its record says so.
            var record = BranchRecord.FromJson(await Kit.InPoolAsync("cat /pool/branches/prune-old1/branch.json"));
            var unknown = Convert.ToBase64String(Encoding.UTF8.GetBytes((record with { BaseKnown = false, ImageVersion = null }).ToJson()));
            await Kit.InPoolAsync($"printf %s '{unknown}' | base64 -d > /pool/branches/prune-old1/branch.json");
            var second = await BuildAsync(image, "PruneLegacyTwo", 5, replace: true);
            var third = await BuildAsync(image, "PruneLegacyThree", 9, replace: true);

            var prune = Prune();

            Assert.Equal([first, second], Removed(prune, image));
            Assert.Equal([third], ListedVersions(image));
            Assert.Equal(4, await RowsAsync("prune-old1"));
            Assert.Equal("", await Kit.InPoolAsync($"ls /pool/images/{image}/data /pool/images/{image}/manifest.json /pool/images/{image}/versions/{second} 2>/dev/null"));
            Json(World.RunCli("branch", "reset", "prune-old1", "--latest", "--format", "json"));
            Assert.Equal(9, await RowsAsync("prune-old1"));
            Kit.AssertStatusIsClean();
        }
        finally
        {
            await Kit.DropBranchAsync("prune-old1");
            await CleanAsync(image);
        }
    }

    [IntegrationFact]
    public async Task Removal_during_a_prune()
    {
        RequireFormat2();
        const string image = "prunerm";
        var first = await BuildAsync(image, "PruneRmOne", 3, replace: false);
        await BuildAsync(image, "PruneRmTwo", 5, replace: true);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = await World.FindPoolAsync();
        var pruner = new ImagePruner(World.Runtime, new SqlClientEngineConnector(), World.Redactor, World.EngineName)
        {
            // After the unlisting and the catalog lock, before the first file is deleted: the prune holds the name.
            BeforeDeletion = async (name, token) =>
            {
                if (name == image)
                {
                    reached.TrySetResult();
                    await release.Task.WaitAsync(BarrierTimeout, token);
                }
            },
        };
        var pruning = Task.Run(() => pruner.PruneAsync(pool, World.Port, 1, CancellationToken.None));
        try
        {
            await Task.WhenAny(reached.Task, pruning).WaitAsync(BarrierTimeout);
            Assert.True(reached.Task.IsCompleted, "The prune finished before it reached its barrier.");

            var removal = World.RunCli("image", "rm", image, "--format", "json");
            output.WriteLine(removal.Out + removal.Err);

            Assert.Equal(1, removal.Exit);
            Assert.Equal("catalog_busy", BranchKit.ErrorCode(removal.Out));
            Assert.Contains("prune", BranchKit.ErrorMessage(removal.Out), StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
        }

        var result = await pruning.WaitAsync(BarrierTimeout);
        Assert.Null(result.Failure);
        Assert.Equal([first], result.Removed.Where(id => id.StartsWith(image + "@", StringComparison.Ordinal)));
        Json(World.RunCli("image", "rm", image, "--format", "json"));
    }

    [IntegrationFact]
    public async Task Attach_fails_after_drop_during_a_latest_reset()
    {
        RequireFormat2();
        const string image = "pruneattach";
        var first = await BuildAsync(image, "PruneAttachOne", 3, replace: false);
        await Kit.CreateAsync("prune-dev1", image);
        try
        {
            await BuildAsync(image, "PruneAttachTwo", 7, replace: true);

            var reset = RunWith(new AttachFault(), "branch", "reset", "prune-dev1", "--latest", "--format", "json");
            output.WriteLine(reset.Out + reset.Err);
            Assert.Equal(1, reset.Exit);
            var row = Json(World.RunCli("branch", "list", "--format", "json")).GetProperty("branches").EnumerateArray()
                .Single(b => b.GetProperty("name").GetString() == "prune-dev1");
            Assert.Equal("broken", row.GetProperty("state").GetString());
            Assert.Equal(first, row.GetProperty("imageVersion").GetString());

            var prune = Prune();

            Assert.Empty(Removed(prune, image));
            Assert.Equal(2, ListedVersions(image).Length);
            // The old base is still there to retry from.
            Json(World.RunCli("branch", "reset", "prune-dev1", "--format", "json"));
            Assert.Equal(3, await RowsAsync("prune-dev1"));
        }
        finally
        {
            await Kit.DropBranchAsync("prune-dev1");
            await CleanAsync(image);
        }
    }

    [IntegrationFact]
    public async Task Export_still_reading_an_older_version()
    {
        RequireFormat2();
        const string image = "pruneexport";
        var first = await BuildAsync(image, "PruneExportOne", 3, replace: false);
        JsonElement? during = null;
        var archive = await ExportWhileAsync(image, () =>
        {
            Json(World.RunCli("image", "build", image, "--from-bak", Path.Combine(fixture.ClientFolder, "PruneExportTwo.bak"), "--replace", "--format", "json"));
            during = Prune();
        }, prepare: async () => await fixture.MakeBackupAsync("PruneExportTwo", rows: 7));

        Assert.NotNull(during);
        Assert.Empty(Removed(during.Value, image));
        var skipped = Assert.Single(SkippedOf(during.Value, image));
        Assert.Equal(first, skipped.GetProperty("version").GetString());
        Assert.Equal("export_in_progress", skipped.GetProperty("reason").GetString());

        // The finished archive holds the rows of the older version, and a prune now removes that version.
        Json(World.RunCli("image", "import", archive, "--as", "pruneexport-old", "--format", "json"));
        await Kit.CreateAsync("prune-exp1", "pruneexport-old");
        try
        {
            Assert.Equal(3, await RowsAsync("prune-exp1"));
        }
        finally
        {
            await Kit.DropBranchAsync("prune-exp1");
        }

        Assert.Equal([first], Removed(Prune(), image));
        await CleanAsync(image, "pruneexport-old");
    }

    [IntegrationFact]
    public async Task Publication_during_an_export()
    {
        RequireFormat2();
        const string image = "prunepub";
        await BuildAsync(image, "PrunePubOne", 3, replace: false);
        string? published = null;
        var archive = await ExportWhileAsync(image, () =>
        {
            published = Json(World.RunCli("image", "build", image, "--from-bak", Path.Combine(fixture.ClientFolder, "PrunePubTwo.bak"), "--replace", "--format", "json"))
                .GetProperty("image").GetProperty("version").GetString();
        }, prepare: async () => await fixture.MakeBackupAsync("PrunePubTwo", rows: 7));

        Assert.NotNull(published);
        Json(World.RunCli("image", "import", archive, "--as", "prunepub-old", "--format", "json"));
        await Kit.CreateAsync("prune-pub1", "prunepub-old");
        try
        {
            Assert.Equal(3, await RowsAsync("prune-pub1"));
        }
        finally
        {
            await Kit.DropBranchAsync("prune-pub1");
            await CleanAsync(image, "prunepub-old");
        }
    }

    [IntegrationFact]
    public async Task Branch_files_survive_a_prune()
    {
        RequireFormat2();
        const string shop = "prunesurvive";
        const string crm = "prunesurvivecrm";
        var oldest = await BuildAsync(shop, "PruneSurviveOne", 3, replace: false);
        var middle = await BuildAsync(shop, "PruneSurviveTwo", 5, replace: true);
        var newest = await BuildAsync(shop, "PruneSurviveThree", 9, replace: true);
        await BuildAsync(crm, "PruneSurviveCrm", 4, replace: false);
        await Kit.CreateAsync("prune-dev1", shop);
        await Kit.CreateAsync("prune-dev2", crm);
        try
        {
            await WriteAsync("prune-dev1", "INSERT dbo.Item (Id, Name) VALUES (1000, N'committed')");
            // A reset of dev2 and a build of another image are in progress: their workspaces hold files prune must leave alone.
            await Kit.InPoolAsync("mkdir -p /pool/branches/prune-dev2/next /pool/build/it-sales && echo reset > /pool/branches/prune-dev2/next/data.mdf && echo build > /pool/build/it-sales/sealed.mdf");
            await fixture.SqlAsync("ALTER DATABASE [prune-dev1] SET OFFLINE WITH ROLLBACK IMMEDIATE");
            var tracked = $"/pool/branches/prune-dev1 /pool/branches/prune-dev2 /pool/images/{crm} /pool/images/{shop}/versions/{newest} /pool/images/.ids/{shop} /pool/build/it-sales";
            var before = await Kit.InPoolAsync($"find {tracked} -type f -exec sha256sum {{}} + | sort -k2");
            Assert.NotEmpty(before);

            var prune = Prune();

            Assert.Equal([oldest, middle], Removed(prune, shop));
            Assert.Empty(Removed(prune, crm));
            Assert.Equal(before, await Kit.InPoolAsync($"find {tracked} -type f -exec sha256sum {{}} + | sort -k2"));
            await fixture.SqlAsync("ALTER DATABASE [prune-dev1] SET ONLINE");
            Assert.Equal(10, await RowsAsync("prune-dev1"));
            await Kit.CreateAsync("prune-dev3", shop);
        }
        finally
        {
            await Kit.InPoolAsync("rm -rf /pool/build/it-sales");
            await Kit.DropBranchAsync("prune-dev3");
            await Kit.DropBranchAsync("prune-dev1");
            await Kit.DropBranchAsync("prune-dev2");
            await CleanAsync(shop, crm);
        }
    }

    [IntegrationFact]
    public async Task The_exclusive_hold_at_1000_records_stays_well_under_the_retry()
    {
        RequireFormat2();
        const string image = "prunehold";
        await BuildAsync(image, "PruneHoldOne", 3, replace: false);
        var second = await BuildAsync(image, "PruneHoldTwo", 5, replace: true);
        // 1,000 records of branches whose base was removed before the upgrade: they pin nothing and need no database.
        const string record = "{\"image\":\"prunehold\",\"cloneMode\":\"thin\",\"createdAt\":\"2026-12-01T00:00:00+00:00\",\"labels\":{},\"imageVersion\":null,\"baseKnown\":true}";
        await Kit.InPoolAsync($"i=1; while [ $i -le 1000 ]; do d=/pool/branches/prunehold-$i; mkdir -p $d; printf '%s' '{record}' > $d/branch.json; i=$((i+1)); done");
        await Kit.CreateAsync("prune-load", image);
        try
        {
            var idle = new HoldTimer(image);
            var run = RunWith(idle, "image", "prune", "--keep", "1", "--format", "json");
            output.WriteLine(run.Out + run.Err);
            Assert.Equal(0, run.Exit);
            Assert.Single(Removed(BranchKit.Parse(run.Out), image));
            output.WriteLine($"Exclusive catalog hold, 1,000 records, idle: {idle.Held.TotalMilliseconds:F0} ms");
            Assert.True(idle.Held > TimeSpan.Zero && idle.Held < TimeSpan.FromSeconds(10), $"Held {idle.Held}.");

            // Under load: a branch commits in a loop while two newer versions are published and one is pruned.
            await BuildAsync(image, "PruneHoldThree", 7, replace: true);
            await BuildAsync(image, "PruneHoldFour", 9, replace: true);
            using var stop = new CancellationTokenSource();
            var commits = 0;
            var load = Task.Run(async () =>
            {
                await using var connection = await Kit.ConnectAsync("prune-load");
                for (var id = 10_000; !stop.IsCancellationRequested; id++)
                {
                    await BranchKit.ExecuteAsync(connection, $"INSERT dbo.Item (Id, Name) VALUES ({id.ToString(CultureInfo.InvariantCulture)}, N'load')");
                    commits++;
                }
            });
            var loaded = new HoldTimer(image);
            var underLoad = RunWith(loaded, "image", "prune", "--keep", "1", "--format", "json");
            await stop.CancelAsync();
            await load;
            output.WriteLine(underLoad.Out + underLoad.Err);
            Assert.Equal(0, underLoad.Exit);
            Assert.NotEmpty(Removed(BranchKit.Parse(underLoad.Out), image));
            output.WriteLine($"Exclusive catalog hold, 1,000 records, under load ({commits} commits): {loaded.Held.TotalMilliseconds:F0} ms");
            Assert.True(commits > 0);
            Assert.True(loaded.Held > TimeSpan.Zero && loaded.Held < TimeSpan.FromSeconds(10), $"Held {loaded.Held}.");
            Assert.Contains(second, ListedVersions(image));
        }
        finally
        {
            await Kit.InPoolAsync("rm -rf /pool/branches/prunehold-*");
            await Kit.DropBranchAsync("prune-load");
            await CleanAsync(image);
        }
    }

    /// <summary>Exports <paramref name="image"/> and runs <paramref name="during"/> once the archive is written and the export still holds its version.</summary>
    private async Task<string> ExportWhileAsync(string image, Action during, Func<Task<string>> prepare)
    {
        await prepare();
        var destination = Path.Combine(fixture.ClientFolder, image + ".sbimg");
        var pool = await World.FindPoolAsync();
        var exporter = new ImageExporter(World.Runtime, new SqlClientEngineConnector(), World.Redactor, World.EngineName)
        {
            AfterFlushToDisk = during,
        };
        await exporter.ExportAsync(pool, image, destination, force: false, World.Port, CancellationToken.None);
        Assert.True(File.Exists(destination));
        return destination;
    }

    private (int Exit, string Out, string Err, TimeSpan Elapsed) RunWith(IEngineConnector connector, params string[] args)
    {
        var services = new CliServices(World.Runtime, connector, World.Environment, Environment.CurrentDirectory,
            World.HomeDirectory, World.Paths, EngineTimings.Default, World.EngineName, PoolVolume: World.PoolVolume);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var clock = Stopwatch.StartNew();
        var exit = CliApp.CreateDefault(World.Redactor, services).Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString(), clock.Elapsed);
    }

    /// <summary>Fails the <c>CREATE DATABASE ... FOR ATTACH</c> of a reset, as a fault in the attach step.</summary>
    private sealed class AttachFault : IEngineConnector
    {
        private readonly SqlClientEngineConnector _inner = new();

        public async Task<IEngineSession> ConnectAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            new Session(await _inner.ConnectAsync(endpoint, password, cancellationToken));

        public Task<IEngineSession> ConnectLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
            _inner.ConnectLoginAsync(endpoint, login, password, database, cancellationToken);

        public Task<IEnginePauseSession> ConnectPauseAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            _inner.ConnectPauseAsync(endpoint, password, cancellationToken);

        private sealed class Session(IEngineSession inner) : Forwarding(inner)
        {
            public override Task ExecuteAsync(string sql, CancellationToken cancellationToken) =>
                sql.Contains("FOR ATTACH", StringComparison.Ordinal)
                    ? throw new InvalidOperationException("Injected fault: the attach failed.")
                    : base.ExecuteAsync(sql, cancellationToken);
        }
    }

    /// <summary>Times how long this command holds the catalog lock of one image exclusively.</summary>
    private sealed class HoldTimer(string image) : IEngineConnector
    {
        private readonly SqlClientEngineConnector _inner = new();
        private long _taken;

        public TimeSpan Held { get; private set; }

        public async Task<IEngineSession> ConnectAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            new Session(await _inner.ConnectAsync(endpoint, password, cancellationToken), this);

        public Task<IEngineSession> ConnectLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
            _inner.ConnectLoginAsync(endpoint, login, password, database, cancellationToken);

        public Task<IEnginePauseSession> ConnectPauseAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
            _inner.ConnectPauseAsync(endpoint, password, cancellationToken);

        private sealed class Session(IEngineSession inner, HoldTimer owner) : Forwarding(inner)
        {
            private static readonly string Resource = "sqlbranch:catalog:";

            public override async Task<object?> ScalarAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
            {
                var name = parameters.TryGetValue(EngineLocks.ResourceParameter, out var value) ? value as string : null;
                var ours = name == Resource + owner._image;
                var result = await base.ScalarAsync(sql, parameters, cancellationToken);
                if (ours && sql == EngineLocks.TakeSql && Convert.ToInt32(result, CultureInfo.InvariantCulture) >= 0)
                {
                    owner._taken = Stopwatch.GetTimestamp();
                }
                else if (ours && sql == EngineLocks.ReleaseSql && owner._taken != 0)
                {
                    owner.Held = Stopwatch.GetElapsedTime(owner._taken);
                    owner._taken = 0;
                }

                return result;
            }
        }

        private readonly string _image = image;
    }

    private abstract class Forwarding(IEngineSession inner) : IEngineSession
    {
        public virtual Task<object?> ScalarAsync(string sql, CancellationToken cancellationToken) => inner.ScalarAsync(sql, cancellationToken);

        public virtual Task<object?> ScalarAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
            inner.ScalarAsync(sql, parameters, cancellationToken);

        public virtual Task ExecuteAsync(string sql, CancellationToken cancellationToken) => inner.ExecuteAsync(sql, cancellationToken);

        public virtual Task<IReadOnlyList<object?[]>> QueryAsync(string sql, CancellationToken cancellationToken) => inner.QueryAsync(sql, cancellationToken);

        public virtual Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryRowsAsync(
            string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
            inner.QueryRowsAsync(sql, parameters, cancellationToken);

        public virtual Task ExecuteAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
            inner.ExecuteAsync(sql, parameters, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
