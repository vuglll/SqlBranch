using System.Text.Json;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

public class BranchSnapshotCommandTests
{
    private readonly SnapshotWorld _world = new();

    private (int Exit, string Out, string Err) Run(params string[] args) => _world.World.Run(args);

    [Fact]
    public void Snapshot_as_text()
    {
        var run = Run("branch", "snapshot", "dev1", "--as", "base1");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Image base1 is a snapshot of branch dev1.", run.Out, StringComparison.Ordinal);
        var warning = Assert.Single(run.Out.Split('\n'), line => line.Contains("masked", StringComparison.Ordinal));
        Assert.Contains("post-build scripts", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("built from", run.Out, StringComparison.Ordinal);
        Assert.Empty(run.Err);
    }

    [Fact]
    public void Snapshot_in_json()
    {
        var run = Run("branch", "snapshot", "dev1", "--as", "base1", "--format", "json");

        Assert.Equal(0, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("branch snapshot", root.GetProperty("command").GetString());
        Assert.Equal("dev1", root.GetProperty("branch").GetProperty("name").GetString());
        var image = root.GetProperty("image");
        Assert.Equal("base1", image.GetProperty("name").GetString());
        Assert.Equal("thin", image.GetProperty("cloneMode").GetString());
        Assert.Equal("branch", image.GetProperty("sourceType").GetString());
        Assert.Equal("dev1", image.GetProperty("sourceDatabase").GetString());
        var parent = image.GetProperty("parent");
        Assert.Equal("dev1", parent.GetProperty("branch").GetString());
        Assert.Equal("shop", parent.GetProperty("image").GetString());
        Assert.Equal(JsonValueKind.Null, parent.GetProperty("imageVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, image.GetProperty("backupFile").ValueKind);
        Assert.Equal(0, image.GetProperty("postScripts").GetArrayLength());
    }

    [Fact]
    public void Quiet_prints_the_image_name()
    {
        var run = Run("branch", "snapshot", "dev1", "--as", "base1", "--quiet");

        Assert.Equal(0, run.Exit);
        Assert.Equal("base1", run.Out.Trim());
    }

    [Fact]
    public void Copy_mode_says_on_standard_error_that_writes_wait()
    {
        _world.World.World.Host.EngineProbe = "copy";
        _world.Files[0] = _world.Files[0] with { Bytes = (10L << 30) - 524_288 };

        var run = Run("branch", "snapshot", "dev1", "--as", "base1", "--format", "json");

        Assert.Equal(0, run.Exit);
        Assert.Contains(
            "Copying 10 GiB. Writes to branch dev1 wait until the copy ends. The copy limit is 1024 s. Clients with a shorter command timeout (often 30 s) can fail.",
            run.Err, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(run.Out);
        Assert.Equal("copy", json.RootElement.GetProperty("image").GetProperty("cloneMode").GetString());
    }

    [Theory]
    [InlineData("usage_error", "branch", "snapshot", "dev1")]
    [InlineData("invalid_name", "branch", "snapshot", "../images/shop", "--as", "base1")]
    [InlineData("invalid_name", "branch", "snapshot", "dev1", "--as", "../images/shop")]
    [InlineData("invalid_name", "branch", "snapshot", "dev1", "--as", "shop@20261201T020000000Z")]
    public void A_missing_or_bad_name_exits_2_before_any_docker_command(string code, params string[] args)
    {
        var run = Run([.. args, "--format", "json"]);

        Assert.Equal(2, run.Exit);
        Assert.Contains($"\"{code}\"", run.Out, StringComparison.Ordinal);
        Assert.Empty(_world.World.World.Runtime.Calls);
    }

    [Fact]
    public void A_refusal_exits_1_with_its_code()
    {
        _world.EncryptionKeys = 1;

        var run = Run("branch", "snapshot", "dev1", "--as", "base1", "--format", "json");

        Assert.Equal(1, run.Exit);
        Assert.Contains("\"unsupported_feature\"", run.Out, StringComparison.Ordinal);
    }
}
