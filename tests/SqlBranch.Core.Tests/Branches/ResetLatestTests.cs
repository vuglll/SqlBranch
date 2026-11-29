using System.Text.Json;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Branches;

/// <summary>Tasks 6.1 and 6.2: <c>branch reset --latest</c> (design D10) and the binding of legacy branch records, on fakes.</summary>
public sealed class ResetLatestTests
{
    private const string Old = "shop@20261201T090000000Z";
    private const string New = "shop@20261203T020000000Z";
    private const long GiB = 1L << 30;

    private readonly BranchWorld _w = new();

    /// <summary>Old is the legacy "." entry, New the current version in its own folder.</summary>
    private void TwoVersions(bool keepFirst = true)
    {
        Format2Pool.Apply(_w.World);
        ImageVersionRef[] versions = keepFirst
            ? [new ImageVersionRef(Old, "."), new ImageVersionRef(New, $"versions/{New}")]
            : [new ImageVersionRef(New, $"versions/{New}")];
        _w.Catalog = new ImageCatalogFile("shop", New, versions).ToJson();
    }

    private (int Exit, JsonElement Json, string Out) Run(params string[] args)
    {
        var run = _w.Run([.. args, "--format", "json"]);
        return (run.Exit, JsonDocument.Parse(run.Out).RootElement, run.Out);
    }

    private bool Changed() => _w.Ran("DROP DATABASE") || _w.Ran("SINGLE_USER") || _w.Ran("/next") || _w.Ran("FOR ATTACH") || _w.Ran("base64 -d");

    private static string Error(JsonElement json) => json.GetProperty("error").GetProperty("code").GetString()!;

    private static string Message(JsonElement json) => json.GetProperty("error").GetProperty("message").GetString()!;

