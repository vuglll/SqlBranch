using System.Text.Json;
using System.Text.RegularExpressions;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Tests.Configuration;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>Tasks 4.4 and 4.5: failures before and after the commit point of a replacement, and its waits (design D5, D6, D7).</summary>
public sealed partial class ImageBuildTests
{
    private const string UnlistedShop = "shop@20261201T030000000Z";

    private Format2Pool.ImageFiles ReplacementWithOneVersion(DateTimeOffset? now = null)
    {
        var files = ReplacementPool(now ?? Noon.AddDays(1));
        files.AddVersion(OldManifest("shop"), FirstShop);
        files.Text[$"{ImagePaths.Image("shop")}/data/old.mdf"] = "old data";
        return files;
    }

    private static Dictionary<string, string> Snapshot(Format2Pool.ImageFiles files) =>
        files.Text.Where(p => p.Key.StartsWith("/pool/images/shop/", StringComparison.Ordinal) && !p.Key.Contains("/versions/", StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => p.Value);

    private static string VersionFolderOf(string id) => $"/pool/images/shop/versions/{id}";

    private static void AssertNoVersionFolder(Format2Pool.ImageFiles files, string id) =>
        Assert.DoesNotContain(files.Text.Keys, key => key.StartsWith(VersionFolderOf(id) + "/", StringComparison.Ordinal));

    /// <summary>Every deletion is of the build folder, a catalog temporary file, or a version folder named by the test.</summary>
    private void AssertDeletionsAreOwn(params string[] allowedImagePaths)
    {
        var build = Assert.Single(_timeline, line => line.StartsWith("sh: mkdir -p '/pool/build' && mkdir ", StringComparison.Ordinal));
        var buildPath = Regex.Match(build, @"'(/pool/build/[^']+)'").Groups[1].Value;
        Assert.NotEmpty(buildPath);
        foreach (var removal in _timeline.Where(l => l.StartsWith("sh: rm ", StringComparison.Ordinal)))
        {
            var paths = Regex.Matches(removal, "'(/pool/[^']+)'").Select(m => m.Groups[1].Value)
                .Concat(Regex.Matches(removal, "/sqlbranch-staging/[^ ']+").Select(m => m.Value))
                .Concat(Regex.Matches(removal, "/tmp/[^ ']+").Select(m => m.Value)).ToArray();
            Assert.NotEmpty(paths);
            Assert.All(paths, path => Assert.True(
                path == buildPath || path.StartsWith(buildPath + "/", StringComparison.Ordinal) ||
                path == "/pool/images/shop/catalog.json.new" ||
                Regex.IsMatch(path, $@"\A/sqlbranch-staging/{Path.GetFileName(buildPath)}-[0-9a-f]{{32}}\.bak\z") ||
                Regex.IsMatch(path, @"\A/tmp/sqlbranch-head-[0-9a-f]{12}-[0-9a-f]{32}\.bak\z") ||
                allowedImagePaths.Contains(path),
                $"Unexpected deletion of {path}."));
        }
    }

    private static void AssertFirstVersionStillCurrent(Format2Pool.ImageFiles files)
    {
        var catalog = ReadCatalog(files, "shop");
        Assert.Equal(FirstShop, catalog.Current);
        Assert.Equal([new ImageVersionRef(FirstShop, ".")], catalog.Versions);
    }

    [Fact]
    public void Masking_fails_before_publication()
    {
        var files = ReplacementWithOneVersion();
        var before = Snapshot(files);
        using var tree = new TempTree();
        var post = tree.File("mask.sql", "SELECT 42;");
        _world.Connector.ParameterizedExecuteHandler = (sql, _) =>
        {
            _timeline.Add("sql: " + sql);
            if (sql.Contains("SELECT 42", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("masking failed");
            }
        };

        var run = Build("--replace", "--post-script", post);

        Assert.Equal(1, run.Exit);
        Assert.Equal("script_failed", ErrorCode(run.Json));
        AssertFirstVersionStillCurrent(files);
        Assert.Equal(before, Snapshot(files));
        Assert.DoesNotContain(files.Text.Keys, key => key.Contains("/versions/", StringComparison.Ordinal));
        Assert.False(Ran(".ids/shop.new"), "No ID is allocated before publication.");
        AssertDeletionsAreOwn();

        var branches = BranchPool(files);
        Assert.Equal(0, branches.Run("branch", "create", "dev2", "--from", "shop").Exit);
        Assert.Equal(FirstShop, branches.RecordOf("dev2").ImageVersion);
    }

    [Fact]
    public void Too_little_space_for_the_restore()
    {
        var files = ReplacementWithOneVersion();
        _world.Files["/work/shop.bak"] = 20 * Gib;
        _free = 40 * Gib;
        _files =
        [
            FileRow("Shop", @"C:\Data\Shop.mdf", "D", "PRIMARY", 40 * Gib),
            FileRow("Shop_log", @"C:\Data\Shop_log.ldf", "L", string.Empty, 10 * Gib),
        ];

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("50 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("40 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.False(Ran("RESTORE DATABASE"));
        // Refused before the copy, so there is no build folder to remove.
        Assert.False(Ran("mkdir '/pool/build/"));
        Assert.Empty(_world.Runtime.Copies);
        AssertFirstVersionStillCurrent(files);
        Assert.False(Ran(".ids/shop.new"));
    }

    [Fact]
    public void Outer_disk_fills_during_restore()
    {
        var files = ReplacementWithOneVersion();
        var before = Snapshot(files);
        _world.Connector.ParameterizedExecuteHandler = (sql, _) =>
        {
            _timeline.Add("sql: " + sql);
            throw new EngineSqlException("Write on \"/pool/build/x/Shop.mdf\" failed: 28(No space left on device)", [3202]);
        };

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains("No space left on device", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(files));
        AssertFirstVersionStillCurrent(files);
        Assert.Contains(RemovedFolders(), l => l.Contains("/pool/build/", StringComparison.Ordinal));
        AssertDeletionsAreOwn();
    }

    public enum Fault
    {
        Restore,
        Script,
        Seal,
        Move,
        CatalogWrite,
        StagedBackupCleanup,
    }

    private void Inject(Fault fault, Func<Exception> exception)
    {
        switch (fault)
        {
            case Fault.Restore:
                _world.Connector.ParameterizedExecuteHandler = (sql, _) =>
                {
                    _timeline.Add("sql: " + sql);
                    if (sql.Contains("RESTORE DATABASE", StringComparison.Ordinal))
                    {
                        throw exception();
                    }
                };
                break;
            case Fault.Script:
                _world.Connector.ParameterizedExecuteHandler = (sql, _) =>
                {
                    _timeline.Add("sql: " + sql);
                    if (sql.Contains("SELECT 42", StringComparison.Ordinal))
                    {
                        throw exception();
                    }
                };
                break;
            case Fault.Seal:
                _failScript = script => script.Contains("chmod 444 '/pool/build/", StringComparison.Ordinal) && script.Contains("/sealed/data/", StringComparison.Ordinal)
                    ? throw exception() : false;
                break;
            case Fault.Move:
                _failScript = script => script.Contains("mv -T '/pool/build/", StringComparison.Ordinal) ? throw exception() : false;
                break;
            case Fault.CatalogWrite:
                _failScript = script => script.Contains("catalog.json.new", StringComparison.Ordinal) && script.Contains("base64 -d", StringComparison.Ordinal)
                    ? throw exception() : false;
                break;
            case Fault.StagedBackupCleanup:
                _failScript = script => script == StagingFolder.DeleteScript ? throw exception() : false;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }
    }

    [Theory]
    [InlineData(Fault.Restore, false)]
    [InlineData(Fault.Script, false)]
    [InlineData(Fault.Seal, false)]
    [InlineData(Fault.Move, false)]
    [InlineData(Fault.CatalogWrite, false)]
    [InlineData(Fault.StagedBackupCleanup, false)]
    [InlineData(Fault.Restore, true)]
    [InlineData(Fault.Script, true)]
    [InlineData(Fault.Seal, true)]
    [InlineData(Fault.Move, true)]
    [InlineData(Fault.CatalogWrite, true)]
    [InlineData(Fault.StagedBackupCleanup, true)]
    public void A_failure_or_cancel_before_the_commit_point_keeps_the_first_version_and_removes_only_its_own_files(Fault fault, bool cancelled)
    {
        var files = ReplacementWithOneVersion();
        var before = files.Text.ToDictionary(p => p.Key, p => p.Value);
        using var tree = new TempTree();
        var post = tree.File("mask.sql", "SELECT 42;");
        Inject(fault, () => cancelled ? new OperationCanceledException() : new InvalidOperationException("injected failure"));

        var run = Build("--replace", "--post-script", post);

        Assert.NotEqual(0, run.Exit);
        AssertFirstVersionStillCurrent(files);
        Assert.All(before.Where(p => !p.Key.StartsWith("/pool/images/.ids/", StringComparison.Ordinal)), pair => Assert.Equal(pair.Value, files.Text[pair.Key]));
        Assert.DoesNotContain(files.Text.Keys, key => key.Contains("/versions/", StringComparison.Ordinal));
        Assert.DoesNotContain(files.Text.Keys, key => key.StartsWith("/pool/build/", StringComparison.Ordinal));
        AssertDeletionsAreOwn(fault is Fault.Move or Fault.CatalogWrite ? [VersionFolderOf(NextShop)] : []);
    }

    [Fact]
    public void Publication_fails()
    {
        var files = ReplacementWithOneVersion();
        _failScript = script => script.Contains("catalog.json.new", StringComparison.Ordinal) && script.Contains("base64 -d", StringComparison.Ordinal);

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        AssertFirstVersionStillCurrent(files);
        AssertNoVersionFolder(files, NextShop);
        Assert.Contains(_timeline, l => l.Contains($"rm -rf '{VersionFolderOf(NextShop)}'", StringComparison.Ordinal));
        var branches = BranchPool(files);
        Assert.Equal(0, branches.Run("branch", "create", "dev2", "--from", "shop").Exit);
        Assert.Equal(FirstShop, branches.RecordOf("dev2").ImageVersion);
    }

    [Fact]
    public void The_exclusive_catalog_lock_is_released_before_any_cleanup_and_the_writer_reservation_is_kept()
    {
        var files = ReplacementWithOneVersion();
        _world.Connector.OnReleaseLock = name => _timeline.Add("release: " + name);
        files.Text[$"{VersionFolderOf(UnlistedShop)}/manifest.json"] = "leftover";

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        var released = IndexOf("release: sqlbranch:catalog:shop");
        Assert.True(released >= 0);
        Assert.True(released < _timeline.IndexOf(RemovedFolders().First(l => l.Contains("/pool/build/", StringComparison.Ordinal))));
        Assert.True(released < IndexOf($"rm -rf '{VersionFolderOf(UnlistedShop)}'"), "Leftover cleanup follows the release.");
        Assert.DoesNotContain("sqlbranch:image:shop", _world.Connector.ReleasedLocks);
        Assert.DoesNotContain("sqlbranch:image-holder:shop:build", _world.Connector.ReleasedLocks);
    }

    [Fact]
    public void A_failed_cleanup_after_a_failed_publication_names_the_leftover_and_keeps_the_previous_version()
    {
        var files = ReplacementWithOneVersion();
        _failScript = script =>
            (script.Contains("catalog.json.new", StringComparison.Ordinal) && script.Contains("base64 -d", StringComparison.Ordinal)) ||
            script.StartsWith($"rm -rf '{VersionFolderOf(NextShop)}'", StringComparison.Ordinal);

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains(VersionFolderOf(NextShop), ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("sqlbranch status", ErrorMessage(run.Json), StringComparison.Ordinal);
        AssertFirstVersionStillCurrent(files);
    }

    [Fact]
    public void Cleanup_fails_after_publication()
    {
        var files = ReplacementWithOneVersion();
        _failScript = script => script.StartsWith("rm -rf '/pool/build/", StringComparison.Ordinal);

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains(NextShop, ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Matches("/pool/build/[0-9a-f]{12}", ErrorMessage(run.Json));
        Assert.Equal(NextShop, ReadCatalog(files, "shop").Current);
        Assert.Contains($"{VersionFolderOf(NextShop)}/manifest.json", files.Text.Keys);

        var listing = _world.Run("image", "list", "--format", "json");
        Assert.True(listing.Exit == 0, listing.Out + listing.Err);
        using var images = JsonDocument.Parse(listing.Out);
        var image = Assert.Single(images.RootElement.GetProperty("images").EnumerateArray());
        Assert.Equal(NextShop, image.GetProperty("version").GetString());

        var status = _world.Run("status", "--format", "json");
        Assert.Equal(1, status.Exit);
        using var report = JsonDocument.Parse(status.Out);
        var leftover = Assert.Single(report.RootElement.GetProperty("mismatches").EnumerateArray());
        Assert.Equal("build_folder", leftover.GetProperty("kind").GetString());
        Assert.Equal(Regex.Match(ErrorMessage(run.Json), "/pool/build/[0-9a-f]{12}").Value, leftover.GetProperty("name").GetString());
    }

    [Fact]
    public void A_lost_acknowledgement_of_the_catalog_rename_is_resolved_by_reading_the_catalog_under_the_reservation()
    {
        var files = ReplacementWithOneVersion();
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            var result = inner(container, command);
            return script.Contains("catalog.json.new", StringComparison.Ordinal) && script.Contains("base64 -d", StringComparison.Ordinal)
                ? FakeContainerRuntime.Fail(1, "connection lost") : result;
        };

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains(NextShop, ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("published", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Equal(NextShop, ReadCatalog(files, "shop").Current);
        Assert.Contains($"{VersionFolderOf(NextShop)}/manifest.json", files.Text.Keys);
        Assert.DoesNotContain(_timeline, l => l.Contains($"rm -rf '{VersionFolderOf(NextShop)}'", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unknown_result_of_the_catalog_rename_leaves_the_folder_for_the_next_writer()
    {
        var files = ReplacementWithOneVersion();
        var failing = false;
        _failScript = script =>
        {
            if (script.Contains("catalog.json.new", StringComparison.Ordinal) && script.Contains("base64 -d", StringComparison.Ordinal))
            {
                failing = true;
                return true;
            }

            return failing && script.Contains("SQLBRANCH_CATALOGFILE=", StringComparison.Ordinal);
        };

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Contains("not known whether", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains($"{VersionFolderOf(NextShop)}/manifest.json", files.Text.Keys);
        Assert.DoesNotContain(_timeline, l => l.Contains($"rm -rf '{VersionFolderOf(NextShop)}'", StringComparison.Ordinal));
        AssertFirstVersionStillCurrent(files);
    }

    [Fact]
    public void A_sealed_manifest_with_another_name_is_refused_before_the_move()
    {
        var files = ReplacementWithOneVersion();
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            if (script.Contains("SQLBRANCH_MANIFEST=", StringComparison.Ordinal) && script.Contains("/sealed/manifest.json", StringComparison.Ordinal))
            {
                var key = files.Text.Keys.Single(k => k.EndsWith("/sealed/manifest.json", StringComparison.Ordinal));
                files.Text[key] = ImageManifest.FromJson(files.Text[key]).ToJson().Replace("\"shop\"", "\"crm\"", StringComparison.Ordinal);
            }

            return inner(container, command);
        };

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains("'crm'", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.False(Ran("mv -T '/pool/build/"));
        AssertFirstVersionStillCurrent(files);
    }

    [Fact]
    public void A_replacement_refuses_an_existing_target_folder()
    {
        var files = ReplacementWithOneVersion();
        files.Text[$"{VersionFolderOf(NextShop)}/manifest.json"] = "someone else's";

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        AssertFirstVersionStillCurrent(files);
        Assert.Contains("test ! -e", _timeline.Single(l => l.Contains("mv -T '/pool/build/", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_legacy_image_that_appears_before_publication_is_catalog_busy()
    {
        var files = ReplacementWithOneVersion();
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            if (script.Contains("SQLBRANCH_CATALOGFILE=", StringComparison.Ordinal) && Ran("RESTORE DATABASE"))
            {
                // The catalog went away while the manifest stayed: an older client's layout.
                files.Text.Remove(ImageCatalogFile.Path("shop"));
            }

            return inner(container, command);
        };

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", ErrorCode(run.Json));
        Assert.Contains("'shop'", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.False(Ran("mv -T '/pool/build/"));
    }

    [Fact]
    public void Leftovers_are_cleaned_by_the_next_writer()
    {
        var files = ReplacementWithOneVersion();
        files.Text[$"{VersionFolderOf(UnlistedShop)}/manifest.json"] = "unpublished";
        files.Text[$"{VersionFolderOf(UnlistedShop)}/data/x.mdf"] = "x";
        files.Text["/pool/images/shop/versions/notes/readme.txt"] = "not a version folder";
        files.Text["/pool/images/shop/versions/shop@oops/readme.txt"] = "not an ID either";

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain(files.Text.Keys, key => key.StartsWith(VersionFolderOf(UnlistedShop), StringComparison.Ordinal));
        Assert.Contains("/pool/images/shop/versions/notes/readme.txt", files.Text.Keys);
        Assert.Contains("/pool/images/shop/versions/shop@oops/readme.txt", files.Text.Keys);
        Assert.Contains($"{VersionFolderOf(NextShop)}/manifest.json", files.Text.Keys);
        Assert.Equal("old data", files.Text["/pool/images/shop/data/old.mdf"]);
        AssertDeletionsAreOwn(VersionFolderOf(UnlistedShop));
        AssertStatusIsClean();
    }

    [Fact]
    public void A_catalog_temporary_file_left_by_a_publication_is_removed_before_the_catalog_is_written()
    {
        var files = ReplacementWithOneVersion();
        files.Text["/pool/images/shop/catalog.json.new"] = "{half written";

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        var removed = IndexOf("rm -f '/pool/images/shop/catalog.json.new'");
        Assert.True(removed >= 0 && removed < IndexOf("RESTORE DATABASE"));
        Assert.DoesNotContain("/pool/images/shop/catalog.json.new", files.Text.Keys);
        Assert.Equal(NextShop, ReadCatalog(files, "shop").Current);
        AssertStatusIsClean();
    }

    [Fact]
    public void A_replacement_leaves_the_first_version_leftovers_of_an_interrupted_prune_alone()
    {
        var files = ReplacementPool(Noon.AddDays(2));
        const string second = "shop@20261202T020000000Z";
        files.Text[ImagePaths.Manifest("shop")] = OldManifest("shop").ToJson();
        files.Text["/pool/images/shop/data/old.mdf"] = "old data";
        files.Text[$"{VersionFolderOf(second)}/manifest.json"] = OldManifest("shop").ToJson();
        files.Text[ImageCatalogFile.Path("shop")] = new ImageCatalogFile("shop", second, [new ImageVersionRef(second, $"versions/{second}")]).ToJson();
        files.Text[ImageVersions.IdFile("shop")] = second;
        var before = Snapshot(files);

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        Assert.Equal(before[ImagePaths.Manifest("shop")], files.Text[ImagePaths.Manifest("shop")]);
        Assert.Equal("old data", files.Text["/pool/images/shop/data/old.mdf"]);
        Assert.Equal("shop@20261203T020000000Z", ReadCatalog(files, "shop").Current);
        AssertDeletionsAreOwn();
    }

    // ---- 4.5: waits and overlaps ----

    private (AdvancingClock Clock, Format2Pool.ImageFiles Files) WaitingPool()
    {
        var files = ReplacementWithOneVersion();
        var clock = new AdvancingClock();
        _world.Clock = clock;
        return (clock, files);
    }

    private void AssertNoQueuedRequests() =>
        Assert.All(_world.Connector.Statements.Where(s => s.Contains("sp_getapplock", StringComparison.Ordinal)),
            sql => Assert.Contains("@LockTimeout = 0", sql, StringComparison.Ordinal));

    [Fact]
    public void A_reset_finishes_within_the_wait()
    {
        var (clock, files) = WaitingPool();
        var catalog = CatalogLocks.Catalog("shop");
        _world.Connector.HeldSharedLocks.Add(catalog);
        clock.OnDelay = () =>
        {
            if (clock.Elapsed >= TimeSpan.FromMinutes(2))
            {
                _world.Connector.HeldSharedLocks.Remove(catalog);
            }
        };

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Waiting for operations on image 'shop'", run.Err, StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        Assert.StartsWith("shop@20261203T", ReadCatalog(files, "shop").Current, StringComparison.Ordinal);
        AssertNoQueuedRequests();
    }

    [Fact]
    public void Reset_holds_the_image_through_the_deadline()
    {
        var (clock, files) = WaitingPool();
        _world.Connector.HeldSharedLocks.Add(CatalogLocks.Catalog("shop"));
        var before = files.Text.ToDictionary(p => p.Key, p => p.Value);

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", ErrorCode(run.Json));
        Assert.InRange(clock.Elapsed, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        AssertFirstVersionStillCurrent(files);
        Assert.DoesNotContain(files.Text.Keys, key => key.Contains("/versions/", StringComparison.Ordinal));
        Assert.All(before.Where(p => !p.Key.StartsWith("/pool/images/.ids/", StringComparison.Ordinal)), pair => Assert.Equal(pair.Value, files.Text[pair.Key]));
        Assert.Contains(RemovedFolders(), l => l.Contains("/pool/build/", StringComparison.Ordinal));
        AssertNoQueuedRequests();

        var listing = _world.Run("image", "list", "--versions", "--format", "json");
        Assert.True(listing.Exit == 0, listing.Out + listing.Err);
        using var doc = JsonDocument.Parse(listing.Out);
        var version = Assert.Single(doc.RootElement.GetProperty("versions").EnumerateArray());
        Assert.Equal(FirstShop, version.GetProperty("version").GetString());
        Assert.True(version.GetProperty("current").GetBoolean());
        _world.Connector.HeldSharedLocks.Remove(CatalogLocks.Catalog("shop"));
        AssertStatusIsClean();
    }

    private void AssertStatusIsClean()
    {
        var status = _world.Run("status", "--format", "json");
        Assert.True(status.Exit == 0, status.Out + status.Err);
        using var report = JsonDocument.Parse(status.Out);
        Assert.Empty(report.RootElement.GetProperty("mismatches").EnumerateArray());
    }

    [Fact]
    public void A_create_that_arrives_while_a_publisher_waits_uses_the_current_version_and_does_not_wait()
    {
        var (clock, files) = WaitingPool();
        var catalog = CatalogLocks.Catalog("shop");
        var branches = BranchPool(files);
        _world.Connector.HeldSharedLocks.Add(catalog);
        int? createExit = null;
        clock.OnDelay = () =>
        {
            if (createExit is null)
            {
                // The publisher polls and never queues, so a create gets its shared lock at once.
                createExit = branches.Run("branch", "create", "dev9", "--from", "shop", "--format", "json").Exit;
                _world.Connector.HeldSharedLocks.Remove(catalog);
            }
        };

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        Assert.Equal(0, createExit);
        Assert.Equal(FirstShop, branches.RecordOf("dev9").ImageVersion);
        Assert.StartsWith("shop@20261203T", ReadCatalog(files, "shop").Current, StringComparison.Ordinal);
        AssertNoQueuedRequests();
    }

    [Fact]
    public void Prune_finishes_within_the_wait()
    {
        var (clock, files) = WaitingPool();
        var image = EngineLocks.Image("shop");
        var marker = ImageWriterLocks.Marker("shop", ImageWriterKind.Prune);
        _world.Connector.HeldLocks.Add(image);
        _world.Connector.HeldSharedLocks.Add(marker);
        clock.OnDelay = () =>
        {
            if (clock.Elapsed < TimeSpan.FromMinutes(2))
            {
                Assert.Empty(_world.Runtime.Copies);
                Assert.False(Ran("/pool/build/"), "Nothing is staged while the prune runs.");
            }
            else
            {
                _world.Connector.HeldLocks.Remove(image);
                _world.Connector.HeldSharedLocks.Remove(marker);
            }
        };

        var run = Build("--replace");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Waiting for a prune of image 'shop'", run.Err, StringComparison.Ordinal);
        AssertNoQueuedRequests();
        Assert.Single(_world.Runtime.Copies);
        Assert.StartsWith("shop@20261203T", ReadCatalog(files, "shop").Current, StringComparison.Ordinal);
    }

    [Fact]
    public void Prune_holds_the_name_through_the_deadline_for_a_build()
    {
        var (clock, files) = WaitingPool();
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));
        _world.Connector.HeldSharedLocks.Add(ImageWriterLocks.Marker("shop", ImageWriterKind.Prune));

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", ErrorCode(run.Json));
        Assert.Contains("prune", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("/pool/build/"));
        AssertNoQueuedRequests();
        AssertFirstVersionStillCurrent(files);
    }

    [Fact]
    public void Removal_running_during_a_replacement()
    {
        var (clock, files) = WaitingPool();
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));
        _world.Connector.HeldSharedLocks.Add(ImageWriterLocks.Marker("shop", ImageWriterKind.Removal));

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", ErrorCode(run.Json));
        Assert.Contains("a removal of 'shop' is running", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(clock.Delays);
        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("/pool/build/"));
        AssertFirstVersionStillCurrent(files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Overlapping_replacements(bool importHolder)
    {
        var holder = importHolder ? ImageWriterKind.Import : ImageWriterKind.Build;
        var (clock, files) = WaitingPool();
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));
        _world.Connector.HeldSharedLocks.Add(ImageWriterLocks.Marker("shop", holder));

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("image_exists", ErrorCode(run.Json));
        Assert.Contains("Another build or import of the image 'shop' is running", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(clock.Delays);
        Assert.Empty(_world.Runtime.Copies);
        AssertFirstVersionStillCurrent(files);
    }

    [Fact]
    public void An_unknown_holder_of_the_reservation_is_catalog_busy_at_once()
    {
        var (clock, _) = WaitingPool();
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("catalog_busy", ErrorCode(run.Json));
        Assert.Contains("another operation", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task A_cancel_after_the_commit_is_operation_failed_naming_the_published_version()
    {
        var files = ReplacementWithOneVersion();
        using var cancel = new CancellationTokenSource();
        var builder = new ImageBuilder(_world.Runtime, _world.Connector, _world.Redactor, time: _world.Clock)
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
        var pool = await new PoolFinder(_world.Runtime, ManagedPaths.Default, _ => true).RequireAsync(
            _world.Services().LoadSettings(null), "/home/u/.sqlbranch/pool", CancellationToken.None);

        var error = await Assert.ThrowsAsync<SqlBranch.Core.SqlBranchException>(() =>
            builder.BuildAsync(pool, 14330, new ImageBuildRequest("shop", "/work/shop.bak", 1_000_000), replace: true, cancel.Token));

        Assert.Equal(SqlBranch.Core.Output.ErrorCodes.OperationFailed, error.Code);
        Assert.Contains(NextShop, error.Message, StringComparison.Ordinal);
        Assert.Equal(NextShop, ReadCatalog(files, "shop").Current);
    }

    [Theory]
    [InlineData(false, NextShop)]
    [InlineData(true, "shop@20261201T020000001Z")]
    public void An_allocated_ID_that_is_not_newer_than_the_catalog_is_refused_and_nothing_is_deleted(bool older, string allocated)
    {
        var files = ReplacementPool(older ? Noon : Noon.AddDays(1));
        files.AddVersion(OldManifest("shop"), FirstShop);
        files.AddVersion(OldManifest("shop"), NextShop);
        // The ID record is behind the catalog, so the allocator can produce an equal or older ID.
        files.Text[ImageVersions.IdFile("shop")] = FirstShop;
        var before = files.Text.Where(p => !p.Key.StartsWith("/pool/images/.ids/", StringComparison.Ordinal)).ToDictionary(p => p.Key, p => p.Value);

        var run = Build("--replace");

        Assert.Equal(1, run.Exit);
        Assert.Equal("operation_failed", ErrorCode(run.Json));
        Assert.Contains(allocated, ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Equal(allocated, files.Text[ImageVersions.IdFile("shop")]);
        Assert.False(Ran("mv -T '/pool/build/"));
        Assert.DoesNotContain(_timeline, l => l.Contains($"rm -rf '{VersionFolderOf(NextShop)}'", StringComparison.Ordinal));
        Assert.All(before, pair => Assert.Equal(pair.Value, files.Text[pair.Key]));
        AssertDeletionsAreOwn();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{unreadable")]
    public async Task Cleanup_keeps_and_reports_the_unpublished_folder_if_it_cannot_check_the_catalog(string? catalog)
    {
        var files = ReplacementWithOneVersion();
        var catalogPath = ImageCatalogFile.Path("shop");
        if (catalog is null)
        {
            files.Text.Remove(catalogPath);
        }
        else
        {
            files.Text[catalogPath] = catalog;
        }

        var folder = VersionFolderOf(NextShop);
        files.Text[$"{folder}/manifest.json"] = "unpublished manifest";

        var problems = await ImageVersions.RemoveUnpublishedAsync(_world.Runtime, ContainerLabels.EngineName, "shop", NextShop, folder);

        Assert.StartsWith(folder, Assert.Single(problems), StringComparison.Ordinal);
        Assert.Equal("unpublished manifest", files.Text[$"{folder}/manifest.json"]);
        Assert.Empty(RemovedFolders());
    }
}
