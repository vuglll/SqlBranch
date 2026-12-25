using System.Globalization;
using System.Text.Json;
using SqlBranch.Core.Engine;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Backups that cannot be restored, built with enough pool space and with too little (design D2, D4). The start of a backup
/// shows a striped and a log backup, so those end in their own error either way. It does not show a differential backup or one
/// from a newer SQL Server: with too little space those are refused before the copy, and the message says they were not checked.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StagingBackupKindsIntegrationTests(ITestOutputHelper output)
{
    private const string NotChecked = "The backup itself was not checked yet";

    // More than the build's 64 MiB reserve and each backup, less than the restored files.
    private const long LittleSpace = 120L << 20;

    private const string Fill =
        "EXEC [Shop].sys.sp_executesql N'INSERT dbo.Item (Pad) SELECT TOP (2000) CRYPT_GEN_RANDOM(7000) FROM sys.all_objects a CROSS JOIN sys.all_objects b'";

    private static readonly string[] FullBackup =
    [
        "CREATE DATABASE [Shop]",
        "ALTER DATABASE [Shop] SET RECOVERY FULL",
        "EXEC [Shop].sys.sp_executesql N'CREATE TABLE dbo.Item (Pad varbinary(7000) NOT NULL)'",
        Fill,
        Fill,
        "BACKUP DATABASE [Shop] TO DISK = N'/tmp/full.bak' WITH INIT, NO_COMPRESSION",
    ];

    [IntegrationThinFact]
    public async Task Backups_that_cannot_be_restored_end_as_decided_with_enough_and_with_little_space()
    {
        SkipTestException.UnlessManagedRequested();
        var folder = Directory.CreateTempSubdirectory("sqlbranch-it-kinds-").FullName;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            await MakeNewerBackupAsync(Path.Combine(folder, "newer.bak"), cts.Token);
            await using var world = new EngineWorld("3GB", plain: false);
            var init = world.RunCli("init");
            Assert.True(init.Exit == 0, init.Out + init.Err);
            await MakeBackupsAsync(world, folder, cts.Token);

            void Expect(string name, string image, string code, bool notChecked)
            {
                var run = world.RunCli("image", "build", image, "--from-bak", Path.Combine(folder, name + ".bak"), "--format", "json");
                output.WriteLine($"{image}: {run.Out}{run.Err}");
                Assert.Equal(1, run.Exit);
                var error = JsonDocument.Parse(run.Out).RootElement.GetProperty("error");
                Assert.Equal(code, error.GetProperty("code").GetString());
                Assert.Equal(notChecked, error.GetProperty("message").GetString()!.Contains(NotChecked, StringComparison.Ordinal));
            }

            Expect("diff", "diff-enough", "unsupported_backup_type", notChecked: false);
            Expect("log", "log-enough", "unsupported_backup_type", notChecked: false);
            Expect("stripe", "stripe-enough", "unsupported_backup_type", notChecked: false);
            Expect("newer", "newer-enough", "version_mismatch", notChecked: false);
            Expect("memory", "memory-enough", "unsupported_feature", notChecked: false);

            var free = await world.Runtime.ExecAsRootAsync(world.EngineName,
                ["sh", "-c", $"sync; a=$(df -B1 --output=avail /pool | tail -n 1); fallocate -l $((a - {LittleSpace.ToString(CultureInfo.InvariantCulture)})) /pool/it-filler && sync && df -B1 --output=avail /pool | tail -n 1"],
                cts.Token);
            Assert.True(free.Succeeded, free.StdErr);
            output.WriteLine($"free {free.StdOut.Trim()}");

            Expect("full", "full-little", "pool_full", notChecked: true);
            Expect("diff", "diff-little", "pool_full", notChecked: true);
            Expect("newer", "newer-little", "pool_full", notChecked: true);
            Expect("log", "log-little", "unsupported_backup_type", notChecked: false);
            Expect("stripe", "stripe-little", "unsupported_backup_type", notChecked: false);
            // Its head shows the memory-optimized container: 208 MiB of files, more than the free space, yet no early refusal.
            Expect("memory", "memory-little", "unsupported_feature", notChecked: false);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A full backup made by SQL Server 2025, which the 2022 engine of the test cannot restore.</summary>
    private static async Task MakeNewerBackupAsync(string path, CancellationToken cancellationToken)
    {
        await using var world = new EngineWorld("3GB", plain: false);
        world.Environment["SQLBRANCH_ENGINE_IMAGE"] = "mcr.microsoft.com/mssql/server:2025-latest";
        var init = world.RunCli("init");
        Assert.True(init.Exit == 0, init.Out + init.Err);
        await using var session = await new SqlClientEngineConnector().ConnectAsync(world.Endpoint, world.Password, cancellationToken);
        await RunAsync(session, FullBackup, cancellationToken);
        await CopyOutAsync(world, "full", path);
    }

    private static async Task MakeBackupsAsync(EngineWorld world, string folder, CancellationToken cancellationToken)
    {
        await using (var session = await new SqlClientEngineConnector().ConnectAsync(world.Endpoint, world.Password, cancellationToken))
        {
            await RunAsync(session,
            [
                .. FullBackup,
                Fill.Replace("2000", "200", StringComparison.Ordinal),
                "BACKUP DATABASE [Shop] TO DISK = N'/tmp/diff.bak' WITH DIFFERENTIAL, INIT, NO_COMPRESSION",
                "BACKUP LOG [Shop] TO DISK = N'/tmp/log.bak' WITH INIT, NO_COMPRESSION",
                "BACKUP DATABASE [Shop] TO DISK = N'/tmp/stripe.bak', DISK = N'/tmp/stripe2.bak' WITH FORMAT, INIT, NO_COMPRESSION, COPY_ONLY",
                "DROP DATABASE [Shop]",
                "CREATE DATABASE [Mem]",
                "ALTER DATABASE [Mem] MODIFY FILE (NAME = N'Mem', SIZE = 200MB)",
                "ALTER DATABASE [Mem] ADD FILEGROUP mo CONTAINS MEMORY_OPTIMIZED_DATA",
                "ALTER DATABASE [Mem] ADD FILE (NAME = N'mof', FILENAME = N'/var/opt/mssql/data/mof') TO FILEGROUP mo",
                "EXEC [Mem].sys.sp_executesql N'CREATE TABLE dbo.M (Id int NOT NULL PRIMARY KEY NONCLUSTERED) WITH (MEMORY_OPTIMIZED = ON)'",
                "BACKUP DATABASE [Mem] TO DISK = N'/tmp/memory.bak' WITH INIT, NO_COMPRESSION",
                "DROP DATABASE [Mem]",
            ], cancellationToken);
        }

        foreach (var name in new[] { "full", "diff", "log", "stripe", "memory" })
        {
            await CopyOutAsync(world, name, Path.Combine(folder, name + ".bak"));
        }

        await world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", "rm -f /tmp/*.bak"], cancellationToken);
    }

    private static async Task RunAsync(IEngineSession session, string[] statements, CancellationToken cancellationToken)
    {
        foreach (var sql in statements)
        {
            await session.ExecuteAsync(sql, new Dictionary<string, object?>(), cancellationToken);
        }
    }

    private static async Task CopyOutAsync(EngineWorld world, string name, string path)
    {
        var copy = await EngineWorld.DockerAsync("cp", $"{world.EngineName}:/tmp/{name}.bak", path);
        Assert.True(copy.ExitCode == 0, copy.StdErr);
    }
}
