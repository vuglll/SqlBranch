using System.Text.Json;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Configuration;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

/// <summary>F4 tasks 2.1 and 2.2: input failures precede all external operations.</summary>
public sealed class ImageRefreshInputTests
{
    [Theory]
    [InlineData("image build shop --from-scripts db --replace=yes")]
    [InlineData("image build --replace=true shop --from-scripts db")]
    [InlineData("image build --replace: shop --from-scripts db")]
    [InlineData("image import shop.sbimg --replace true")]
    [InlineData("image build shop --from-scripts db --replace --replace")]
    public void Value_on_replace(string args) => Refused("usage_error", "--replace", args.Split(' '));

    [Theory]
    [InlineData("--versions=yes")]
    [InlineData("--versions true")]
    [InlineData("--versions --versions")]
    public void Value_on_versions(string args) => Refused("usage_error", "--versions", ["image", "list", .. args.Split(' ')]);

    [Theory]
    [InlineData("--latest=yes")]
    [InlineData("--latest true")]
    [InlineData("--latest --latest")]
    public void Value_on_latest(string args) => Refused("usage_error", "--latest", ["branch", "reset", "dev1", .. args.Split(' ')]);

    [Fact]
    public void Invalid_branch_name() => Refused("invalid_name", "master", "branch", "reset", "master", "--latest");

    [Fact]
    public void Missing_branch_name() => Refused("usage_error", null, "branch", "reset", "--latest");

    [Fact]
    public void A_flag_from_another_command_is_only_reported_as_unrecognized()
    {
        var world = new CliWorld();
        var run = world.Run("branch", "create", "x", "--from", "shop", "--latest=1", "--format", "json");
        Assert.Equal(2, run.Exit);
        Assert.Contains("Unrecognized option '--latest'.", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("--latest takes no value.", run.Out, StringComparison.Ordinal);
        NoExternalCalls(world);
    }

    [Theory]
    [InlineData("", "--keep")]
    [InlineData("--keep", "--keep")]
    [InlineData("--keep 0", "--keep")]
    [InlineData("--keep -1", "--keep")]
    [InlineData("--keep +1", "--keep")]
    [InlineData("--keep 1.5", "--keep")]
    [InlineData("--keep abc", "--keep")]
    [InlineData("--keep ２", "--keep")]
    [InlineData("--keep 2147483648", "--keep")]
    [InlineData("--keep 1 --keep 2", "--keep")]
    [InlineData("shop --keep 2", "shop")]
    [InlineData("--force --keep 1", "--force")]
    public void Prune_input_table(string args, string named) =>
        Refused("usage_error", named, ["image", "prune", .. args.Split(' ', StringSplitOptions.RemoveEmptyEntries)]);

    [Fact]
    public void Invalid_replacement_name() => Refused("invalid_name", null, "image", "build", "Shop DB", "--from-scripts", "db", "--replace");

    [Fact]
    public void Missing_replacement_source() => Refused("usage_error", null, "image", "build", "shop", "--replace");

    [Fact]
    public void Conflicting_replacement_sources() => Refused("usage_error", null,
        "image", "build", "shop", "--replace", "--from-scripts", "db", "--from-bak", "shop.bak");

    [Fact]
    public void Version_ID_as_replacement_target() => Refused("invalid_name", null,
        "image", "import", "shop.sbimg", "--as", "shop@20261201T020000000Z", "--replace");

    [Fact]
    public void Bacpac_replacement_is_unsupported() => Refused("usage_error", "--replace",
        "image", "build", "shop", "--from-bacpac", "shop.bacpac", "--replace");

    [Theory]
    [InlineData("json")]
    [InlineData("text")]
    public void Pasted_signed_URL(string format)
    {
        var world = new CliWorld();
        var run = world.Run("image", "build", "shop", "--replace", "--from-bak",
            "https://acme.blob.core.windows.net/backups/shop.bak?sv=2024&sig=sentinel", "--format", format);
        Assert.Equal(2, run.Exit);
        Assert.DoesNotContain("sentinel", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("sentinel", run.Err, StringComparison.Ordinal);
        NoExternalCalls(world);
    }

    [Theory]
    [InlineData("image list --versions")]
    [InlineData("image prune --keep 007")]
    [InlineData("image prune --keep 2147483647")]
    [InlineData("branch reset dev1 --latest")]
    [InlineData("image build shop --from-bak shop.bak --replace")]
    [InlineData("image import shop.sbimg --replace")]
    public async Task Valid_new_options_stop_at_the_explicit_placeholder(string args)
    {
        using var tree = new TempTree();
        var pool = new UpgradeWorld();
        pool.AddImage("shop");
        pool.AddBranch("dev1");
        Format2Pool.Apply(pool.World);
        var arguments = args.Split(' ');
        if (arguments[1] == "import")
        {
            var archive = Path.Combine(tree.Root, arguments[2]);
            var manifest = ArchiveCrafter.Manifest("shop", new ImageFile("Shop", "shop.mdf", "data", 1));
            await File.WriteAllBytesAsync(archive, await ArchiveCrafter.ValidAsync(manifest, [1]));
            pool.World.Files[archive] = new FileInfo(archive).Length;
            arguments[2] = archive;
        }
        pool.World.Files[Path.GetFullPath("shop.bak", pool.World.Services().WorkingDirectory)] = 1;

        var run = pool.Run([.. arguments, "--format", "json"]);
        Assert.True(run.Exit == 1, run.Out + run.Err);
        using var json = JsonDocument.Parse(run.Out);
        Assert.Equal("operation_failed", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("not implemented yet", run.Out, StringComparison.Ordinal);
        Assert.Empty(pool.Writes);
    }

    private static void Refused(string code, string? named, params string[] args)
    {
        var world = new CliWorld();
        // --format goes first: written last, a bare "--keep" would take "--format" as its value.
        var run = world.Run(["--format", "json", .. args]);
        Assert.Equal(2, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        if (named is not null)
        {
            Assert.Contains(named, error.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
        NoExternalCalls(world);
    }

    private static void NoExternalCalls(CliWorld world)
    {
        Assert.Empty(world.Runtime.Calls);
        Assert.Empty(world.Runtime.Runs);
        Assert.Empty(world.Connector.Statements);
        Assert.Empty(world.Azure.Requests);
        Assert.Empty(world.S3.Requests);
        Assert.Empty(world.SqlPackageProcess.Calls);
    }
}
