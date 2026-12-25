using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

/// <summary>Task 4.4: <c>status</c> reports interrupted version work on a format-2 pool (design D5).</summary>
public sealed class StatusVersionLeftoverTests
{
    private const string First = "shop@20261201T020000000Z";
    private const string Second = "shop@20261202T020000000Z";
    private const string Third = "shop@20261203T020000000Z";

    private readonly CliWorld _world = new();
    private readonly Format2Pool.ImageFiles _files = new();

    public StatusVersionLeftoverTests()
    {
        _world.WithEngine();
        Format2Pool.Apply(_world);
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            return (script.Contains("SQLBRANCH_CATALOGFILE=", StringComparison.Ordinal) ? _files.Apply(script) : null) ?? inner(container, command);
        };
    }

    private static ImageManifest Manifest(string name) => ArchiveCrafter.Manifest(name, new ImageFile("old", "old.mdf", "data", 42));

    private JsonElement Status(out int exit)
    {
        var run = _world.Run("status", "--format", "json");
        exit = run.Exit;
        return JsonDocument.Parse(run.Out).RootElement;
    }

    private static (string Kind, string Name)[] Mismatches(JsonElement json) =>
        [.. json.GetProperty("mismatches").EnumerateArray().Select(m => (m.GetProperty("kind").GetString()!, m.GetProperty("name").GetString()!))];

    [Fact]
    public void Interrupted_version_operations()
    {
        _files.AddVersion(Manifest("shop"), First);
        _world.Host.VersionFolders.Add(("shop", Second));
        _files.AddVersion(Manifest("crm"), "crm@20261201T020000000Z");
        _files.AddVersion(Manifest("crm"), "crm@20261202T020000000Z");
        _files.Text[ImageCatalogFile.Path("crm")] = new ImageCatalogFile("crm", "crm@20261202T020000000Z",
            [new ImageVersionRef("crm@20261202T020000000Z", "versions/crm@20261202T020000000Z")]).ToJson();
        _world.Host.VersionFolders.Add(("crm", "crm@20261201T020000000Z"));

        var json = Status(out var exit);

        Assert.Equal(1, exit);
        Assert.Equal(1, _world.Connector.SessionsOpened);
        Assert.Equal(0, _world.Connector.KeptSessions);
        Assert.Equal([("pruned_version", "crm"), ("unpublished_version", "shop")], Mismatches(json));
        var shop = json.GetProperty("mismatches").EnumerateArray().Last().GetProperty("message").GetString();
        Assert.Contains($"/pool/images/shop/versions/{Second}", shop, StringComparison.Ordinal);
    }

    [Fact]
    public void Leftover_kind_after_a_later_publication()
    {
        _files.AddVersion(Manifest("shop"), First);
        _files.AddVersion(Manifest("shop"), Third);
        _world.Host.VersionFolders.Add(("shop", Second));

        var json = Status(out var exit);

        Assert.Equal(1, exit);
        Assert.Equal([("pruned_version", "shop")], Mismatches(json));
    }

    [Fact]
    public void A_listed_version_and_an_unrelated_folder_are_not_leftovers()
    {
        _files.AddVersion(Manifest("shop"), First);
        _files.AddVersion(Manifest("shop"), Second);
        _world.Host.VersionFolders.Add(("shop", Second));
        _world.Host.VersionFolders.Add(("shop", "notes"));

        _ = Status(out var exit);

        Assert.Equal(0, exit);
    }

    [Fact]
    public void Publication_still_running()
    {
        _files.AddVersion(Manifest("shop"), First);
        _world.Host.BuildFolders.Add("b42");
        _world.Host.VersionFolders.Add(("shop", Second));
        _world.Connector.HeldLocks.Add(EngineLocks.Build("b42"));
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));

        var json = Status(out var exit);

        Assert.Equal(0, exit);
        Assert.Empty(Mismatches(json));
        var progress = json.GetProperty("inProgress").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("image build b42 is running", progress);
        Assert.Contains(progress, p => p!.StartsWith("image shop is being changed", StringComparison.Ordinal));
    }

    [Fact]
    public void Catalog_temporary_file_left_by_a_publication()
    {
        _files.AddVersion(Manifest("shop"), First);
        _world.Host.UpgradeTemporaryFiles.Add("/pool/images/shop/catalog.json.new");

        var json = Status(out var exit);

        Assert.Equal(1, exit);
        Assert.Equal([("catalog_temporary", "shop")], Mismatches(json));
        Assert.Contains("/pool/images/shop/catalog.json.new", json.GetProperty("mismatches")[0].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_crashed_replacement_after_sealing_leaves_a_build_folder_and_no_new_version()
    {
        _files.AddVersion(Manifest("shop"), First);
        _world.Host.BuildFolders.Add("b42");

        var json = Status(out var exit);

        Assert.Equal(1, exit);
        Assert.Equal([("build_folder", "/pool/build/b42")], Mismatches(json));
    }

    [Fact]
    public void First_version_files_left_by_an_interrupted_prune_are_pruned_version()
    {
        _files.AddVersion(Manifest("shop"), First);
        _files.AddVersion(Manifest("shop"), Second);
        _files.Text[ImageCatalogFile.Path("shop")] = new ImageCatalogFile("shop", Second, [new ImageVersionRef(Second, $"versions/{Second}")]).ToJson();
        _world.Host.TopManifests.Add("shop");

        var json = Status(out var exit);

        Assert.Equal(1, exit);
        Assert.Equal([("pruned_version", "shop")], Mismatches(json));
    }
}
