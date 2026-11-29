using System.Text.Json;
using SqlBranch.Core.Images;
using SqlBranch.Core.Secrets;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Collection(CloudSourceGroup.Name)]
[Trait("Category", "Integration")]
public sealed class NightlyRoundTripIntegrationTests(CloudSourceFixture fixture, ITestOutputHelper output)
{
    private const string Branch = "nightly-dev";
    private const string Edit = "INSERT dbo.Item (Id, Name) VALUES (1000, N'local edit');";
    private static readonly string[] JsonFormat = ["--format", "json"];

    [IntegrationFormat2Fact]
    public Task MinIO_nightly_round_trip() =>
        RoundTripAsync("nightly-minio", fixture.S3Url("shop.bak"), fixture.S3Url("crm.bak"),
            fixture.S3Url("nightly/round-trip.sbimg"), StorageSecrets.S3SecretVariable, fixture.WrongS3Secret);

    [IntegrationFormat2Fact]
    public async Task Azurite_nightly_round_trip()
    {
        await fixture.Azurite!.PutBlobAsync(CloudSourceFixture.BlobContainer, "nightly-crm.bak",
            await File.ReadAllBytesAsync(fixture.CrmBackup));
        await RoundTripAsync("nightly-azurite", fixture.BlobUrl("shop.bak"), fixture.BlobUrl("nightly-crm.bak"),
            fixture.BlobUrl("nightly-round-trip.sbimg"), BackupUrl.SasVariable, fixture.WrongSasToken);
    }

