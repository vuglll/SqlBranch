using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

public sealed class ImageVersionsListTests
{
    private const string V1 = "shop@20261201T020000000Z";
    private const string V2 = "shop@20261202T020000000Z";

    private static UpgradeWorld Refreshed()
    {
        var pool = new UpgradeWorld();
        pool.AddImage("shop");
        pool.World.Host.ImageFolders.Add("shop");
        pool.Images["shop"] = pool.Images["shop"] with { Bytes = 8192 };
        pool.AddBranch("a");
        pool.AddBranch("b");
        pool.AddBranch("c");
        Format2Pool.Apply(pool.World);
        pool.SetVersions("shop", V2, (V1, 8192), (V2, 4096));
        pool.SetBase("a", V1, true);
        pool.SetBase("b", V2, true);
        pool.SetBase("c", V2, true);
        return pool;
    }

    private static JsonElement Rows(UpgradeWorld pool, out JsonDocument doc)
    {
        var run = pool.Run("image", "list", "--versions", "--format", "json");
        Assert.True(run.Exit == 0, run.Out + run.Err);
        doc = JsonDocument.Parse(run.Out);
        return doc.RootElement.GetProperty("versions");
    }

    [Fact]
    public void Two_versions_of_shop()
    {
        var pool = Refreshed();
        var rows = Rows(pool, out var doc);
        using (doc)
        {
            Assert.Collection(rows.EnumerateArray(),
                row =>
                {
                    Assert.Equal(V2, row.GetProperty("version").GetString());
                    Assert.True(row.GetProperty("current").GetBoolean());
                    Assert.Equal(2, row.GetProperty("branches").GetInt32());
                    Assert.Equal(4096, row.GetProperty("sizeBytes").GetInt64());
                },
                row =>
                {
                    Assert.Equal(V1, row.GetProperty("version").GetString());
                    Assert.False(row.GetProperty("current").GetBoolean());
                    Assert.Equal(1, row.GetProperty("branches").GetInt32());
                    Assert.Equal(8192, row.GetProperty("sizeBytes").GetInt64());
                });
        }

        var text = pool.Run("image", "list", "--versions");
        Assert.Equal(0, text.Exit);
        var cells = text.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Collection(cells,
            row =>
            {
                Assert.Equal(["shop", V2, "yes"], row[..3]);
                Assert.Equal("2", row[^2]);
            },
            row =>
            {
                Assert.Equal(["shop", V1, "no"], row[..3]);
                Assert.Equal("1", row[^2]);
            });
    }

    [Fact]
    public void Ordinary_list_after_a_refresh()
    {
        var pool = Refreshed();
        var run = pool.Run("image", "list", "--format", "json");
        Assert.True(run.Exit == 0, run.Out + run.Err);
        using var doc = JsonDocument.Parse(run.Out);
        var image = Assert.Single(doc.RootElement.GetProperty("images").EnumerateArray());
        Assert.Equal("shop", image.GetProperty("name").GetString());
        Assert.Equal(V2, image.GetProperty("version").GetString());
        Assert.Equal(3, image.GetProperty("branches").GetInt32());

        var status = pool.Run("status", "--format", "json");
        Assert.True(status.Exit == 0, status.Out + status.Err);
        using var statusDoc = JsonDocument.Parse(status.Out);
        Assert.Equal(1, statusDoc.RootElement.GetProperty("images").GetInt32());
    }

