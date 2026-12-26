using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Secrets;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>One engine of the given SQL Server version for the tests of <c>branch snapshot</c>.</summary>
public abstract class SnapshotFixture(string engineImage) : ImageEngineFixture
{
    protected override EngineWorld NewWorld()
    {
        var world = new EngineWorld("6GB");
        world.Environment["SQLBRANCH_ENGINE_IMAGE"] = engineImage;
        return world;
    }

    public const string Image2025 = "mcr.microsoft.com/mssql/server:2025-latest";
}

public sealed class SnapshotFixture2022() : SnapshotFixture(EngineWorld.EngineImage);

public sealed class SnapshotFixture2025() : SnapshotFixture(Image2025);

/// <summary>Branches, images and checks of the snapshot tests. What it makes is removed when it is disposed.</summary>
internal sealed class SnapshotKit(ImageEngineFixture fixture, ITestOutputHelper output) : IAsyncDisposable
{
    private readonly List<string> _branches = [];
    private readonly List<string> _images = [];

    public BranchKit Kit { get; } = new(fixture, output);

    public EngineWorld World => Kit.World;

    public static string Name(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    /// <summary>A new branch of the image <c>shop</c>, which holds 100 rows in <c>dbo.Item</c>.</summary>
    public async Task<string> BranchAsync(string from = "shop")
    {
        if (from == "shop")
        {
            await Kit.EnsureImageAsync("shop");
        }

        var name = Name("s");
        _branches.Add(name);
        await Kit.CreateAsync(name, from);
        return name;
    }

    public string NewImage()
    {
        var name = Name("base");
        _images.Add(name);
        return name;
    }

    public (int Exit, string Out, string Err, TimeSpan Elapsed) Snapshot(string branch, string image)
    {
        var run = World.RunCli("branch", "snapshot", branch, "--as", image, "--format", "json");
        output.WriteLine($"snapshot of {branch} took {run.Elapsed.TotalSeconds:0.0} s: {run.Out}{run.Err}");
        return run;
    }

    public JsonElement SnapshotOk(string branch, string image)
    {
        var run = Snapshot(branch, image);
        Assert.True(run.Exit == 0, run.Out + run.Err);
        return BranchKit.Parse(run.Out).GetProperty("image");
    }

    public bool Listed(string image)
    {
        var list = World.RunCli("image", "list", "--format", "json");
        Assert.True(list.Exit == 0, list.Out + list.Err);
        return BranchKit.Parse(list.Out).GetProperty("images").EnumerateArray().Any(i => i.GetProperty("name").GetString() == image);
    }

    public async Task SqlAsync(string database, params string[] statements)
    {
        await using var connection = await Kit.ConnectAsync(database);
        foreach (var statement in statements)
        {
            await BranchKit.ExecuteAsync(connection, statement);
        }
    }

    public async Task<long> CountAsync(string database, string sql)
    {
        await using var connection = await Kit.ConnectAsync(database);
        return await BranchKit.CountAsync(connection, sql);
    }

    public async Task<string> TextAsync(string database, string sql)
    {
        await using var connection = await Kit.ConnectAsync(database);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>
    /// With <c>NO_INFOMSGS</c> only errors come back, and they fail the command. On a plain pool folder the sparse snapshot
    /// CHECKDB reads by default cannot be made (docs/branches.md), so it checks the live database under locks there.
    /// </summary>
    public async Task CheckDbAsync(string database)
    {
        var tablock = EngineWorld.PlainRequested ? ", TABLOCK" : string.Empty;
        await SqlAsync("master", $"DBCC CHECKDB ([{database}]) WITH NO_INFOMSGS, ALL_ERRORMSGS{tablock}");
        output.WriteLine($"DBCC CHECKDB of {database}: no errors.");
    }

    /// <summary>Online, not paused, and a row can be written.</summary>
    public async Task AssertUsableAsync(string branch)
    {
        Assert.Equal("ONLINE", await TextAsync("master", $"SELECT state_desc FROM sys.databases WHERE name = N'{branch}'"));
        Assert.Equal(0, await CountAsync("master",
            $"SELECT COUNT(*) FROM sys.databases WHERE name = N'{branch}' AND DATABASEPROPERTYEX(name, 'IsDatabaseSuspendedForSnapshotBackup') = 1"));
        await SqlAsync(branch, "INSERT dbo.Item (Id, Name) SELECT MAX(Id) + 1, N'after' FROM dbo.Item");
    }

    /// <summary>The builder of the command, for a test that acts between two of its steps.</summary>
    public async Task<ImageBuildResult> BuildAsync(string branch, string image, Func<string, Task> afterStep)
    {
        var builder = new ImageBuilder(World.Runtime, new SqlClientEngineConnector(), new SecretRedactor(), World.EngineName)
        {
            AfterStep = (step, _) => afterStep(step),
        };
        var pool = await World.FindPoolAsync();
        return await builder.BuildAsync(pool, World.Port, ImageBuildRequest.Snapshot(branch, image), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var branch in Enumerable.Reverse(_branches))
        {
            await Kit.DropBranchAsync(branch);
        }

        foreach (var image in _images)
        {
            var removed = World.RunCli("image", "rm", image, "--force");
            output.WriteLine($"cleanup: image rm {image} exited {removed.Exit}");
        }
    }
}