    private async Task RoundTripAsync(string image, string firstBackup, string secondBackup, string archive,
        string secretVariable, string wrongSecret)
    {
        var producer = fixture.World;
        using var minio = fixture.Minio!.CreateHandler();
        using var azurite = fixture.Azurite!.CreateHandler();
        HttpMessageHandler HandlerFor(BackupUrl url) => url.Kind == BackupUrlKind.S3 ? minio : azurite;

        var consumerFixture = new ImageEngineFixture();
        Exception? bodyFailure = null;
        try
        {
            await consumerFixture.InitializeAsync();
            CheckOutput("consumer init", consumerFixture.Init.Out, consumerFixture.Init.Err);
            Assert.Equal(0, consumerFixture.Init.Exit);
            var consumer = consumerFixture.World!;
            foreach (var key in new[] { StorageSecrets.S3KeyIdVariable, StorageSecrets.S3SecretVariable, BackupUrl.SasVariable })
            {
                consumer.Environment[key] = producer.Environment[key];
            }

            var branches = new BranchKit(consumerFixture, output);
            var script = Path.Combine(consumerFixture.ClientFolder, "mask.sql");
            await File.WriteAllTextAsync(script, "UPDATE dbo.Item SET Name = N'masked';");

            (int Exit, string Out, string Err, TimeSpan Elapsed) Run(EngineWorld world, params string[] args)
            {
                var commands = new List<string>();
                var run = world.RunCliWithStorage(HandlerFor, commands, null, null, args);
                var label = string.Join(' ', args.Take(2));
                CheckOutput(label, run.Out, run.Err);
                AssertNoSecrets("child argv", string.Join('\n', commands));
                if (args is ["image", "build", ..])
                {
                    Assert.True(commands.Any(cmd => cmd.Contains("mkdir", StringComparison.Ordinal) &&
                        cmd.Contains("/pool/build/", StringComparison.Ordinal)), "The build never created a staging directory.");
                }

                output.WriteLine($"{label} -> {run.Exit} ({run.Elapsed.TotalSeconds:F1} s)");
                return run;
            }

            JsonElement Json(EngineWorld world, params string[] args)
            {
                var run = Run(world, [.. args, .. JsonFormat]);
                Assert.True(run.Exit == 0, run.Out + run.Err);
                return BranchKit.Parse(run.Out);
            }

            Assert.Equal(2, Json(producer, "status").GetProperty("poolFormat").GetInt32());
            Assert.Equal(2, Json(consumer, "status").GetProperty("poolFormat").GetInt32());

            var first = Version(Json(producer, "image", "build", image, "--replace", "--from-bak", firstBackup, "--post-script", script));
            Json(producer, "image", "export", image, "--to", archive);
            var importedFirst = Version(Json(consumer, "image", "import", archive, "--as", image, "--replace"));
            var created = Json(consumer, "branch", "create", Branch, "--from", image).GetProperty("branch");
            Assert.Equal(importedFirst, created.GetProperty("imageVersion").GetString());
            await AssertRowsAsync(branches, masked: 100, hasEdit: false);
            await WriteEditAsync(branches);

            var firstDirectory = $"/pool/images/{image}";
            var before = await PoolTextAsync(producer, "image paths", $"find {firstDirectory} -print");
            var build = new[] { "image", "build", image, "--replace", "--from-bak", secondBackup, "--post-script", script };
            var goodSecret = producer.Environment[secretVariable];
            foreach (var json in new[] { false, true })
            {
                (int Exit, string Out, string Err, TimeSpan Elapsed) failed;
                producer.Environment[secretVariable] = wrongSecret;
                try
                {
                    failed = Run(producer, [.. build, .. json ? JsonFormat : []]);
                }
                finally
                {
                    producer.Environment[secretVariable] = goodSecret;
                }

                Assert.Equal(1, failed.Exit);
                if (json)
                {
                    Assert.Equal("backup_unreachable", BranchKit.ErrorCode(failed.Out));
                    Assert.Contains(secondBackup, BranchKit.ErrorMessage(failed.Out), StringComparison.Ordinal);
                }
                else
                {
                    Assert.Contains("error: The engine could not read the backup", failed.Out + failed.Err, StringComparison.Ordinal);
                    Assert.Contains(secondBackup, failed.Out + failed.Err, StringComparison.Ordinal);
                }

                AssertOnlyVersion(Json(producer, "image", "list", "--versions"), image, first);
                Assert.Equal(before, await PoolTextAsync(producer, "image paths after failure", $"find {firstDirectory} -print"));
                Assert.Equal(string.Empty, await PoolTextAsync(producer, "build folder after failure", "ls -A /pool/build"));
                Assert.Equal(string.Empty, await PoolTextAsync(producer, "staged backups after failure", "find /pool -name '*.bak'"));
                Assert.Equal(0, await fixture.CountCredentialsAsync("name LIKE N's3://%' OR name LIKE N'https://%'"));
                Assert.Equal(0, await fixture.Engine.ScalarAsync("SELECT COUNT(*) FROM sys.databases WHERE name LIKE 'sqlbranch[_]build[_]%'"));
                Assert.Equal(0, await fixture.Engine.ScalarAsync("SELECT COUNT(*) FROM sys.server_principals WHERE name LIKE 'sqlbranch[_]build[_]%'"));
                Assert.Empty(Json(producer, "status").GetProperty("mismatches").EnumerateArray());
            }

            await AssertLogsAsync(producer);
            await AssertManifestAsync(producer, firstDirectory);
            await AssertManifestAsync(consumer, firstDirectory);

            var second = Version(Json(producer, build));
            Assert.NotEqual(first, second);
            Json(producer, "image", "export", image, "--to", archive, "--force");
            var importedSecond = Version(Json(consumer, "image", "import", archive, "--as", image, "--replace"));
            Assert.NotEqual(importedFirst, importedSecond);
            await AssertManifestAsync(producer, $"{firstDirectory}/versions/{second}");
            await AssertManifestAsync(consumer, $"{firstDirectory}/versions/{importedSecond}");

            var prune = Json(producer, "image", "prune", "--keep", "1");
            Assert.Contains(prune.GetProperty("removed").EnumerateArray(), entry => entry.GetString() == first);
            AssertOnlyVersion(Json(producer, "image", "list", "--versions"), image, second);
            await PoolTextAsync(producer, "pruned files", $"test ! -e {firstDirectory}/manifest.json && test ! -e {firstDirectory}/data");

            await AssertRowsAsync(branches, masked: 100, hasEdit: true);
            var plain = Json(consumer, "branch", "reset", Branch).GetProperty("branch");
            Assert.Equal(importedFirst, plain.GetProperty("imageVersion").GetString());
            await AssertRowsAsync(branches, masked: 100, hasEdit: false);

            await WriteEditAsync(branches);
            var latest = Json(consumer, "branch", "reset", Branch, "--latest").GetProperty("branch");
            Assert.Equal(importedSecond, latest.GetProperty("imageVersion").GetString());
            await AssertRowsAsync(branches, masked: 10, hasEdit: false);
            await AssertLogsAsync(producer);
            await AssertLogsAsync(consumer);

            // No sentinel secret anywhere in either pool or in the exported archive bytes.
            var localArchive = Path.Combine(consumerFixture.ClientFolder, "scan.sbimg");
            Json(producer, "image", "export", image, "--to", localArchive, "--force");
            AssertArchiveHasNoSecrets(localArchive);
            await AssertPoolHasNoSecretsAsync(producer, "producer pool");
            await AssertPoolHasNoSecretsAsync(consumer, "consumer pool");
        }
        catch (Exception ex)
        {
            bodyFailure = ex;
            throw;
        }
        finally
        {
            // Cleanup problems are logged. They only fail the test when the body succeeded.
            Exception? cleanupFailure = null;
            try
            {
                var removed = producer.RunCli("image", "rm", image, "--format", "json");
                CheckOutput("producer image cleanup", removed.Out, removed.Err);
                var cleaned = removed.Exit == 0 || (removed.Exit == 1 && BranchKit.ErrorCode(removed.Out) == "image_not_found");
                if (!cleaned)
                {
                    cleanupFailure = new Xunit.Sdk.XunitException("The image cleanup failed: " + removed.Out + removed.Err);
                }
            }
#pragma warning disable CA1031 // A failed cleanup is recorded and never replaces the failure of the body.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                cleanupFailure = ex;
            }

            try
            {
                await consumerFixture.DisposeAsync();
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                cleanupFailure ??= ex;
            }

            if (cleanupFailure is not null)
            {
                output.WriteLine("cleanup failed: " + cleanupFailure.GetType().Name + ": " + cleanupFailure.Message);
                if (bodyFailure is null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
                }
            }
        }
    }

    private static string Version(JsonElement result) => Assert.IsType<string>(result.GetProperty("image").GetProperty("version").GetString());

    private static void AssertOnlyVersion(JsonElement list, string image, string expected)
    {
        var row = Assert.Single(list.GetProperty("versions").EnumerateArray(), entry => entry.GetProperty("name").GetString() == image);
        Assert.Equal(expected, row.GetProperty("version").GetString());
        Assert.True(row.GetProperty("current").GetBoolean());
    }

    private static async Task AssertRowsAsync(BranchKit kit, int masked, bool hasEdit)
    {
        await using var connection = await kit.ConnectAsync(Branch);
        Assert.Equal(masked + (hasEdit ? 1 : 0), await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item"));
        Assert.Equal(masked, await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item WHERE Name = N'masked'"));
        Assert.Equal(hasEdit ? 1 : 0, await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item WHERE Id = 1000 AND Name = N'local edit'"));
    }

    private static async Task WriteEditAsync(BranchKit kit)
    {
        await using var connection = await kit.ConnectAsync(Branch);
        await BranchKit.ExecuteAsync(connection, Edit);
    }

    private async Task AssertManifestAsync(EngineWorld world, string directory) =>
        Assert.Equal("backup", BranchKit.Parse(await PoolTextAsync(world, "manifest", $"cat {directory}/manifest.json"))
            .GetProperty("sourceType").GetString());

    private async Task<string> PoolTextAsync(EngineWorld world, string label, string script)
    {
        var run = await EngineWorld.DockerAsync("exec", world.EngineName, "sh", "-c", script);
        CheckOutput(label, run.StdOut, run.StdErr);
        Assert.Equal(0, run.ExitCode);
        return run.StdOut.Trim();
    }

    private async Task AssertLogsAsync(EngineWorld world)
    {
        var run = await EngineWorld.DockerAsync("logs", world.EngineName);
        CheckOutput("engine container log", run.StdOut, run.StdErr);
        Assert.Equal(0, run.ExitCode);
        // SQL Server may write its error log as UTF-16. Drop NUL bytes before searching for the ASCII credentials.
        var errorLog = await PoolTextAsync(world, "SQL Server error log", "cat /var/opt/mssql/log/errorlog");
        AssertNoSecrets("SQL Server error log", errorLog.Replace("\0", "", StringComparison.Ordinal));
    }

    private string[] Sentinels()
    {
        var wrongSignature = fixture.WrongSasToken.Split("&sig=", StringSplitOptions.None)[^1];
        return [.. new[] { fixture.S3KeyId, fixture.S3Secret, fixture.WrongS3Secret, fixture.SasToken,
            fixture.SasSignature, Uri.EscapeDataString(fixture.SasSignature), fixture.WrongSasToken,
            wrongSignature, Uri.UnescapeDataString(wrongSignature) }.Distinct(StringComparer.Ordinal)];
    }

    private void AssertArchiveHasNoSecrets(string path)
    {
        var raw = File.ReadAllBytes(path);
        var texts = new List<byte[]> { raw };
        try
        {
            using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress);
            using var plain = new MemoryStream();
            gzip.CopyTo(plain);
            texts.Add(plain.ToArray());
        }
        catch (InvalidDataException)
        {
            // Not compressed: the raw bytes were scanned.
        }

        foreach (var secret in Sentinels())
        {
            var needle = System.Text.Encoding.UTF8.GetBytes(secret);
            foreach (var bytes in texts)
            {
                Assert.False(bytes.AsSpan().IndexOf(needle) >= 0, "A storage secret leaked into the exported archive.");
            }
        }
    }

    /// <summary>
    /// Greps the whole pool of one engine for every secret. The patterns go in on stdin, never in the child's argv.
    /// As root, so no file hides behind a permission error. Exit 1 is no hit; 0 is a hit; anything else is an error.
    /// </summary>
    private async Task AssertPoolHasNoSecretsAsync(EngineWorld world, string label)
    {
        var start = new System.Diagnostics.ProcessStartInfo("docker")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "exec", "-i", "-u", "0", world.EngineName, "sh", "-c", "grep -rlF -f - /pool" })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        await process.StandardInput.WriteAsync(string.Join('\n', Sentinels()) + "\n");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var files = await stdout;
        var errors = await stderr;
        Assert.True(process.ExitCode == 1, $"{label}: grep exit {process.ExitCode}; files with a secret: {files}; errors: {errors}");
    }

    private void CheckOutput(string label, string stdout, string stderr)
    {
        AssertNoSecrets(label + " stdout", stdout);
        AssertNoSecrets(label + " stderr", stderr);
    }

    private void AssertNoSecrets(string label, string text)
    {
        var wrongSignature = fixture.WrongSasToken.Split("&sig=", StringSplitOptions.None)[^1];
        foreach (var secret in new[] { fixture.S3KeyId, fixture.S3Secret, fixture.WrongS3Secret, fixture.SasToken,
            fixture.SasSignature, Uri.EscapeDataString(fixture.SasSignature), fixture.WrongSasToken,
            wrongSignature, Uri.UnescapeDataString(wrongSignature) })
        {
            Assert.False(text.Contains(secret, StringComparison.Ordinal), $"A storage secret leaked into {label}.");
        }
    }
}