    [Fact]
    public void Ordinary_list_warns_once_when_the_current_manifest_is_missing()
    {
        var pool = Refreshed();
        Assert.True(pool.VersionManifests.Remove(("shop", $"versions/{V2}")));

        var ordinary = pool.Run("image", "list");

        Assert.Equal(0, ordinary.Exit);
        var warning = Assert.Single(ordinary.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("The current version of the image shop has no readable manifest", warning, StringComparison.Ordinal);
        Assert.Contains("No images", ordinary.Out, StringComparison.Ordinal);

        var versions = pool.Run("image", "list", "--versions");
        Assert.Equal(0, versions.Exit);
        Assert.Contains($"The version {V2} of the image shop has no readable manifest, so its size is shown as 0.", versions.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void List_the_first_version_in_JSON()
    {
        var pool = new UpgradeWorld();
        pool.AddImage("shop");
        pool.Images["shop"] = pool.Images["shop"] with { Bytes = 8192 };
        Format2Pool.Apply(pool.World);
        pool.SetVersions("shop", "shop@20261119T020000000Z", ("shop@20261119T020000000Z", 8192));

        var run = pool.Run("image", "list", "--versions", "--format", "json");
        Assert.True(run.Exit == 0, run.Out + run.Err);
        using var doc = JsonDocument.Parse(run.Out);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            """[{"name":"shop","version":"shop@20261119T020000000Z","current":true,"sizeBytes":8192,"branches":0,"catalogReadable":true}]""",
            doc.RootElement.GetProperty("versions").GetRawText().ReplaceLineEndings("").Replace(" ", "", StringComparison.Ordinal));
    }

    [Fact]
    public void Images_without_a_readable_version_list()
    {
        var pool = new UpgradeWorld();
        pool.AddImage("crm");
        pool.AddImage("old");
        pool.AddBranch("legacy", "crm");
        pool.AddBranch("another", "old");
        Format2Pool.Apply(pool.World);
        pool.Images["old"] = pool.Images["old"] with { CatalogBase64 = Convert.ToBase64String("{"u8) };
        var before = pool.Images.ToDictionary(i => i.Key, i => i.Value);
        var records = pool.Records.ToDictionary(r => r.Key, r => r.Value);

        var rows = Rows(pool, out var doc);
        using (doc)
        {
            Assert.Collection(rows.EnumerateArray(),
                row =>
                {
                    Assert.Equal("crm", row.GetProperty("name").GetString());
                    Assert.Equal(JsonValueKind.Null, row.GetProperty("version").ValueKind);
                    Assert.True(row.GetProperty("current").GetBoolean());
                    Assert.True(row.GetProperty("catalogReadable").GetBoolean());
                },
                row =>
                {
                    Assert.Equal("old", row.GetProperty("name").GetString());
                    Assert.Equal(JsonValueKind.Null, row.GetProperty("version").ValueKind);
                    Assert.False(row.GetProperty("current").GetBoolean());
                    Assert.False(row.GetProperty("catalogReadable").GetBoolean());
                });
        }

        Assert.Equal(before, pool.Images);
        Assert.Equal(records, pool.Records);
        Assert.Empty(pool.Writes);
        Assert.Empty(pool.DeletedFiles);
        Assert.Empty(pool.World.Connector.Statements);
        Assert.Empty(pool.World.Runtime.StreamExecs);
        Assert.Empty(pool.World.Runtime.Copies);
    }

    [Fact]
    public void Legacy_records_count_on_the_first_version()
    {
        var pool = Refreshed();
        pool.AddBranch("old-style");
        pool.AddBranch("older", "shop", DateTimeOffset.UnixEpoch);

        var rows = Rows(pool, out var doc);
        using (doc)
        {
            var counts = rows.EnumerateArray().ToDictionary(r => r.GetProperty("version").GetString()!, r => r.GetProperty("branches").GetInt32());
            Assert.Equal(2, counts[V1]);
            Assert.Equal(2, counts[V2]);
        }
    }

    [Fact]
    public void The_listing_takes_no_lock_and_writes_nothing()
    {
        var pool = Refreshed();
        var images = pool.Images.ToDictionary(i => i.Key, i => i.Value);
        var records = pool.Records.ToDictionary(r => r.Key, r => r.Value);

        Assert.Equal(0, pool.Run("image", "list", "--versions", "--format", "json").Exit);

        Assert.Empty(pool.World.Connector.TakenLocks);
        Assert.Empty(pool.World.Connector.HeldLocks);
        Assert.Empty(pool.World.Connector.Statements);
        Assert.Empty(pool.Writes);
        Assert.Empty(pool.DeletedFiles);
        Assert.Empty(pool.World.Runtime.StreamExecs);
        Assert.Empty(pool.World.Runtime.Copies);
        Assert.Equal(images, pool.Images);
        Assert.Equal(records, pool.Records);
        Assert.All(pool.Scripts, script => Assert.True(script == EngineCredentials.RereadScript || script.Contains("SQLBRANCH_POOLFORMAT", StringComparison.Ordinal) ||
            script.StartsWith("if [ -f /pool/engine/credentials.json", StringComparison.Ordinal) || script.Contains("/pool/images/", StringComparison.Ordinal) && !script.Contains("base64 -d", StringComparison.Ordinal), script));
    }
}
