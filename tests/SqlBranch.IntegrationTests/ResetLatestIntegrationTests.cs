using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Configuration;
using SqlBranch.Core.Engine;
using SqlBranch.Testing;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// Tasks 6.1 and 6.3 on a format-2 pool (<c>SQLBRANCH_IT_POOL_FORMAT=2</c>): <c>branch reset --latest</c>, a plain reset after a
/// refresh and the fixture reset. The checks hold in both clone modes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ResetLatestIntegrationTests(ImageEngineFixture fixture, ITestOutputHelper output) : IClassFixture<ImageEngineFixture>
{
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
        return Json(World.RunCli([.. args]))
            .GetProperty("image").GetProperty("version").GetString()!;
    }

    private JsonElement Row(string branch) =>
        Json(World.RunCli("branch", "list", "--format", "json")).GetProperty("branches").EnumerateArray()
            .Single(b => b.GetProperty("name").GetString() == branch);

    private async Task<long> RowsAsync(string branch)
    {
        await using var connection = await Kit.ConnectAsync(branch);
        return await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item");
    }

    private async Task DeleteAllAsync(string branch)
    {
        await using var connection = await Kit.ConnectAsync(branch);
        await BranchKit.ExecuteAsync(connection, "DELETE dbo.Item");
    }

    [IntegrationFact]
    public async Task Plain_reset_after_a_refresh_keeps_its_base()
    {
        RequireFormat2();
        const string image = "rlplain";
        var first = await BuildAsync(image, "RlPlainOld", 3, replace: false);
        await Kit.CreateAsync("rlplain-dev", image);
        try
        {
            await DeleteAllAsync("rlplain-dev");
            var next = await BuildAsync(image, "RlPlainNew", 7, replace: true);
            Assert.NotEqual(first, next);

            var reset = Json(World.RunCli("branch", "reset", "rlplain-dev", "--format", "json"));

            Assert.Equal(first, reset.GetProperty("branch").GetProperty("imageVersion").GetString());
            Assert.Equal(3, await RowsAsync("rlplain-dev"));
            Assert.Equal(first, Row("rlplain-dev").GetProperty("imageVersion").GetString());
        }
        finally
        {
            await Kit.DropBranchAsync("rlplain-dev");
        }
    }

    [IntegrationFact]
    public async Task Name_reused_after_forced_removal()
    {
        RequireFormat2();
        const string image = "rlreuse";
        await BuildAsync(image, "RlReuseOld", 3, replace: false);
        await Kit.CreateAsync("rlreuse-dev", image);
        try
        {
            await DeleteAllAsync("rlreuse-dev");
            Json(World.RunCli("image", "rm", image, "--force", "--format", "json"));
            var reused = await BuildAsync(image, "RlReuseNew", 7, replace: false);

            var plain = Json(World.RunCli("branch", "reset", "rlreuse-dev", "--format", "json"), exit: 1);
            Assert.Equal("image_not_found", plain.GetProperty("error").GetProperty("code").GetString());
            Assert.Contains("sqlbranch branch reset rlreuse-dev --latest", plain.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.Equal(0, await RowsAsync("rlreuse-dev"));

            Json(World.RunCli("branch", "reset", "rlreuse-dev", "--latest", "--format", "json"));

            Assert.Equal(7, await RowsAsync("rlreuse-dev"));
            Assert.Equal(reused, Row("rlreuse-dev").GetProperty("imageVersion").GetString());
        }
        finally
        {
            await Kit.DropBranchAsync("rlreuse-dev");
        }
    }

    [IntegrationFact]
    public async Task Latest_keeps_the_copy_policy_and_labels()
    {
        RequireFormat2();
        const string image = "rlcopy";
        await BuildAsync(image, "RlCopyOld", 3, replace: false);
        await Kit.CreateAsync("rlcopy-bench", image, "--copy", "--label", "team=red");
        try
        {
            var next = await BuildAsync(image, "RlCopyNew", 7, replace: true);

            Json(World.RunCli("branch", "reset", "rlcopy-bench", "--latest", "--format", "json"));

            var row = Row("rlcopy-bench");
            Assert.Equal("copy", row.GetProperty("cloneMode").GetString());
            Assert.Equal("red", row.GetProperty("labels").GetProperty("team").GetString());
            Assert.False(row.GetProperty("ephemeral").GetBoolean());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("expiresAt").ValueKind);
            Assert.Equal(next, row.GetProperty("imageVersion").GetString());
            Assert.Equal(7, await RowsAsync("rlcopy-bench"));
        }
        finally
        {
            await Kit.DropBranchAsync("rlcopy-bench");
        }
    }

    [IntegrationFact]
    public async Task Fixture_reset_after_the_source_image_is_refreshed_stays_on_its_version()
    {
        RequireFormat2();
        const string image = "rlfixture";
        var first = await BuildAsync(image, "RlFixtureOld", 3, replace: false);
        var host = new FixtureHost(World.Runtime, new SqlClientEngineConnector(), World.Redactor,
            new SettingsSources { Environment = World.Environment, WorkingDirectory = fixture.ClientFolder, HomeDirectory = World.HomeDirectory },
            World.Paths, World.EngineName, World.PoolVolume, null);
        using var process = new FixtureProcess();
        await using var db = await SqlBranchDatabase.CreateAsync(image, new(), host, process, () => Guid.NewGuid().ToString("N")[..8]);
        await ExecuteAsync(db.ConnectionString, "DELETE dbo.Item");

        var next = await BuildAsync(image, "RlFixtureNew", 7, replace: true);
        await db.ResetAsync();

        Assert.Equal(3, await CountAsync(db.ConnectionString));
        Assert.Equal(first, Row(db.Name).GetProperty("imageVersion").GetString());
        await using var after = await SqlBranchDatabase.CreateAsync(image, new(), host, process, () => Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal(7, await CountAsync(after.ConnectionString));
        Assert.Equal(next, Row(after.Name).GetProperty("imageVersion").GetString());
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await BranchKit.ExecuteAsync(connection, sql);
    }

    private static async Task<long> CountAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        return await BranchKit.CountAsync(connection, "SELECT COUNT(*) FROM dbo.Item");
    }
}
