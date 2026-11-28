using System.Text.Json;
using SqlBranch.Cli;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Images.Archive;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Cli;

/// <summary>Task 4.3: <c>image import --replace</c> through the command, on a fake runtime and a real archive file (design D5, D6).</summary>
public sealed class ImageImportReplaceTests : IDisposable
{
    private const string First = "shop@20261201T020000000Z";
    private static readonly DateTimeOffset Morning = new(2026, 12, 2, 7, 0, 0, TimeSpan.Zero);

    private readonly CliWorld _world = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("sqlbranch-import-replace-").FullName;
    private readonly byte[] _data = new byte[40_000];
    private readonly byte[] _log = new byte[9_000];
    private readonly Format2Pool.ImageFiles _files = new();
    private readonly List<string> _scripts = [];
    private bool _format2 = true;
    private Func<string, bool>? _failScript;
    private readonly string? _format1Credentials;

    private sealed class SetClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public ImageImportReplaceTests()
    {
        new Random(5).NextBytes(_data);
        new Random(6).NextBytes(_log);
        _world.WithEngine();
        _world.Clock = new SetClock(Morning);
        _format1Credentials = _world.Host.CredentialsJson;
        Format2Pool.Apply(_world);
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            if (script == StatusReporter.ListingScript)
            {
                return _files.AppendStatusFiles(inner(container, command));
            }

            if (script.Contains("SQLBRANCH_PROBE", StringComparison.Ordinal) || script.Contains("SQLBRANCH_POOLFORMAT=", StringComparison.Ordinal))
            {
                return inner(container, command);
            }

            _scripts.Add(script);
            if (_failScript?.Invoke(script) == true)
            {
                return FakeContainerRuntime.Fail(1, "boom");
            }

