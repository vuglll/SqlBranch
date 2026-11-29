using System.Text.Json;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

public sealed class BranchOutdatedTests
{
    private const string V1 = "shop@20261201T020000000Z";
    private const string V2 = "shop@20261202T020000000Z";

    private static UpgradeWorld Pool(bool format2 = true)
    {
        var pool = new UpgradeWorld();
        pool.AddImage("shop");
        if (format2)
        {
            Format2Pool.Apply(pool.World);
        }

        return pool;
    }

    private static Dictionary<string, (bool? Outdated, bool Removed, string? State, string? Version)> List(UpgradeWorld pool, out string text)
    {
        var run = pool.Run("branch", "list", "--format", "json");
        Assert.True(run.Exit == 0, run.Out + run.Err);
        using var doc = JsonDocument.Parse(run.Out);
        var result = doc.RootElement.GetProperty("branches").EnumerateArray().ToDictionary(
            b => b.GetProperty("name").GetString()!,
            b => (b.GetProperty("outdated").ValueKind == JsonValueKind.Null ? (bool?)null : b.GetProperty("outdated").GetBoolean(),
                b.GetProperty("imageRemoved").GetBoolean(), b.GetProperty("state").GetString(), b.GetProperty("imageVersion").GetString()));
        text = pool.Run("branch", "list").Out;
        return result;
    }

    [Fact]
    public void Pinned_current_pinned_older_removed_unknown_legacy_and_removed_before_the_upgrade_rows()
    {
        var pool = Pool();
        foreach (var name in new[] { "cur", "old", "gone", "unknown", "legacy", "predates" })
        {
            pool.AddBranch(name);
        }

        pool.SetVersions("shop", V2, (V1, 8192), (V2, 4096));
        pool.SetBase("cur", V2, true);
        pool.SetBase("old", V1, true);
        pool.SetBase("gone", "shop@20261101T020000000Z", true);
        pool.SetBase("unknown", null, false);
        pool.SetBase("predates", null, true);

        var rows = List(pool, out var text);

        Assert.Equal(false, rows["cur"].Outdated);
        Assert.Equal(true, rows["old"].Outdated);
        Assert.Null(rows["gone"].Outdated);
        Assert.True(rows["gone"].Removed);
        Assert.Null(rows["unknown"].Outdated);
        Assert.Null(rows["predates"].Outdated);
        Assert.Null(rows["legacy"].Outdated);
        var behind = text.Split('\n').Where(l => l.Contains("(behind)", StringComparison.Ordinal)).ToList();
        Assert.Equal("old", Assert.Single(behind).Split(' ')[0]);
    }

    [Fact]
    public void Branch_created_before_an_upgrade_after_the_first_refresh()
    {
        var pool = Pool(format2: false);
        pool.AddBranch("dev1");
        pool.World.Connector.RowsHandler = (_, _) =>
        [
            new Dictionary<string, object?>
            {
                ["name"] = "dev1",
                ["state"] = "ONLINE",
                ["file_name"] = "/pool/branches/dev1/data/shop.mdf",
            },
        ];
        pool.World.Clock = new UpgradeClock();
        var upgrade = pool.Run("pool", "upgrade", "--yes");
        Assert.True(upgrade.Exit == 0, upgrade.Out + upgrade.Err);
        const string pinned = "shop@20261201T090000000Z";
        Assert.Equal(pinned, pool.RecordOf("dev1").ImageVersion);

        pool.SetVersions("shop", V2, (pinned, 8192), (V2, 4096));
        var create = pool.Run("branch", "create", "dev2", "--from", "shop");
        Assert.True(create.Exit == 0, create.Out + create.Err);

        var rows = List(pool, out _);

        Assert.True(rows["dev1"].Outdated);
        Assert.False(rows["dev1"].Removed);
        Assert.Equal("online", rows["dev1"].State);
        Assert.Equal(pinned, rows["dev1"].Version);
        Assert.False(rows["dev2"].Outdated);
        Assert.Equal(V2, rows["dev2"].Version);
    }

    private sealed class UpgradeClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public void Behind_marker_for_a_removed_base()
    {
        var pool = Pool();
        pool.AddBranch("dev1");
        pool.SetVersions("shop", V2, (V2, 4096));
        pool.SetBase("dev1", V1, true);

        var rows = List(pool, out var text);

        Assert.True(rows["dev1"].Removed);
        Assert.Null(rows["dev1"].Outdated);
        Assert.DoesNotContain("(behind)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Behind_marker_on_a_format_1_pool()
    {
        var pool = Pool(format2: false);
        pool.AddBranch("dev1");

        var rows = List(pool, out var text);

        Assert.Null(rows["dev1"].Outdated);
        Assert.DoesNotContain("(behind)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Outdated_does_not_depend_on_an_unreadable_catalog()
    {
        var pool = Pool();
        pool.AddBranch("dev1");
        pool.SetBase("dev1", V1, true);
        pool.Images["shop"] = pool.Images["shop"] with { CatalogBase64 = Convert.ToBase64String("{"u8) };

        var rows = List(pool, out _);

        Assert.Null(rows["dev1"].Outdated);
    }
}
