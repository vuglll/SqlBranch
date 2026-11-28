using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Helpers of the platform spikes of <c>add-image-refresh</c> task group 1. The spikes are probes, not product code: they run the
/// shipped commands where they exist and simulate the publication steps of design D5 (version-folder move, catalog rename, prune
/// unlink) with shell commands in the test engine, because <c>--replace</c> does not exist yet. Results go to the test output and,
/// when <c>SQLBRANCH_SPIKE_LOG</c> names a file, are appended there as well.
/// </summary>
internal sealed class SpikeKit(EngineWorld world, ITestOutputHelper output)
{
    public EngineWorld World => world;

    public void Log(string line)
    {
        output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("SQLBRANCH_SPIKE_LOG") is { Length: > 0 } file)
        {
            File.AppendAllText(file, line + "\n");
        }
    }

    /// <summary>Runs a shell script in the test engine, as the engine user or as root.</summary>
    public async Task<(int Exit, string Out, string Err)> ShAsync(string script, bool root = false)
    {
        var args = new List<string> { "exec" };
        if (root)
        {
            args.AddRange(["-u", "0"]);
        }

        args.AddRange([world.EngineName, "sh", "-c", script]);
        var result = await EngineWorld.DockerAsync([.. args]);
        return (result.ExitCode, result.StdOut.Trim(), result.StdErr.Trim());
    }

    public async Task<string> OutAsync(string script, bool root = false)
    {
        var (exit, stdout, stderr) = await ShAsync(script, root);
        Assert.True(exit == 0, $"{script} -> {exit}: {stderr}");
        return stdout;
    }

    public async Task<long> FreeAsync() =>
        long.Parse(await OutAsync("df -B1 --output=avail /pool | tail -n 1"), CultureInfo.InvariantCulture);

    public static string Mib(long bytes) => (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>The SHA-256 of the manifest, the catalog and every data file of one image folder.</summary>
    public Task<string> HashesAsync(string imageDirectory) =>
        OutAsync($"cd {imageDirectory} && sha256sum $(ls manifest.json catalog.json 2>/dev/null) data/* 2>/dev/null | sort -k2");

    public async Task<SqlConnection> ConnectAsync(string database = "master")
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"127.0.0.1,{world.Port.ToString(CultureInfo.InvariantCulture)}",
            InitialCatalog = database,
            UserID = "sa",
            Password = world.Password,
            TrustServerCertificate = true,
            Pooling = false,
            CommandTimeout = 600,
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task<long> CountAsync(string database, string sql)
    {
        await using var connection = await ConnectAsync(database);
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public async Task SqlAsync(string database, string sql)
    {
        await using var connection = await ConnectAsync(database);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 1800 };
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Waits until the engine takes a login (after a restart).</summary>
    public async Task WaitForLoginAsync()
    {
        for (var i = 0; i < 90; i++)
        {
            if (await world.CanLoginAsync(world.Password))
            {
                return;
            }

            await Task.Delay(2000);
        }

        Assert.Fail("The engine does not take logins.");
    }

    /// <summary>Runs the tool in the background while sampling free bytes and the build folder every <paramref name="period"/>.</summary>
    public async Task<(int Exit, string Out, string Err, TimeSpan Elapsed, SpikeSummary Summary)> RunSampledAsync(
        string label, TimeSpan period, params string[] args)
    {
        var start = Stopwatch.StartNew();
        var freeBefore = await FreeAsync();
        var cli = Task.Run(() => world.RunCli(args));
        var samples = new List<(double T, long Free, string State)>();
        while (!cli.IsCompleted)
        {
            var (exit, stdout, _) = await ShAsync(
                "df -B1 --output=avail /pool | tail -n 1; ls -A /pool/build/*/ 2>/dev/null | tr '\\n' ' '");
            if (exit == 0)
            {
                var lines = stdout.Split('\n');
                if (lines.Length > 0 && long.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var free))
                {
                    samples.Add((start.Elapsed.TotalSeconds, free, lines.Length > 1 ? lines[1].Trim() : string.Empty));
                }
            }

            await Task.WhenAny(cli, Task.Delay(period));
        }

        var run = await cli;
        var freeAfter = await FreeAsync();
        var summary = new SpikeSummary(label, freeBefore, freeAfter, samples, run.Elapsed);
        Log(summary.Describe());
        return (run.Exit, run.Out, run.Err, run.Elapsed, summary);
    }
}

/// <summary>Free bytes before, after and at the lowest sample of one command, with the timeline of build-folder states.</summary>
internal sealed record SpikeSummary(string Label, long Before, long After, IReadOnlyList<(double T, long Free, string State)> Samples, TimeSpan Elapsed)
{
    public long MinFree => Samples.Count == 0 ? Math.Min(Before, After) : Math.Min(Samples.Min(s => s.Free), Math.Min(Before, After));

    public string Describe()
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"[{Label}] elapsed {Elapsed.TotalSeconds:F1} s, free before {SpikeKit.Mib(Before)} MiB, lowest {SpikeKit.Mib(MinFree)} MiB (peak use {SpikeKit.Mib(Before - MinFree)} MiB), after {SpikeKit.Mib(After)} MiB (net use {SpikeKit.Mib(Before - After)} MiB), {Samples.Count} samples");
        string? last = null;
        foreach (var group in Samples.GroupBy(s => s.State).OrderBy(g => g.First().T))
        {
            if (group.Key == last)
            {
                continue;
            }

            last = group.Key;
            var first = group.First();
            text.AppendLine(CultureInfo.InvariantCulture,
                $"    state '{(group.Key.Length == 0 ? "(no build folder)" : group.Key)}' from {first.T:F1} s, free {SpikeKit.Mib(first.Free)} MiB on entry, lowest {SpikeKit.Mib(group.Min(s => s.Free))} MiB, {group.Count()} samples");
        }

        return text.ToString().TrimEnd();
    }
}
