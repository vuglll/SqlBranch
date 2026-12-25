using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The copy of a backup that a build stages: it is gone before a post-script runs and after the build, and SQL in another
/// build's script can neither find it nor change it (design D1, D6). Both places are tried: the engine's own disk, and the
/// build folder in the pool, which a build uses here when the start of the backup cannot be read.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StagedBackupProtectionIntegrationTests(ITestOutputHelper output)
{
    private const string Copies = "find /pool /sqlbranch-staging -name '*.bak' 2>/dev/null | sort";

    private const string Signal = "sqlbranch_it_go";

    [IntegrationThinFact]
    public Task A_staged_copy_is_gone_hidden_and_protected_in_a_thin_pool()
    {
        SkipTestException.UnlessManagedRequested();
        return RunAsync(copy: false);
    }

    [IntegrationFact]
    public Task A_staged_copy_is_gone_hidden_and_protected_in_a_copy_pool() => RunAsync(copy: true);

    private async Task RunAsync(bool copy)
    {
        await using var pool = await OwnershipPool.CreateAsync(copy);
        var world = pool.World;
        var folder = Directory.CreateTempSubdirectory("sqlbranch-it-staged-").FullName;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var init = world.RunCli("init");
            Assert.True(init.Exit == 0, init.Out + init.Err);
            var status = Ok(world, "status", "--format", "json");
            Assert.Equal(copy ? "copy" : "thin", status.GetProperty("pool").GetProperty("cloneMode").GetString());

            await using var sa = await new SqlClientEngineConnector().ConnectAsync(world.Endpoint, world.Password, cts.Token);
            var bak = await MakeBackupAsync(world, sa, folder, cts.Token);
            var wait = Path.Combine(folder, "wait.sql");
            await File.WriteAllTextAsync(wait,
                $"DECLARE @i int = 0;\nWHILE DB_ID(N'{Signal}') IS NULL AND @i < 600\nBEGIN\n    WAITFOR DELAY '00:00:01';\n    SET @i += 1;\nEND\n", cts.Token);

            // Gone after a build, and while its post-script runs.
            await AssertGoneDuringScriptAsync(world, sa, ["image", "build", "shop", "--from-bak", bak, "--post-script", wait], cts.Token);
            Ok(world, "pool", "upgrade", "--yes", "--format", "json");
            await AssertGoneDuringScriptAsync(world, sa, ["image", "build", "shop", "--from-bak", bak, "--post-script", wait, "--replace"], cts.Token);

            await AssertProtectedAsync(world, "a-engine", bak, inPool: false, cts.Token);
            await AssertProtectedAsync(world, "a-pool", bak, inPool: true, cts.Token);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task AssertGoneDuringScriptAsync(EngineWorld world, IEngineSession sa, string[] args, CancellationToken cancellationToken)
    {
        await sa.ExecuteAsync($"DROP DATABASE IF EXISTS [{Signal}]", new Dictionary<string, object?>(), cancellationToken);
        var build = Task.Run(() => world.RunCli([.. args, "--format", "json"]), cancellationToken);
        while (Convert.ToInt32(await sa.ScalarAsync("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE wait_type = N'WAITFOR' AND database_id > 4", cancellationToken), System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
            Assert.False(build.IsCompleted, build.IsCompletedSuccessfully ? build.Result.Out + build.Result.Err : "The build ended early.");
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        var during = await AsRootAsync(world, Copies, cancellationToken);
        await sa.ExecuteAsync($"CREATE DATABASE [{Signal}]", new Dictionary<string, object?>(), cancellationToken);
        var run = await build;

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.Equal(string.Empty, during);
        Assert.Equal(string.Empty, await AsRootAsync(world, Copies, cancellationToken));
    }

    /// <summary>Holds build A right after its copy, and lets the scripts of other builds try to find and change that copy.</summary>
    private async Task AssertProtectedAsync(EngineWorld world, string name, string bak, bool inPool, CancellationToken cancellationToken)
    {
        var staged = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var builder = new ImageBuilder(world.Runtime, new SqlClientEngineConnector(), world.Redactor, world.EngineName)
        {
            OpenBackup = inPool ? _ => throw new IOException("no early read") : null,
            AfterStep = async (done, token) =>
            {
                if (done == "stage")
                {
                    staged.SetResult();
                    await release.Task.WaitAsync(token);
                }
            },
        };
        var found = await world.FindPoolAsync();
        var a = builder.BuildAsync(found, world.Port, new ImageBuildRequest(name, bak, new FileInfo(bak).Length), cancellationToken);
        try
        {
            if (await Task.WhenAny(staged.Task, a) == a)
            {
                await a;
                Assert.Fail("Build A ended before it staged its copy.");
            }

            var path = await AsRootAsync(world, Copies, cancellationToken);
            output.WriteLine(path);
            Assert.Matches(inPool ? "^/pool/build/[0-9a-f]{12}/[0-9a-f]{12}-[0-9a-f]{32}\\.bak$" : "^/sqlbranch-staging/[0-9a-f]{12}-[0-9a-f]{32}\\.bak$", path);
            var hash = await AsRootAsync(world, $"sha256sum {path}", cancellationToken);
            // Root owns both, and SQL Server's group may only pass through the folder and read the file.
            var group = await AsRootAsync(world, "id -g mssql", cancellationToken);
            Assert.Equal($"640 0 {group}", await AsRootAsync(world, $"stat -c '%a %u %g' {path}", cancellationToken));
            if (!inPool)
            {
                Assert.Equal($"710 0 {group}", await AsRootAsync(world, "stat -c '%a %u %g' /sqlbranch-staging", cancellationToken));
            }

            Refused(world, name + "-backup", $"Cannot open backup device '{path}'. Operating system error 5", $"DECLARE @d sysname = DB_NAME();\nBACKUP DATABASE @d TO DISK = N'{path}' WITH FORMAT;\n");
            // The engine refuses the file as a target before it writes to it.
            Refused(world, name + "-restore", $"'RestoreContainer::ValidateTargetForCreation' on '{path}'", $"""
                DECLARE @db sysname = DB_NAME(), @data sysname, @log sysname, @sql nvarchar(max);
                SELECT @data = name FROM sys.database_files WHERE type = 0;
                SELECT @log = name FROM sys.database_files WHERE type = 1;
                BACKUP DATABASE @db TO DISK = N'/tmp/{name}-own.bak' WITH INIT;
                SET @sql = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; '
                    + N'RESTORE DATABASE ' + QUOTENAME(@db) + N' FROM DISK = N''/tmp/{name}-own.bak'' WITH REPLACE, '
                    + N'MOVE N''' + @data + N''' TO N''{path}'', MOVE N''' + @log + N''' TO N''/tmp/{name}-own.ldf'';';
                USE master;
                EXEC (@sql);
                """);

            if (!inPool)
            {
                // Whether the engine refuses or says nothing, the file stays.
                var delete = Script(world, name + "-delete", $"EXEC master.sys.xp_delete_file 0, N'{path}';\n");
                output.WriteLine(delete.Out + delete.Err);

                var token = Path.GetFileNameWithoutExtension(path).Split('-')[1];
                var look = Script(world, name + "-look", $"""
                    CREATE TABLE #found (name nvarchar(512), depth int, isfile int);
                    BEGIN TRY
                        INSERT #found EXEC master.sys.xp_dirtree N'/sqlbranch-staging', 1, 1;
                    END TRY
                    BEGIN CATCH
                    END CATCH
                    IF EXISTS (SELECT 1 FROM #found WHERE name LIKE N'%{token}%')
                        OR EXISTS (SELECT 1 FROM msdb.dbo.backupmediafamily WHERE physical_device_name LIKE N'%{token}%')
                        THROW 50001, 'found the staged copy', 1;
                    """);
                Assert.True(look.Exit == 0, look.Out + look.Err);
            }

            Assert.Equal(hash, await AsRootAsync(world, $"sha256sum {path}", cancellationToken));
        }
        finally
        {
            release.TrySetResult();
        }

        var result = await a;
        Assert.Equal(name, result.Manifest.Name);
        Assert.Equal(string.Empty, await AsRootAsync(world, Copies, cancellationToken));
    }

    private void Refused(EngineWorld world, string name, string refusal, string sql)
    {
        var run = Script(world, name, sql);
        output.WriteLine(run.Out + run.Err);

        Assert.Equal(1, run.Exit);
        var error = JsonDocument.Parse(run.Out).RootElement.GetProperty("error");
        Assert.Equal("script_failed", error.GetProperty("code").GetString());
        // Refused at that file, not for some other reason.
        Assert.Contains(refusal, error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    private static (int Exit, string Out, string Err) Script(EngineWorld world, string name, string sql)
    {
        var scripts = Directory.CreateTempSubdirectory("sqlbranch-it-db-");
        try
        {
            File.WriteAllText(Path.Combine(scripts.FullName, "001.sql"), sql);
            var run = world.RunCli("image", "build", name, "--from-scripts", scripts.FullName, "--format", "json");
            return (run.Exit, run.Out, run.Err);
        }
        finally
        {
            scripts.Delete(recursive: true);
        }
    }

    private static JsonElement Ok(EngineWorld world, params string[] args)
    {
        var run = world.RunCli(args);
        Assert.True(run.Exit == 0, run.Out + run.Err);
        return JsonDocument.Parse(run.Out).RootElement.Clone();
    }

    private static async Task<string> AsRootAsync(EngineWorld world, string script, CancellationToken cancellationToken)
    {
        var result = await world.Runtime.ExecAsRootAsync(world.EngineName, ["sh", "-c", script], cancellationToken);
        return result.StdOut.Trim();
    }

    private static async Task<string> MakeBackupAsync(EngineWorld world, IEngineSession sa, string folder, CancellationToken cancellationToken)
    {
        foreach (var sql in new[]
        {
            "CREATE DATABASE [Shop]",
            "EXEC [Shop].sys.sp_executesql N'CREATE TABLE dbo.Item (Id int NOT NULL PRIMARY KEY); INSERT dbo.Item VALUES (1), (2);'",
            "BACKUP DATABASE [Shop] TO DISK = N'/tmp/shop.bak' WITH INIT",
            "DROP DATABASE [Shop]",
        })
        {
            await sa.ExecuteAsync(sql, new Dictionary<string, object?>(), cancellationToken);
        }

        var path = Path.Combine(folder, "shop.bak");
        var copy = await EngineWorld.DockerAsync("cp", $"{world.EngineName}:/tmp/shop.bak", path);
        Assert.True(copy.ExitCode == 0, copy.StdErr);
        await world.Runtime.ExecAsync(world.EngineName, ["rm", "-f", "/tmp/shop.bak"], cancellationToken);
        return path;
    }
}
