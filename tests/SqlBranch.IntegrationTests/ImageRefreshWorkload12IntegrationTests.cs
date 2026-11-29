using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Spike 1.2 of <c>add-image-refresh</c>: branch workload during restore and masking, application-lock fairness (design D6) and the
/// time prune's exclusive hold would take with 10, 100 and 1,000 branch records. The publication side is simulated; the builds are
/// ordinary builds of other names, which take the same engine and pool resources a replacement would.
/// </summary>
[Collection(CloudSourceGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ImageRefreshWorkload12IntegrationTests(CloudSourceFixture fixture, ITestOutputHelper output)
{
    private sealed class Workload(SpikeKit kit, string database, int workers) : IDisposable
    {
        private readonly object _gate = new();
        private readonly List<(double T, double Ms, bool Write)> _ops = [];
        private readonly long[] _acked = new long[workers];
        private int _errors;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private CancellationTokenSource? _cts;
        private Task[] _tasks = [];

        public void Dispose() => _cts?.Dispose();

        public double Now => _clock.Elapsed.TotalSeconds;

        public int Errors => _errors;

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _tasks = [.. Enumerable.Range(0, workers).Select(w => Task.Run(() => WorkerAsync(w, _cts.Token)))];
        }

        public async Task StopAsync()
        {
            _cts!.Cancel();
            await Task.WhenAll(_tasks);
        }

        private async Task WorkerAsync(int w, CancellationToken stop)
        {
            SqlConnection? connection = null;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    connection ??= await kit.ConnectAsync(database);
                    var seq = _acked[w];
                    var sw = Stopwatch.StartNew();
                    await using (var insert = new SqlCommand("INSERT dbo.Spike (W, Seq) VALUES (@w, @s)", connection))
                    {
                        insert.Parameters.AddWithValue("@w", w);
                        insert.Parameters.AddWithValue("@s", seq);
                        await insert.ExecuteNonQueryAsync(CancellationToken.None);
                    }

                    sw.Stop();
                    _acked[w] = seq + 1;
                    Record(sw.Elapsed.TotalMilliseconds, write: true);
                    sw.Restart();
                    await using (var read = new SqlCommand("SELECT COUNT(*) FROM dbo.Spike WHERE W = @w AND Seq = @s", connection))
                    {
                        read.Parameters.AddWithValue("@w", w);
                        read.Parameters.AddWithValue("@s", seq);
                        Assert.Equal(1, Convert.ToInt32(await read.ExecuteScalarAsync(CancellationToken.None), CultureInfo.InvariantCulture));
                    }

                    sw.Stop();
                    Record(sw.Elapsed.TotalMilliseconds, write: false);
                    await Task.Delay(5, CancellationToken.None);
                }
                catch (SqlException)
                {
                    Interlocked.Increment(ref _errors);
                    connection?.Dispose();
                    connection = null;
                    await Task.Delay(500, CancellationToken.None);
                }
            }

            connection?.Dispose();
        }

        private void Record(double ms, bool write)
        {
            lock (_gate)
            {
                _ops.Add((Now, ms, write));
            }
        }

        public string Describe(string label, double from, double to)
        {
            (double T, double Ms, bool Write)[] window;
            lock (_gate)
            {
                window = [.. _ops.Where(o => o.T >= from && o.T < to)];
            }

            string P(IEnumerable<double> values, double q)
            {
                var sorted = values.Order().ToArray();
                return sorted.Length == 0 ? "n/a" : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(q * sorted.Length) - 1)].ToString("F1", CultureInfo.InvariantCulture);
            }

            var writes = window.Where(o => o.Write).Select(o => o.Ms).ToArray();
            var reads = window.Where(o => !o.Write).Select(o => o.Ms).ToArray();
            var seconds = Math.Max(0.001, to - from);
            return $"[workload {label}] {seconds:F1} s, {writes.Length} commits ({writes.Length / seconds:F1}/s), {reads.Length} reads; commit p50 {P(writes, 0.5)} ms p95 {P(writes, 0.95)} ms; read p50 {P(reads, 0.5)} ms p95 {P(reads, 0.95)} ms; max {(window.Length == 0 ? 0 : window.Max(o => o.Ms)):F0} ms";
        }

        public async Task<string> VerifyAsync()
        {
            long lost = 0;
            for (var w = 0; w < workers; w++)
            {
                var rows = await kit.CountAsync(database, $"SELECT COUNT(*) FROM dbo.Spike WHERE W = {w}");
                lost += _acked[w] - rows;
            }

            return $"acknowledged commits {_acked.Sum()}, lost {lost}, session errors {_errors}";
        }
    }

    [IntegrationFormat2Fact]
    public async Task Spike_1_2_workload_locks_and_prune_hold()
    {
        var world = fixture.World;
        var k = new SpikeKit(world, output);
        var mode = BranchKit.Parse(world.RunCli("status", "--format", "json").Out).GetProperty("pool").GetProperty("cloneMode").GetString();
        k.Log($"=== spike 1.2, clone mode {mode}");
        Assert.Equal(2, EngineWorld.RequestedPoolFormat);

        var seed = world.RunCli("image", "build", "shop", "--from-bak", fixture.ShopBackup, "--format", "json");
        Assert.True(seed.Exit == 0, seed.Out + seed.Err);
        Assert.Equal(0, world.RunCli("branch", "create", "b1", "--from", "shop").Exit);
        await k.SqlAsync("b1", "CREATE TABLE dbo.Spike (Id bigint IDENTITY PRIMARY KEY, W int NOT NULL, Seq int NOT NULL); CREATE INDEX IX_Spike ON dbo.Spike (W, Seq);");
        var med = await fixture.Engine.MakeLargeBackupAsync("Med", 20000);
        var scripts = Directory.CreateDirectory(Path.Combine(fixture.Engine.ClientFolder, "barrier")).FullName;
        var barrier = Path.Combine(scripts, "barrier.sql");
        await File.WriteAllTextAsync(barrier,
            "WAITFOR DELAY '00:00:45';\nGO\n");

        using var load = new Workload(k, "b1", workers: 2);
        load.Start();
        try
        {
            // Baseline.
            await Task.Delay(TimeSpan.FromSeconds(5));
            var b0 = load.Now;
            await Task.Delay(TimeSpan.FromSeconds(40));
            var b1 = load.Now;
            k.Log(load.Describe("baseline, alone", b0, b1));

            // During restore: three builds of the fixture's 700 MiB-data-file backup, one after the other, as one window.
            var r0 = load.Now;
            var elapsed = new List<double>();
            for (var i = 0; i < 3; i++)
            {
                var big = await Task.Run(() => world.RunCli("image", "build", $"n-big{i}", "--from-bak", fixture.BigBackup, "--format", "json"));
                Assert.True(big.Exit == 0, big.Out + big.Err);
                elapsed.Add(big.Elapsed.TotalSeconds);
                Assert.Equal(0, world.RunCli("image", "rm", $"n-big{i}", "--force").Exit);
            }

            var r1 = load.Now;
            k.Log(load.Describe($"during 3 builds of the Big backup (stage, restore, seal, image rm; build times {string.Join(", ", elapsed.Select(e => e.ToString("F1", CultureInfo.InvariantCulture)))} s)", r0, r1));
            await Task.Delay(TimeSpan.FromSeconds(5));

            // During masking: the post-script blocks at a barrier, so the build sits in the masking phase.
            var waited = 0;
            var mask = Task.Run(() => world.RunCli("image", "build", "n-mask", "--from-bak", fixture.ShopBackup, "--post-script", barrier, "--format", "json"));
            for (var i = 0; i < 180 && !mask.IsCompleted && await k.CountAsync("master", "SELECT COUNT(*) FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE t.text LIKE N'%WAITFOR DELAY ''00:00:45''%' AND t.text NOT LIKE N'%dm_exec_requests%'") == 0; i++)
            {
                await Task.Delay(1000);
                if (++waited == 10)
                {
                    await using var dump = await k.ConnectAsync();
                    await using var cmd = new SqlCommand("SELECT r.session_id, r.status, r.wait_type, DB_NAME(r.database_id), LEFT(t.text, 80) FROM sys.dm_exec_requests r OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE r.session_id > 50", dump);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        k.Log($"  debug request: {reader.GetValue(0)} {reader.GetValue(1)} {reader.GetValue(2)} {reader.GetValue(3)} {reader.GetValue(4)}");
                    }
                }
            }

            Assert.True(!mask.IsCompleted, "the masking build ended before the barrier: " + mask.Result.Out + mask.Result.Err);
            k.Log($"masking barrier reached after {waited} s of waiting, mask build completed {mask.IsCompleted}");
            var m0 = load.Now;
            await Task.Delay(TimeSpan.FromSeconds(5));
            var create = Stopwatch.StartNew();
            var independent = world.RunCli("branch", "create", "ind-1", "--from", "shop", "--format", "json");
            k.Log($"[independent create during masking] exit {independent.Exit}, {create.Elapsed.TotalSeconds:F1} s (a create with no refresh running takes the time measured below)");
            Assert.Equal(0, independent.Exit);
            var rowsInd = await k.CountAsync("ind-1", "SELECT COUNT(*) FROM dbo.Item");
            await Task.Delay(TimeSpan.FromSeconds(22));
            var m1 = load.Now;
            k.Log(load.Describe("during masking barrier (build holds its own image lock, restore done)", m0, m1));
            var maskWatch = Stopwatch.StartNew();
            var masked = await mask;
            k.Log($"masking build ended {maskWatch.Elapsed.TotalSeconds:F1} s after the measuring window closed; build took {masked.Elapsed.TotalSeconds:F1} s: {masked.Out.Replace("\n", " ")}");
            Assert.True(masked.Exit == 0, masked.Out + masked.Err);
            k.Log($"masking build finished, exit {masked.Exit}; independent branch rows {rowsInd}");
            create.Restart();
            Assert.Equal(0, world.RunCli("branch", "create", "ind-2", "--from", "shop").Exit);
            k.Log($"[create with no refresh running] {create.Elapsed.TotalSeconds:F1} s");

            // Prune hold under workload, N = 1000, measured below with the workload still running.
            await PruneHoldAsync(k, "under workload", [1000]);
        }
        finally
        {
            await load.StopAsync();
        }

        k.Log("[workload integrity] " + await load.VerifyAsync());

        await LockFairnessAsync(k);
        await PruneHoldAsync(k, "idle engine", [10, 100, 1000]);

        foreach (var name in new[] { "ind-1", "ind-2", "b1" })
        {
            world.RunCli("branch", "rm", name);
        }

        foreach (var name in new[] { "n-mask", "shop" })
        {
            world.RunCli("image", "rm", name, "--force");
        }

        await k.OutAsync("rm -rf /pool/images/shop /pool/images/n-big /pool/images/n-mask /pool/images/.ids/shop /pool/images/.ids/n-mask /pool/branches/spike-*");
        File.Delete(med);
    }

    [IntegrationFact]
    public async Task Spike_1_2_prune_hold_read_strategies()
    {
        var world = fixture.World;
        var k = new SpikeKit(world, output);
        var mode = BranchKit.Parse(world.RunCli("status", "--format", "json").Out).GetProperty("pool").GetProperty("cloneMode").GetString();
        k.Log($"=== spike 1.2 prune hold, how the branch records are read, clone mode {mode}");
        Assert.Equal(0, world.RunCli("image", "build", "shop", "--from-bak", fixture.ShopBackup).Exit);
        Assert.Equal(0, world.RunCli("branch", "create", "b1", "--from", "shop").Exit);
        var strategies = new (string Name, string Script)[]
        {
            ("one base64 per file in a shell loop (the style of ImageCatalog)", "for d in /pool/branches/*/; do [ -f \"${d}branch.json\" ] || continue; echo \"R|$(basename \"$d\")|$(base64 -w0 \"${d}branch.json\")\"; done"),
            ("one tail process over every record", "cd /pool/branches && tail -n +1 */branch.json"),
            ("one tar stream, base64 once", "cd /pool/branches && tar cf - */branch.json | base64 -w0"),
        };
        foreach (var n in new[] { 100, 1000 })
        {
            await k.OutAsync($"rm -rf /pool/branches/spike-*; for i in $(seq 1 {n.ToString(CultureInfo.InvariantCulture)}); do mkdir -p /pool/branches/spike-$i; cp /pool/branches/b1/branch.json /pool/branches/spike-$i/branch.json; done");
            foreach (var (name, script) in strategies)
            {
                var times = new List<long>();
                for (var rep = 0; rep < 3; rep++)
                {
                    var sw = Stopwatch.StartNew();
                    var text = await k.OutAsync(script);
                    times.Add(sw.ElapsedMilliseconds);
                    Assert.True(text.Length > n * 100);
                }

                k.Log($"[prune read, {n} records, {name}] 3 runs ms: {string.Join(", ", times)}");
            }
        }

        await k.OutAsync("rm -rf /pool/branches/spike-*");
        world.RunCli("branch", "rm", "b1");
        world.RunCli("image", "rm", "shop", "--force");
        await k.OutAsync("rm -rf /pool/images/shop /pool/images/.ids/shop");
    }

    private static async Task<int> GetLockAsync(SqlConnection connection, string mode, int timeout)
    {
        await using var command = new SqlCommand(
            $"DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = N'sqlbranch:catalog:shop', @LockMode = '{mode}', @LockOwner = 'Session', @LockTimeout = {timeout}; SELECT @r;", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task ReleaseAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("EXEC sys.sp_releaseapplock @Resource = N'sqlbranch:catalog:shop', @LockOwner = 'Session';", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task LockFairnessAsync(SpikeKit k)
    {
        // (a) a waiting exclusive request, then a new shared request.
        await using var holder = await k.ConnectAsync();
        Assert.Equal(0, await GetLockAsync(holder, "Shared", 0));
        await using var waiter = await k.ConnectAsync();
        var waiting = Task.Run(() => GetLockAsync(waiter, "Exclusive", -1));
        await Task.Delay(1000);
        var waits = await k.CountAsync("master", "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT'");
        var results = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            await using var third = await k.ConnectAsync();
            var sw = Stopwatch.StartNew();
            var rc = await GetLockAsync(third, "Shared", 3000);
            results.Add($"rc {rc} after {sw.ElapsedMilliseconds} ms");
            if (rc is 0 or 1)
            {
                await ReleaseAsync(third);
            }
        }

        k.Log($"[lock (a): shared held, waiting exclusive (WAIT rows seen {waits}), new shared with 3000 ms timeout x5] {string.Join("; ", results)}");
        await ReleaseAsync(holder);
        var granted = await waiting;
        k.Log($"[lock (a)] the waiting exclusive got rc {granted} after the holder released");
        await ReleaseAsync(waiter);

        // (b) polling exclusive with timeout 0 every 250 ms, new shared requests meanwhile.
        Assert.Equal(0, await GetLockAsync(holder, "Shared", 0));
        using var stop = new CancellationTokenSource();
        var pollResults = new List<int>();
        var polling = Task.Run(async () =>
        {
            await using var poller = await k.ConnectAsync();
            while (!stop.IsCancellationRequested)
            {
                var rc = await GetLockAsync(poller, "Exclusive", 0);
                lock (pollResults)
                {
                    pollResults.Add(rc);
                }

                if (rc is 0 or 1)
                {
                    await Task.Delay(1500);
                    await ReleaseAsync(poller);
                    return;
                }

                await Task.Delay(250);
            }
        });
        await Task.Delay(1000);
        results.Clear();
        for (var i = 0; i < 20; i++)
        {
            await using var third = await k.ConnectAsync();
            var sw = Stopwatch.StartNew();
            var rc = await GetLockAsync(third, "Shared", 0);
            results.Add($"{rc}/{sw.ElapsedMilliseconds}ms");
            if (rc is 0 or 1)
            {
                await ReleaseAsync(third);
            }

            await Task.Delay(Random.Shared.Next(20, 200));
        }

        int[] polls;
        lock (pollResults)
        {
            polls = [.. pollResults];
        }

        k.Log($"[lock (b): shared held, exclusive polled with timeout 0 every 250 ms ({polls.Length} polls so far, all failed {polls.All(p => p < 0)}), new shared with timeout 0 x20 (rc/ms)] {string.Join(" ", results)}");
        var release = Stopwatch.StartNew();
        await ReleaseAsync(holder);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        await polling;
        k.Log($"[lock (b)] the poller got the exclusive lock {release.ElapsedMilliseconds} ms after the holder released (including its own 1500 ms hold); polls {polls.Length}+");
        await using var after = await k.ConnectAsync();
        Assert.Equal(0, await k.CountAsync("master", "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION'"));
        _ = after;
    }

    private static async Task PruneHoldAsync(SpikeKit k, string label, int[] counts)
    {
        var record = await k.OutAsync("cat /pool/branches/b1/branch.json");
        foreach (var n in counts)
        {
            await k.OutAsync($"rm -rf /pool/branches/spike-*; for i in $(seq 1 {n.ToString(CultureInfo.InvariantCulture)}); do mkdir -p /pool/branches/spike-$i; cp /pool/branches/b1/branch.json /pool/branches/spike-$i/branch.json; done");
            var times = new List<long>();
            for (var rep = 0; rep < 5; rep++)
            {
                var sw = Stopwatch.StartNew();
                // The hold: read every branch record in one exec (as ImageCatalog does), parse them, then write a catalog.
                var text = await k.OutAsync("for d in /pool/branches/*/; do [ -f \"${d}branch.json\" ] || continue; echo \"R|$(basename \"$d\")|$(base64 -w0 \"${d}branch.json\")\"; done");
                var parsed = 0;
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('|');
                    using var doc = JsonDocument.Parse(Convert.FromBase64String(parts[2]));
                    parsed += doc.RootElement.ValueKind == JsonValueKind.Object ? 1 : 0;
                }

                await k.OutAsync("cd /pool/images/shop && cp catalog.json catalog.json.new && sync catalog.json.new && mv -f catalog.json.new catalog.json && sync .");
                times.Add(sw.ElapsedMilliseconds);
                Assert.True(parsed >= n);
            }

            times.Sort();
            k.Log($"[prune hold, {label}, {n} branch records, {record.Length} bytes each] 5 runs ms: {string.Join(", ", times)}; median {times[2]} ms, longest {times[^1]} ms");
            await k.OutAsync("rm -rf /pool/branches/spike-*");
        }
    }
}
