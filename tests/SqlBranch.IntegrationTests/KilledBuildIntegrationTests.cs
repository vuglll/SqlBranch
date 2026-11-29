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
        Assert.Equal(string.Empty, await BuildDatabasesAsync());
        Assert.Equal(0, World.RunCli("status").Exit);
    }

    /// <summary>
    /// One build that is killed during the restore. Returns false when the kill landed after the commit point (the image was already
    /// published), after checking that the image is whole: a format-2 first version is published by one rename (D5).
    /// </summary>
    private async Task<bool> KillDuringTheRestoreAsync(string name, string bak)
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

            // The restore of the big file has to outlast this status run (about two seconds), or the kill lands late.
            AssertStatusSeesARunningBuild();
            var killed = await KillAndReadStatusAsync(build, name);
            var manifest = await InPoolAsync($"ls /pool/images/{name}/manifest.json 2>/dev/null");
            if (killed is null || manifest.Length > 0)
            {
                await AssertPublishedWholeAsync(name);
                return false;
            }

            var mismatches = killed.Value.Mismatches;
            // The staging folder is always left. The engine drops a half-restored database when its client goes away
            // during the RESTORE statement, so that case leaves no database; whatever database is there is listed.
            var folder = Assert.Single(mismatches, m => m.GetProperty("kind").GetString() == "build_folder");
            Assert.StartsWith("/pool/build/", folder.GetProperty("name").GetString(), StringComparison.Ordinal);
            var present = await BuildDatabasesAsync();
            var listed = mismatches.Where(m => m.GetProperty("kind").GetString() == "build_database").ToList();
            Assert.Equal(present.Length > 0, listed.Count == 1);
            Assert.Equal(mismatches.Count, 1 + listed.Count);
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

    [IntegrationThinFact]
    public async Task A_build_killed_during_the_restore_is_listed_by_status_and_a_running_build_is_not()
    {
        var bak = await MakeBigBackupAsync();
        output.WriteLine($"backup: {new FileInfo(bak).Length} bytes");
        try
        {
            if (await KillDuringTheRestoreAsync("killed", bak))
            {
                return;
            }

            await RemoveLeftoversAsync();
            if (await KillDuringTheRestoreAsync("killed2", bak))
            {
                return;
            }

            throw new SkipTestException("The kill landed after the commit point twice; the restore-kill case was not exercised.");
        }
        finally
        {
            await RemoveLeftoversAsync();
        }
    }
}