            if (script.Contains("SQLBRANCH_FREE=", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok("SQLBRANCH_FREE=" + (100L << 30));
            }

            if (script.Contains("SQLBRANCH_EXISTS=", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok("SQLBRANCH_EXISTS=" + (_format2 ? "no" : "yes"));
            }

            if (script.Contains("stat -c %s", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok($"{_data.Length}\n{_log.Length}");
            }

            if (script.Contains("SQLBRANCH_TAR=", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok("SQLBRANCH_TAR=ended");
            }

            return _files.Apply(script) ?? FakeContainerRuntime.Ok();
        };
        _world.Connector.OnReleaseLock = name => _scripts.Add("release: " + name);
        _world.Runtime.StreamHandler = (_, _, _, token) => new FakeStreamingProcess(new CountingSink(), cancellationToken: token);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static ImageManifest Old(string name) =>
        ArchiveCrafter.Manifest(name, new ImageFile("old", "old.mdf", "data", 42), new ImageFile("old_log", "old.ldf", "log", 12));

    private ImageManifest Nightly(string name = "nightly") =>
        ArchiveCrafter.Manifest(name, new ImageFile("Shop", "shop.mdf", "data", _data.Length), new ImageFile("Shop_log", "shop_log.ldf", "log", _log.Length));

    private async Task WriteArchiveAsync(bool corrupt = false)
    {
        var manifest = Nightly();
        var path = Path.Combine(_folder, "nightly.sbimg");
        if (!corrupt)
        {
            await File.WriteAllBytesAsync(path, await ArchiveCrafter.ValidAsync(manifest, _data, _log));
            return;
        }

        var damaged = (byte[])_data.Clone();
        damaged[1234] ^= 0xFF;
        await File.WriteAllBytesAsync(path, ArchiveCrafter.CraftFull(manifest,
            [new CraftEntry(ImageArchive.DataEntry("shop.mdf"), damaged), new CraftEntry(ImageArchive.DataEntry("shop_log.ldf"), _log)],
            ArchiveCrafter.Checksums(manifest, _data, _log)));
    }

    private (int Exit, JsonElement Json, string Err) Run(params string[] args)
    {
        var services = _world.Services() with { WorkingDirectory = _folder, DirectoryExists = Directory.Exists, FileProbe = ClientFile.Probe };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = CliApp.CreateDefault(_world.Redactor, services).Run(["image", "import", .. args, "--format", "json"], stdout, stderr);
        return (exit, JsonDocument.Parse(stdout.ToString()).RootElement, stderr.ToString());
    }

    private static string Code(JsonElement json) => json.GetProperty("error").GetProperty("code").GetString()!;

    private static string Message(JsonElement json) => json.GetProperty("error").GetProperty("message").GetString()!;

    private ImageCatalogFile Catalog() => ImageCatalogFile.TryParse(_files.Text[ImageCatalogFile.Path("shop")])!;

    [Fact]
    public async Task Replace_an_occupied_import_name()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);
        var oldManifest = _files.Text[ImagePaths.Manifest("shop")];

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.True(run.Exit == 0, run.Json + run.Err);
        const string id = "shop@20261202T070000000Z";
        Assert.Equal(id, run.Json.GetProperty("image").GetProperty("version").GetString());
        var catalog = Catalog();
        Assert.Equal(id, catalog.Current);
        Assert.Equal([new ImageVersionRef(First, "."), new ImageVersionRef(id, $"versions/{id}")], catalog.Versions);
        Assert.Equal(oldManifest, _files.Text[ImagePaths.Manifest("shop")]);
        var published = ImageManifest.FromJson(_files.Text[$"/pool/images/shop/versions/{id}/manifest.json"]);
        Assert.Equal("shop", published.Name);
        Assert.Contains(_scripts, s => s.Contains("mv -T '/pool/build/", StringComparison.Ordinal) && s.Contains("/sealed'", StringComparison.Ordinal));
        Assert.DoesNotContain(_files.Text.Keys, k => k.StartsWith("/pool/build/", StringComparison.Ordinal));
        Assert.Contains(_world.Connector.TakenLocks, l => l == ImageWriterLocks.Marker("shop", ImageWriterKind.Import));
    }

    [Fact]
    public async Task Replacement_archive_fails_verification()
    {
        await WriteArchiveAsync(corrupt: true);
        _files.AddVersion(Old("shop"), First);
        var before = _files.Text.ToDictionary(p => p.Key, p => p.Value);

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("archive_corrupt", Code(run.Json));
        Assert.Equal(First, Catalog().Current);
        Assert.Equal([new ImageVersionRef(First, ".")], Catalog().Versions);
        Assert.All(before.Where(p => !p.Key.StartsWith("/pool/images/.ids/", StringComparison.Ordinal)), pair => Assert.Equal(pair.Value, _files.Text[pair.Key]));
        Assert.DoesNotContain(_files.Text.Keys, k => k.Contains("/versions/", StringComparison.Ordinal) || k.StartsWith("/pool/build/", StringComparison.Ordinal));
        Assert.Contains(_scripts, s => s.StartsWith("rm -rf '/pool/build/", StringComparison.Ordinal));
        var listing = _world.Run("image", "list", "--versions", "--format", "json");
        Assert.True(listing.Exit == 0, listing.Out + listing.Err);
        using var doc = JsonDocument.Parse(listing.Out);
        var version = Assert.Single(doc.RootElement.GetProperty("versions").EnumerateArray());
        Assert.Equal(First, version.GetProperty("version").GetString());
        Assert.True(version.GetProperty("current").GetBoolean());
        var status = _world.Run("status");
        Assert.True(status.Exit == 0, status.Out + status.Err);
    }

    [Fact]
    public async Task Same_archive_imported_twice()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);

        var one = Run("nightly.sbimg", "--as", "shop", "--replace");
        var two = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.Equal(0, one.Exit);
        Assert.Equal(0, two.Exit);
        Assert.Equal(3, Catalog().Versions.Count);
        Assert.Equal("shop@20261202T070000001Z", Catalog().Current);
    }

    [Fact]
    public async Task Replace_creates_a_name_that_is_absent()
    {
        await WriteArchiveAsync();

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.True(run.Exit == 0, run.Json + run.Err);
        Assert.Equal(new ImageVersionRef("shop@20261202T070000000Z", "."), Assert.Single(Catalog().Versions));
        Assert.Equal("shop", ImageManifest.FromJson(_files.Text[ImagePaths.Manifest("shop")]).Name);
    }

