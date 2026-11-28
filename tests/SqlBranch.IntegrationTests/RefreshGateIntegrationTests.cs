using System.Text.Json;
using SqlBranch.Core.Engine;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class RefreshGateIntegrationTests(ITestOutputHelper output)
{
    [IntegrationFact]
    public async Task Replacement_on_a_format_1_pool()
    {
        await using var world = new EngineWorld(keepFormat1: true);
        var files = Directory.CreateTempSubdirectory("sqlbranch-it-refresh-gate-");
        try
        {
            Json(world.RunCli("init", "--format", "json"));
            await using var session = await new SqlClientEngineConnector()
                .ConnectAsync(world.Endpoint, world.Password, CancellationToken.None);
            await session.ExecuteAsync("CREATE DATABASE [Shop];", CancellationToken.None);
            await session.ExecuteAsync("BACKUP DATABASE [Shop] TO DISK = N'/tmp/shop.bak' WITH INIT;", CancellationToken.None);
            await session.ExecuteAsync("DROP DATABASE [Shop];", CancellationToken.None);

            var backup = Path.Combine(files.FullName, "shop.bak");
            var copy = await EngineWorld.DockerAsync("cp", $"{world.EngineName}:/tmp/shop.bak", backup);
            Assert.True(copy.ExitCode == 0, copy.StdErr);
            Json(world.RunCli("image", "build", "shop", "--from-bak", backup, "--format", "json"));
            var next = Path.Combine(files.FullName, "next.bak");
            File.Copy(backup, next);
            var before = Json(world.RunCli("image", "list", "--format", "json")).GetProperty("images");
            const string restoreCount = "SELECT COUNT(*) FROM msdb.dbo.restorehistory;";
            var restores = await session.ScalarAsync(restoreCount, CancellationToken.None);

            var error = Json(world.RunCli("image", "build", "shop", "--from-bak", next, "--replace", "--format", "json"), 3)
                .GetProperty("error");

            Assert.Equal("pool_upgrade_required", error.GetProperty("code").GetString());
            Assert.Contains("sqlbranch pool upgrade --yes", error.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.Contains("SqlBranch 0.2.x tools cannot use an upgraded pool", error.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.Equal(restores, await session.ScalarAsync(restoreCount, CancellationToken.None));
            Assert.Equal(1, Json(world.RunCli("status", "--format", "json")).GetProperty("poolFormat").GetInt32());
            var after = Json(world.RunCli("image", "list", "--format", "json")).GetProperty("images");
            Assert.Equal(before.GetRawText(), after.GetRawText());
        }
        finally
        {
            files.Delete(recursive: true);
        }
    }

    private JsonElement Json((int Exit, string Out, string Err, TimeSpan Elapsed) run, int expectedExit = 0)
    {
        output.WriteLine(run.Out + run.Err);
        Assert.True(run.Exit == expectedExit, run.Out + run.Err);
        using var document = JsonDocument.Parse(run.Out);
        return document.RootElement.Clone();
    }
}
