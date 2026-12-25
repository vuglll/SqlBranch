using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// A build whose client dies. It has an engine of its own (its own fixture), because it makes a big database
/// and leaves a temporary database and a staging folder behind until the test removes them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KilledBuildIntegrationTests(ImageEngineFixture fixture, ITestOutputHelper output) : IClassFixture<ImageEngineFixture>
{
    private EngineWorld World => fixture.World!;

    private async Task<string> InPoolAsync(string script) =>
        (await World.Runtime.ExecAsync(World.EngineName, ["sh", "-c", script], CancellationToken.None)).StdOut.Trim();

    private async Task<string> BuildDatabasesAsync() =>
        Convert.ToString(await fixture.ScalarAsync("SELECT TOP (1) CONVERT(nvarchar(200), name) COLLATE DATABASE_DEFAULT + N':' + CONVERT(nvarchar(60), state_desc) COLLATE DATABASE_DEFAULT FROM sys.databases WHERE name LIKE 'sqlbranch[_]build[_]%'"), CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>A database with a data file big enough that its restore takes a while, backed up and dropped.</summary>
    private async Task<string> MakeBigBackupAsync()
    {
        await fixture.SqlAsync(
            "CREATE DATABASE [Big]",
            "ALTER DATABASE [Big] MODIFY FILE (NAME = N'Big', SIZE = 1500MB)",
            // A restore has to write the whole log, so this keeps it running long enough to be interrupted.
            "ALTER DATABASE [Big] MODIFY FILE (NAME = N'Big_log', SIZE = 1024MB)",
            "EXEC [Big].sys.sp_executesql N'CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, Pad char(1000) NOT NULL); INSERT dbo.T SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ''x'' FROM sys.all_objects a CROSS JOIN sys.all_objects b'",
            "BACKUP DATABASE [Big] TO DISK = N'/tmp/big.bak' WITH INIT");
        var bak = await fixture.TakeFromEngineAsync("big.bak");
        await fixture.SqlAsync("DROP DATABASE [Big]");
        return bak;
    }

    /// <summary>Waits until a temporary database of a build is in the state <paramref name="state"/> (any state when null).</summary>
    private async Task<bool> WaitForBuildDatabaseAsync(CliProcess build, string? state)
    {
        var clock = Stopwatch.StartNew();
        var databases = string.Empty;
        do
        {
            if (build.HasExited || databases.EndsWith(":ONLINE", StringComparison.Ordinal))
            {
                output.WriteLine("The restore was over before the kill: " + (databases.Length == 0 ? "the build ended" : databases));
                return false;
            }

            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(4), "The database did not reach the state " + state);
            await Task.Delay(100);
            databases = await BuildDatabasesAsync();
        }
        while (databases.Length == 0 || (state is not null && !databases.EndsWith(":" + state, StringComparison.Ordinal)));

        output.WriteLine($"seen after {clock.Elapsed.TotalSeconds:F1} s: {databases}");
        return true;
    }

    /// <summary>With the client alive and holding its locks, status calls the build in progress and exits 0.</summary>
    private void AssertStatusSeesARunningBuild()
    {
        var running = World.RunCli("status", "--format", "json");
        output.WriteLine(running.Out);
        Assert.Equal(0, running.Exit);
        var root = JsonDocument.Parse(running.Out).RootElement;
        Assert.Contains(root.GetProperty("inProgress").EnumerateArray().Select(e => e.GetString()), p => p!.StartsWith("image build ", StringComparison.Ordinal));
        Assert.Empty(root.GetProperty("mismatches").EnumerateArray());
    }

    /// <summary>Kills the client, then waits for the engine to notice (the locks go with the session) and returns what status then says.</summary>
    private async Task<(JsonElement Root, List<JsonElement> Mismatches)?> KillAndReadStatusAsync(CliProcess build, string name)
    {
        if (build.HasExited)
        {
            // The build finished by itself before the kill: late.
            return null;
        }

        build.Kill();
        var clock = Stopwatch.StartNew();
        (int Exit, string Out) after;
        do
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(6), "status never reported the dead build.");
            await Task.Delay(1000);
            var run = World.RunCli("status", "--format", "json");
            after = (run.Exit, run.Out);
            if (after.Exit == 0 && (await InPoolAsync($"ls /pool/images/{name}/manifest.json 2>/dev/null")).Length > 0)
            {
                // Status is clean and the image exists: the build had finished, so the kill hit nothing. Late.
                return null;
            }
        }
        while (after.Exit == 0);

        output.WriteLine($"status after {clock.Elapsed.TotalSeconds:F1} s: {after.Out}");
        output.WriteLine("databases now: " + await BuildDatabasesAsync());
        Assert.Equal(1, after.Exit);
        var root = JsonDocument.Parse(after.Out).RootElement.Clone();
        Assert.Empty(root.GetProperty("inProgress").EnumerateArray());
        return (root, [.. root.GetProperty("mismatches").EnumerateArray()]);
    }

    /// <summary>There is no doctor --fix in 0.1: remove what the dead build left, as status says to.</summary>
    private async Task RemoveLeftoversAsync()
    {
        await fixture.SqlAsync("DECLARE @n sysname, @sql nvarchar(400); DECLARE c CURSOR FOR SELECT name FROM sys.databases WHERE name LIKE 'sqlbranch[_]build[_]%'; OPEN c; FETCH NEXT FROM c INTO @n; " +
            "WHILE @@FETCH_STATUS = 0 BEGIN SET @sql = N'DROP DATABASE ' + QUOTENAME(@n); EXEC (@sql); FETCH NEXT FROM c INTO @n; END; CLOSE c; DEALLOCATE c;");
        await InPoolAsync("rm -rf /pool/build/* /pool/images/killed /pool/images/killed2 /pool/images/.ids/killed /pool/images/.ids/killed2");
        await AsRootAsync("[ ! -d /sqlbranch-staging ] || find /sqlbranch-staging -type f -delete");
        Assert.Equal(string.Empty, await BuildDatabasesAsync());
        Assert.Equal(0, World.RunCli("status").Exit);
    }

    /// <summary>
    /// One build that is killed during the restore. Returns false when the kill landed after the commit point (the image was already
    /// published), after checking that the image is whole: a format-2 first version is published by one rename (D5).
    /// </summary>
    private async Task<bool> KillDuringTheRestoreAsync(string name, string bak, bool checkRunning)
    {
        using var build = World.StartCli("image", "build", name, "--from-bak", bak, "--format", "json");
        try
        {
            if (!await WaitForBuildDatabaseAsync(build, "RESTORING"))
            {
                build.Kill();
                await Task.Delay(1000);
                if ((await InPoolAsync($"ls /pool/images/{name}/manifest.json 2>/dev/null")).Length > 0)
                {
                    await AssertPublishedWholeAsync(name);
                }

                return false;
            }

            // A status run takes about as long as this restore, so only the first try makes it; the others kill at once.
            if (checkRunning)
            {
                AssertStatusSeesARunningBuild();
            }

            var killed = await KillAndReadStatusAsync(build, name);
            var manifest = await InPoolAsync($"ls /pool/images/{name}/manifest.json 2>/dev/null");
            if (killed is null || manifest.Length > 0)
            {
                await AssertPublishedWholeAsync(name);
                return false;
            }

            var mismatches = killed.Value.Mismatches;
            // The copy is deleted right after the restore. When it is gone, the kill landed after that: late.
            var copies = await StagedCopiesAsync();
            if (copies.Length == 0)
            {
                output.WriteLine("The restore was over before the kill: no copy is left.");
                return false;
            }
            // The staging folder is always left. The engine drops a half-restored database when its client goes away
            // during the RESTORE statement, so that case leaves no database; whatever database is there is listed.
            var folder = Assert.Single(mismatches, m => m.GetProperty("kind").GetString() == "build_folder");
            Assert.StartsWith("/pool/build/", folder.GetProperty("name").GetString(), StringComparison.Ordinal);
            var present = await BuildDatabasesAsync();
            var listed = mismatches.Where(m => m.GetProperty("kind").GetString() == "build_database").ToList();
            Assert.Equal(present.Length > 0, listed.Count == 1);
            // The copy is deleted right after the restore, so a kill during the restore leaves it.
            Assert.Single(mismatches, m => m.GetProperty("kind").GetString() == "staged_backup");
            Assert.Equal(mismatches.Count, 2 + listed.Count);
            // No image: a manifest is what makes one. (A kill that lands after the seal started leaves an empty
            // image folder; see docs/feature-drafts.md.)
            Assert.Equal(string.Empty, manifest);
            return true;
        }
        finally
        {
            build.Dispose();
        }
    }

    /// <summary>A kill after the commit point leaves a whole image: manifest, data and (format 2) a catalog whose current version is its only one.</summary>
    private async Task AssertPublishedWholeAsync(string name)
    {
        // The build may still be finishing when it is killed; give the rename a moment to be either done or never done.
        await Task.Delay(1000);
        Assert.Equal($"/pool/images/{name}/manifest.json", await InPoolAsync($"ls /pool/images/{name}/manifest.json 2>/dev/null"));
        Assert.Equal("1", await InPoolAsync($"ls /pool/images/{name}/data | head -1 | wc -l"));
        if (EngineWorld.RequestedPoolFormat == 2)
        {
            // Format 1 writes no catalog.json.
            var catalog = JsonDocument.Parse(await InPoolAsync($"cat /pool/images/{name}/catalog.json")).RootElement;
            var current = catalog.GetProperty("current").GetString();
            Assert.StartsWith(name + "@", current, StringComparison.Ordinal);
            Assert.Equal(current, Assert.Single(catalog.GetProperty("versions").EnumerateArray()).GetProperty("id").GetString());
        }

        Assert.Equal(name, JsonDocument.Parse(await InPoolAsync($"cat /pool/images/{name}/manifest.json")).RootElement.GetProperty("name").GetString());
    }

    private async Task<string> AsRootAsync(string script) =>
        (await World.Runtime.ExecAsRootAsync(World.EngineName, ["sh", "-c", script], CancellationToken.None)).StdOut.Trim();

    /// <summary>The sizes of the staged backups, wherever a build put them.</summary>
    private Task<string> StagedCopiesAsync() =>
        AsRootAsync("find /sqlbranch-staging /pool/build -maxdepth 2 -type f -name '*.bak' -printf '%s\\n' 2>/dev/null");

    /// <summary>
    /// The big backup with 1 GiB of zeros after it, so that the copy takes long enough to be interrupted. The engine reads the
    /// backup set at the start; such a file is only copied here, never restored.
    /// </summary>
    private static string Padded(string bak)
    {
        var padded = bak + ".padded.bak";
        File.Copy(bak, padded, overwrite: true);
        using var file = new FileStream(padded, FileMode.Open, FileAccess.Write);
        file.SetLength(file.Length + (1L << 30));
        return padded;
    }

    /// <summary>Whether a <c>docker cp</c> of this file is running. Its command line holds the copy's token, so it is not printed.</summary>
    private static async Task<bool> DockerCpRunsAsync(string hostPath)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps") { ArgumentList = { "-axo", "command=" }, RedirectStandardOutput = true, UseShellExecute = false })!;
        var processes = await ps.StandardOutput.ReadToEndAsync();
        await ps.WaitForExitAsync();
        return processes.Split('\n').Any(l => l.Contains("docker", StringComparison.Ordinal) && l.Contains($" cp -L {hostPath} ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Waits until the build is copying this file. The copy is watched from the client: <c>docker exec</c> waits while
    /// <c>docker cp</c> writes into the same container.
    /// </summary>
    private async Task WaitForDockerCpAsync(CliProcess build, string hostPath)
    {
        var clock = Stopwatch.StartNew();
        while (!await DockerCpRunsAsync(hostPath))
        {
            if (build.HasExited)
            {
                var early = await build.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Fail("The build ended before its copy was seen. " + early.Out + early.Err);
            }

            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(5), "No copy started.");
            await Task.Delay(50);
        }

        output.WriteLine($"docker cp seen after {clock.Elapsed.TotalSeconds:F1} s");
    }

    private async Task WaitForNoDockerCpAsync(string hostPath)
    {
        var clock = Stopwatch.StartNew();
        while (await DockerCpRunsAsync(hostPath))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(5), "docker cp did not end.");
            await Task.Delay(500);
        }

        output.WriteLine($"no docker cp is left after {clock.Elapsed.TotalSeconds:F1} s");
    }

    private (int Exit, List<(string Kind, string Name)> Mismatches, int Running) Status()
    {
        var run = World.RunCli("status", "--format", "json");
        output.WriteLine(run.Out);
        var root = JsonDocument.Parse(run.Out).RootElement;
        return (run.Exit,
            [.. root.GetProperty("mismatches").EnumerateArray().Select(m => (m.GetProperty("kind").GetString()!, m.GetProperty("name").GetString()!))],
            root.GetProperty("inProgress").GetArrayLength());
    }

    private async Task AssertNothingIsLeftAsync()
    {
        Assert.Equal(string.Empty, await StagedCopiesAsync());
        Assert.Equal(string.Empty, await AsRootAsync("find /tmp -maxdepth 1 -name 'sqlbranch-head-*'"));
        Assert.Equal(string.Empty, await BuildDatabasesAsync());
        Assert.Equal(string.Empty, await InPoolAsync("ls /pool/build 2>/dev/null"));
        Assert.Equal(0, Status().Exit);
    }

    private async Task AssertCancelledAsync(CliProcess build, string name)
    {
        var (exit, stdout, stderr) = await build.WaitAsync(TimeSpan.FromMinutes(5));
        output.WriteLine(stdout + stderr);
        Assert.Equal(1, exit);
        var error = JsonDocument.Parse(stdout).RootElement.GetProperty("error");
        Assert.Equal("operation_failed", error.GetProperty("code").GetString());
        Assert.StartsWith("The build was cancelled. What it created was removed", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, await InPoolAsync($"ls /pool/images/{name}/manifest.json 2>/dev/null"));
    }

    private static void RequireSigint()
    {
        if (OperatingSystem.IsWindows() || !ImageArchiveScenarios.PerlAvailable)
        {
            throw new SkipTestException("The Ctrl+C case needs POSIX SIGINT and perl on PATH.");
        }
    }

    [IntegrationFact]
    public async Task Ctrl_C_during_the_copy_leaves_nothing_behind()
    {
        RequireSigint();
        var padded = Padded(await MakeBigBackupAsync());
        try
        {
            using var build = World.StartCliInterruptible("image", "build", "stopped", "--from-bak", padded, "--format", "json");
            await WaitForDockerCpAsync(build, padded);

            build.Interrupt();

            await AssertCancelledAsync(build, "stopped");
            // The signal went to the tool only: nothing it started may still be writing.
            Assert.False(await DockerCpRunsAsync(padded));
            await AssertNothingIsLeftAsync();
        }
        finally
        {
            await WaitForNoDockerCpAsync(padded);
            File.Delete(padded);
            await RemoveLeftoversAsync();
        }
    }

    [IntegrationFact]
    public async Task Ctrl_C_during_the_restore_leaves_nothing_behind()
    {
        RequireSigint();
        var bak = await MakeBigBackupAsync();
        try
        {
            using var build = World.StartCliInterruptible("image", "build", "stopped", "--from-bak", bak, "--format", "json");
            if (!await WaitForBuildDatabaseAsync(build, "RESTORING"))
            {
                throw new SkipTestException("The restore was over before the signal; the case was not exercised.");
            }

            build.Interrupt();

            await AssertCancelledAsync(build, "stopped");
            await AssertNothingIsLeftAsync();
        }
        finally
        {
            await RemoveLeftoversAsync();
        }
    }

    [IntegrationFact]
    public async Task A_copy_left_by_a_client_killed_while_copying_is_listed_and_removed_by_the_next_build()
    {
        var bak = await MakeBigBackupAsync();
        var padded = Padded(bak);
        try
        {
            string dead;
            using (var build = World.StartCli("image", "build", "killed", "--from-bak", padded, "--format", "json"))
            {
                await WaitForDockerCpAsync(build, padded);
                build.KillClientOnly();
            }

            var survived = await DockerCpRunsAsync(padded);
            output.WriteLine($"docker cp still running after the client was killed: {survived}");
            await WaitForNoDockerCpAsync(padded);
            output.WriteLine("staged bytes then: " + await StagedCopiesAsync());

            var clock = Stopwatch.StartNew();
            (int Exit, List<(string Kind, string Name)> Mismatches, int Running) after;
            while ((after = Status()).Running > 0)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromMinutes(5), "status never saw the build as dead.");
                await Task.Delay(1000);
            }

            Assert.Equal(1, after.Exit);
            var folder = Assert.Single(after.Mismatches, m => m.Kind == "build_folder");
            dead = folder.Name["/pool/build/".Length..];
            Assert.Equal(dead, Assert.Single(after.Mismatches, m => m.Kind == "staged_backup").Name);

            var stop = World.RunCli("engine", "stop");
            Assert.True(stop.Exit == 0, stop.Out + stop.Err);
            var start = World.RunCli("engine", "start");
            Assert.True(start.Exit == 0, start.Out + start.Err);
            Assert.Equal(dead, Assert.Single(Status().Mismatches, m => m.Kind == "staged_backup").Name);

            var next = World.RunCli("image", "build", "crm", "--from-bak", bak, "--format", "json");
            Assert.True(next.Exit == 0, next.Out + next.Err);

            // Not exit 0: the dead build's folder in the pool stays, as before.
            var last = Status();
            Assert.DoesNotContain(last.Mismatches, m => m.Kind == "staged_backup");
            Assert.Equal(string.Empty, await StagedCopiesAsync());
            Assert.Single(last.Mismatches, m => m.Kind == "build_folder");
        }
        finally
        {
            await WaitForNoDockerCpAsync(padded);
            File.Delete(padded);
            World.RunCli("image", "rm", "crm");
            await RemoveLeftoversAsync();
        }
    }

    [IntegrationThinFact]
    public async Task A_build_killed_during_the_restore_is_listed_by_status_and_a_running_build_is_not()
    {
        var bak = await MakeBigBackupAsync();
        output.WriteLine($"backup: {new FileInfo(bak).Length} bytes");
        try
        {
            foreach (var (name, checkRunning) in new[] { ("killed", true), ("killed2", false), ("killed", false) })
            {
                if (await KillDuringTheRestoreAsync(name, bak, checkRunning))
                {
                    return;
                }

                await RemoveLeftoversAsync();
            }

            throw new SkipTestException("Every kill landed after the restore; the restore-kill case was not exercised.");
        }
        finally
        {
            await RemoveLeftoversAsync();
        }
    }
}