    [Fact]
    public async Task Name_already_used_on_import()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);
        var before = _files.Text.ToDictionary(p => p.Key, p => p.Value);

        var run = Run("nightly.sbimg", "--as", "shop");

        Assert.Equal(1, run.Exit);
        Assert.Equal("image_exists", Code(run.Json));
        Assert.Contains("--as", Message(run.Json), StringComparison.Ordinal);
        Assert.Contains("--replace", Message(run.Json), StringComparison.Ordinal);
        Assert.Equal(before, _files.Text);
    }

    [Fact]
    public async Task Name_already_used_on_import_on_a_format_1_pool()
    {
        _format2 = false;
        _world.Host.CredentialsJson = _format1Credentials;
        await WriteArchiveAsync();

        var run = Run("nightly.sbimg", "--as", "shop");

        Assert.Equal(1, run.Exit);
        Assert.Equal("image_exists", Code(run.Json));
        Assert.Contains("--as", Message(run.Json), StringComparison.Ordinal);
        Assert.Contains("sqlbranch pool upgrade --yes", Message(run.Json), StringComparison.Ordinal);
        Assert.Contains("--replace", Message(run.Json), StringComparison.Ordinal);
        Assert.DoesNotContain(_scripts, s => s.Contains("mkdir", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prune_holds_the_name_through_the_deadline()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);
        var clock = new AdvancingClock();
        _world.Clock = clock;
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));
        _world.Connector.HeldSharedLocks.Add(ImageWriterLocks.Marker("shop", ImageWriterKind.Prune));

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", Code(run.Json));
        Assert.Contains("prune", Message(run.Json), StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(_scripts, s => s.Contains("/pool/build", StringComparison.Ordinal));
        Assert.Equal(First, Catalog().Current);
        Assert.Contains("Waiting for a prune of image 'shop'", run.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_removal_running_during_a_replacement_import_is_catalog_busy_at_once()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);
        var clock = new AdvancingClock();
        _world.Clock = clock;
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));
        _world.Connector.HeldSharedLocks.Add(ImageWriterLocks.Marker("shop", ImageWriterKind.Removal));

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", Code(run.Json));
        Assert.Contains("a removal of 'shop' is running", Message(run.Json), StringComparison.Ordinal);
        Assert.Empty(clock.Delays);
        Assert.DoesNotContain(_scripts, s => s.Contains("/pool/build", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_catalog_lock_is_released_before_cleanup_and_the_reservation_is_kept()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.Equal(0, run.Exit);
        var released = _scripts.FindIndex(s => s == "release: sqlbranch:catalog:shop");
        Assert.True(released >= 0);
        Assert.True(released < _scripts.FindIndex(s => s.StartsWith("rm -rf '/pool/build/", StringComparison.Ordinal)));
        Assert.DoesNotContain("sqlbranch:image:shop", _world.Connector.ReleasedLocks);
    }

    [Fact]
    public async Task Cleanup_fails_after_the_commit()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);
        _failScript = s => s.StartsWith("rm -rf '/pool/build/", StringComparison.Ordinal);

        var run = Run("nightly.sbimg", "--as", "shop", "--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", Code(run.Json));
        Assert.Contains("shop@20261202T070000000Z", Message(run.Json), StringComparison.Ordinal);
        Assert.Contains("/pool/build/", Message(run.Json), StringComparison.Ordinal);
        Assert.Equal("shop@20261202T070000000Z", Catalog().Current);
    }

    [Fact]
    public async Task A_cancel_after_the_commit_is_operation_failed_naming_the_published_version()
    {
        await WriteArchiveAsync();
        _files.AddVersion(Old("shop"), First);
        using var cancel = new CancellationTokenSource();
        var importer = new ImageImporter(_world.Runtime, _world.Connector, _world.Redactor, time: _world.Clock)
        {
            AfterStep = (step, _) =>
            {
                if (step == "catalog")
                {
                    cancel.Cancel();
                    cancel.Token.ThrowIfCancellationRequested();
                }

                return Task.CompletedTask;
            },
        };
        var pool = await new PoolFinder(_world.Runtime, SqlBranch.Core.Pools.ManagedPaths.Default, _ => true).RequireAsync(
            _world.Services().LoadSettings(null), "/home/u/.sqlbranch/pool", CancellationToken.None);
        await using var reader = await ImageArchiveReader.OpenAsync(File.OpenRead(Path.Combine(_folder, "nightly.sbimg")), CancellationToken.None);

        var error = await Assert.ThrowsAsync<SqlBranch.Core.SqlBranchException>(() =>
            importer.ImportAsync(pool, 14330, reader, "shop", replace: true, cancel.Token));

        Assert.Equal(SqlBranch.Core.Output.ErrorCodes.OperationFailed, error.Code);
        Assert.Contains("shop@20261202T070000000Z", error.Message, StringComparison.Ordinal);
        Assert.Equal("shop@20261202T070000000Z", Catalog().Current);
    }
}
