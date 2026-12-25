using System.Globalization;
using System.Text.Json;
using SqlBranch.Core.Engine;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// A managed pool with only a little free space (design D3, D4): the pool needs room for the restored files, not also for the
/// copy of the backup. The pool is filled with a file of the test until the chosen amount is free, so no number depends on what
/// <c>init</c> leaves. It uses only the command line, so it also runs against a build from before the change.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StagingPoolSizeIntegrationTests(ITestOutputHelper output)
{
    private const string Filler = "/pool/it-filler";

    [IntegrationThinFact]
    public async Task A_backup_that_fits_only_without_its_copy_builds()
    {
        SkipTestException.UnlessManagedRequested();
        await using var setup = await SmallPool.CreateAsync(output);

        // Room for the restored files and half of the backup: not for both.
        await setup.LeaveFreeAsync(setup.RestoredBytes + (setup.BackupBytes / 2));
        var run = setup.World.RunCli("image", "build", "shop", "--from-bak", setup.Backup, "--format", "json");
        output.WriteLine(run.Out + run.Err);

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal("thin", JsonDocument.Parse(run.Out).RootElement.GetProperty("image").GetProperty("cloneMode").GetString());
    }

    [IntegrationThinFact]
    public async Task A_backup_whose_files_do_not_fit_fails_before_it_is_copied()
    {
        SkipTestException.UnlessManagedRequested();
        await using var setup = await SmallPool.CreateAsync(output);
        await setup.LeaveFreeAsync(setup.RestoredBytes / 2);
        var commands = new List<string>();

        var run = setup.World.RunCliWithStorage(_ => new HttpClientHandler(), commands, null, null,
            "image", "build", "shop", "--from-bak", setup.Backup, "--format", "json");
        output.WriteLine(run.Out + run.Err);

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", JsonDocument.Parse(run.Out).RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains(commands, c => c.Contains("df -B1", StringComparison.Ordinal));
        Assert.DoesNotContain(commands, c => c.StartsWith("docker cp ", StringComparison.Ordinal) && c.Contains(setup.Backup, StringComparison.Ordinal));
        var left = await setup.World.Runtime.ExecAsRootAsync(setup.World.EngineName,
            ["sh", "-c", "find /pool /sqlbranch-staging -name '*.bak' 2>/dev/null; ls -A /pool/build"], CancellationToken.None);
        Assert.Equal(string.Empty, left.StdOut.Trim());
    }

    [IntegrationThinFact]
    public async Task A_completely_full_pool_is_pool_full()
    {
        SkipTestException.UnlessManagedRequested();
        await using var setup = await SmallPool.CreateAsync(output);
        await setup.FillAsync();

        var run = setup.World.RunCli("image", "build", "shop", "--from-bak", setup.Backup, "--format", "json");
        output.WriteLine(run.Out + run.Err);

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", JsonDocument.Parse(run.Out).RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>A 3 GB managed pool with an engine, and an uncompressed backup of about 500 MB made on it.</summary>
    private sealed class SmallPool : IAsyncDisposable
    {
        private const int Rows = 60000;

        private readonly string _folder = Directory.CreateTempSubdirectory("sqlbranch-it-space-").FullName;
        private readonly ITestOutputHelper _output;

        private SmallPool(ITestOutputHelper output) => _output = output;

        public EngineWorld World { get; } = new("3GB", plain: false);

        public string Backup => Path.Combine(_folder, "shop.bak");

        public long BackupBytes => new FileInfo(Backup).Length;

        /// <summary>The total size of the source database's files, which is what a restore creates.</summary>
        public long RestoredBytes { get; private set; }

        public static async Task<SmallPool> CreateAsync(ITestOutputHelper output)
        {
            var pool = new SmallPool(output);
            try
            {
                await pool.MakeAsync();
                return pool;
            }
            catch
            {
                await pool.DisposeAsync();
                throw;
            }
        }

        private async Task MakeAsync()
        {
            var init = World.RunCli("init");
            Assert.True(init.Exit == 0, init.Out + init.Err);

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await using (var session = await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, cts.Token))
            {
                foreach (var sql in new[]
                {
                    "CREATE DATABASE [Shop]",
                    "ALTER DATABASE [Shop] SET RECOVERY SIMPLE",
                    "EXEC [Shop].sys.sp_executesql N'CREATE TABLE dbo.Item (Id int NOT NULL PRIMARY KEY, Pad varchar(7000) NOT NULL);'",
                    "EXEC [Shop].sys.sp_executesql N'DECLARE @i int = 0; WHILE @i < " + Rows.ToString(CultureInfo.InvariantCulture) +
                        " BEGIN INSERT dbo.Item (Id, Pad) SELECT TOP (5000) @i + ROW_NUMBER() OVER (ORDER BY (SELECT 1)), REPLICATE(''x'', 7000) FROM sys.all_objects a CROSS JOIN sys.all_objects b; SET @i += 5000; END'",
                    "BACKUP DATABASE [Shop] TO DISK = N'/tmp/shop.bak' WITH INIT, NO_COMPRESSION",
                })
                {
                    await session.ExecuteAsync(sql, new Dictionary<string, object?>(), cts.Token);
                }

                RestoredBytes = Convert.ToInt64(await session.ScalarAsync(
                    "SELECT SUM(CAST(size AS bigint)) * 8192 FROM sys.master_files WHERE database_id = DB_ID(N'Shop')", cts.Token), CultureInfo.InvariantCulture);
                await session.ExecuteAsync("DROP DATABASE [Shop]", cts.Token);
            }

            var copy = await EngineWorld.DockerAsync("cp", $"{World.EngineName}:/tmp/shop.bak", Backup);
            Assert.True(copy.ExitCode == 0, copy.StdErr);
            await World.Runtime.ExecAsync(World.EngineName, ["rm", "-f", "/tmp/shop.bak"], CancellationToken.None);
        }

        /// <summary>Fills the pool until <paramref name="free"/> bytes are available.</summary>
        public async Task LeaveFreeAsync(long free)
        {
            var result = await World.Runtime.ExecAsRootAsync(World.EngineName,
                ["sh", "-c", $"sync; a=$(df -B1 --output=avail /pool | tail -n 1); fallocate -l $((a - {free.ToString(CultureInfo.InvariantCulture)})) {Filler} && sync && df -B1 --output=avail /pool | tail -n 1"],
                CancellationToken.None);
            Assert.True(result.Succeeded, result.StdErr);
            _output.WriteLine($"backup {BackupBytes}, restored {RestoredBytes}, wanted free {free}, free {result.StdOut.Trim()}");
        }

        /// <summary>Fills the pool until not one more block can be written.</summary>
        public async Task FillAsync()
        {
            var result = await World.Runtime.ExecAsRootAsync(World.EngineName,
                ["sh", "-c", $"dd if=/dev/zero of={Filler} bs=1M 2>/dev/null; dd if=/dev/zero bs=4k 2>/dev/null >> {Filler}; sync; df -B1 --output=avail /pool | tail -n 1"],
                CancellationToken.None);
            _output.WriteLine($"filled, free {result.StdOut.Trim()}");
        }

        public async ValueTask DisposeAsync()
        {
            await World.DisposeAsync();
            Directory.Delete(_folder, recursive: true);
        }
    }
}