    private void FailAttach(bool fail) => _w.OnStatement = sql =>
    {
        if (fail && sql.StartsWith("CREATE DATABASE", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The attach failed.");
        }
    };

    [Fact]
    public void Latest_moves_to_the_current_version_and_records_it()
    {
        TwoVersions();
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(0, run.Exit);
        Assert.Equal(New, run.Json.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.Equal(New, _w.RecordOf("dev1").ImageVersion);
        Assert.True(_w.RecordOf("dev1").BaseKnown);
        Assert.True(_w.Ran($"'/pool/images/shop/versions/{New}/data/Shop.mdf'"));
    }

    [Fact]
    public void Latest_adopts_an_image_written_in_the_legacy_layout()
    {
        Format2Pool.Apply(_w.World);
        _w.World.Clock = new AdvancingClock();
        _w.AddBranch("dev1");
        var files = new Format2Pool.ImageFiles();
        files.Text[ImagePaths.Manifest("shop")] = _w.Manifest.ToJson();
        var inner = _w.World.Runtime.ExecHandler;
        _w.World.Runtime.ExecHandler = (container, command) =>
            (command.Count >= 3 ? files.Apply(command[2]) : null) ?? inner(container, command);

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.True(run.Exit == 0, run.Out);
        const string adopted = "shop@20261203T000000000Z";
        Assert.Equal(adopted, files.Text[ImageVersions.IdFile("shop")]);
        var catalog = ImageCatalogFile.TryParse(files.Text[ImageCatalogFile.Path("shop")])!;
        Assert.Equal(adopted, catalog.Current);
        Assert.Equal(new ImageVersionRef(adopted, "."), Assert.Single(catalog.Versions));
        Assert.Equal(adopted, run.Json.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.Equal(adopted, _w.RecordOf("dev1").ImageVersion);
        Assert.True(_w.RecordOf("dev1").BaseKnown);
        Assert.True(_w.Ran("'/pool/images/shop/data/Shop.mdf'"));
    }

    [Fact]
    public void Plain_reset_after_a_refresh_keeps_its_base()
    {
        TwoVersions();
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);

        var run = Run("branch", "reset", "dev1");

        Assert.Equal(0, run.Exit);
        Assert.Equal(Old, run.Json.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.True(_w.Ran("'/pool/images/shop/data/Shop.mdf'"));
    }

    [Fact]
    public void Latest_keeps_the_copy_policy_labels_and_expiry()
    {
        TwoVersions();
        _w.AddBranch("bench1", mode: "copy", explicitCopy: true, imageVersion: Old, baseKnown: true);
        var expiry = _w.RecordOf("bench1").CreatedAt.AddHours(2);
        _w.Records["bench1"] = (_w.RecordOf("bench1") with
        {
            Ephemeral = true,
            ExpiresAt = expiry,
            Labels = new Dictionary<string, string> { ["team"] = "red" },
        }).ToJson();

        Assert.Equal(0, Run("branch", "reset", "bench1", "--latest").Exit);

        var record = _w.RecordOf("bench1");
        Assert.Equal("copy", record.CloneMode);
        Assert.True(record.ExplicitCopy);
        Assert.Equal("red", record.Labels["team"]);
        Assert.True(record.Ephemeral);
        Assert.Equal(expiry, record.ExpiresAt);
        Assert.Equal(New, record.ImageVersion);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(2)]
    public void Latest_reset_without_space_is_pool_full_and_changes_nothing(int oldGiB)
    {
        TwoVersions();
        _w.AddBranch("bench1", mode: "copy", explicitCopy: true, imageVersion: Old, baseKnown: true);
        _w.ImageOf(12 * GiB);
        _w.VersionManifest = _w.Manifest;
        _w.ImageOf(oldGiB * GiB);
        _w.FreeBytes = 4 * GiB;
        var before = _w.Records["bench1"];

        var run = Run("branch", "reset", "bench1", "--latest");

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", Error(run.Json));
        Assert.Contains("12 GiB", Message(run.Json), StringComparison.Ordinal);
        Assert.False(Changed(), string.Join('\n', _w.Timeline));
        Assert.Equal(before, _w.Records["bench1"]);
    }

    [Fact]
    public void Cannot_stage_latest_leaves_the_branch_on_its_old_base_and_removes_next()
    {
        TwoVersions();
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);
        _w.FailScript = script => script.Contains("cp --", StringComparison.Ordinal);
        var before = _w.Records["dev1"];

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(1, run.Exit);
        Assert.False(_w.Ran("DROP DATABASE"));
        Assert.True(_w.Ran("rm -rf '/pool/branches/dev1/next'"));
        Assert.Equal(before, _w.Records["dev1"]);
        Assert.Contains("dev1", _w.World.Connector.Databases.Keys);
    }

    [Fact]
    public void Attach_failing_after_the_drop_keeps_the_old_base_in_a_broken_record()
    {
        TwoVersions();
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);
        FailAttach(true);

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(1, run.Exit);
        Assert.Equal("broken", _w.RecordOf("dev1").State);
        Assert.Equal(Old, _w.RecordOf("dev1").ImageVersion);
        Assert.True(_w.RecordOf("dev1").BaseKnown);
        Assert.Contains("--latest", Message(run.Json), StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_retry_of_a_broken_latest_reset_keeps_the_old_base()
    {
        TwoVersions();
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);
        FailAttach(true);
        Assert.Equal(1, Run("branch", "reset", "dev1", "--latest").Exit);
        FailAttach(false);

        var run = Run("branch", "reset", "dev1");

        Assert.Equal(0, run.Exit);
        Assert.Equal(Old, run.Json.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.Null(_w.RecordOf("dev1").State);
    }

    [Fact]
    public void Latest_retry_of_a_broken_plain_reset_moves_to_the_current_version()
    {
        TwoVersions();
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);
        FailAttach(true);
        Assert.Equal(1, Run("branch", "reset", "dev1").Exit);
        FailAttach(false);

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(0, run.Exit);
        Assert.Equal(New, run.Json.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.Null(_w.RecordOf("dev1").State);
    }

    [Fact]
    public void Latest_without_a_current_version_is_image_not_found_before_anything_changes()
    {
        TwoVersions();
        _w.Catalog = Format2Pool.Catalog("shop", null);
        _w.AddBranch("dev1", imageVersion: Old, baseKnown: true);
        var before = _w.Records["dev1"];

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(1, run.Exit);
        Assert.Equal("image_not_found", Error(run.Json));
        Assert.False(Changed(), string.Join('\n', _w.Timeline));
        Assert.Equal(before, _w.Records["dev1"]);
        Assert.Contains("dev1", _w.World.Connector.Databases.Keys);
    }

    [Theory]
    [InlineData("removed-and-reused")]
    [InlineData("removed-before-upgrade")]
    [InlineData("unknown")]
    public void Latest_works_when_the_old_base_was_removed_or_is_unknown(string kind)
    {
        TwoVersions(keepFirst: false);
        switch (kind)
        {
            case "removed-and-reused": _w.AddBranch("dev1", imageVersion: Old, baseKnown: true); break;
            case "removed-before-upgrade": _w.AddBranch("dev1", imageVersion: null, baseKnown: true); break;
            default: _w.AddBranch("dev1", imageVersion: null, baseKnown: false); break;
        }

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(0, run.Exit);
        Assert.Equal(New, _w.RecordOf("dev1").ImageVersion);
        Assert.True(_w.RecordOf("dev1").BaseKnown);
    }

    [Theory]
    [InlineData("removed-and-reused")]
    [InlineData("unknown")]
    [InlineData("legacy-pruned")]
    public void A_removed_or_unknown_base_refusal_names_all_three_fixes(string kind)
    {
        TwoVersions(keepFirst: false);
        switch (kind)
        {
            case "removed-and-reused": _w.AddBranch("old1", imageVersion: Old, baseKnown: true); break;
            case "unknown": _w.AddBranch("old1", imageVersion: null, baseKnown: false); break;
            default: _w.AddBranch("old1"); break;
        }

        var before = _w.Records["old1"];
        var run = Run("branch", "reset", "old1");

        Assert.Equal(1, run.Exit);
        Assert.Equal("image_not_found", Error(run.Json));
        var message = Message(run.Json);
        Assert.Contains("old1", message, StringComparison.Ordinal);
        Assert.Contains("sqlbranch branch reset old1 --latest", message, StringComparison.Ordinal);
        Assert.Contains("sqlbranch branch rm old1", message, StringComparison.Ordinal);
        Assert.Contains("sqlbranch branch create", message, StringComparison.Ordinal);
        Assert.False(Changed(), string.Join('\n', _w.Timeline));
        Assert.Equal(before, _w.Records["old1"]);
    }

    [Fact]
    public void Reset_of_a_legacy_branch_after_a_refresh_binds_to_the_first_version()
    {
        TwoVersions();
        _w.AddBranch("dev8");

        var run = Run("branch", "reset", "dev8");

        Assert.Equal(0, run.Exit);
        Assert.Equal(Old, run.Json.GetProperty("branch").GetProperty("imageVersion").GetString());
        Assert.Equal(Old, _w.RecordOf("dev8").ImageVersion);
        Assert.True(_w.Ran("'/pool/images/shop/data/Shop.mdf'"));
        Assert.False(_w.Ran($"/versions/{New}/"));
    }

    [Fact]
    public void A_legacy_branch_created_before_the_first_version_was_built_has_an_unknown_base()
    {
        TwoVersions();
        _w.Manifest = _w.Manifest with { BuiltAt = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero) };
        _w.AddBranch("dev8");

        var run = Run("branch", "reset", "dev8");

        Assert.Equal(1, run.Exit);
        Assert.Equal("image_not_found", Error(run.Json));
        Assert.False(Changed());
    }

    [Fact]
    public void Latest_on_a_format_1_pool_is_refused_before_anything_changes()
    {
        _w.AddBranch("dev1");

        var run = Run("branch", "reset", "dev1", "--latest");

        Assert.Equal(3, run.Exit);
        Assert.False(Changed());
    }
}
