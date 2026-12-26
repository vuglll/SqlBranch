using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>
/// <c>image list</c> and <c>image rm</c> on fakes. The pool is a small model behind the engine container's
/// <c>exec</c>: images with manifests, branch folders with <c>branch.json</c>, and <c>.removing-*</c> folders.
/// </summary>
public sealed class ImageListRemoveTests
{
    private readonly CliWorld _world = new();

    /// <summary>Image folders, by name.</summary>
    private readonly Dictionary<string, ImageManifest> _images = [];

    /// <summary>Raw <c>manifest.json</c> text that replaces the written one, for a damaged file.</summary>
    private readonly Dictionary<string, string> _rawManifests = [];

    /// <summary>Branch folders: name, then the text of its <c>branch.json</c>.</summary>
    private readonly Dictionary<string, string> _branches = [];

    private readonly HashSet<string> _removing = [];

    /// <summary>The <c>catalog.json</c> text of image folders on a format-2 pool, by name.</summary>
    private readonly Dictionary<string, string> _catalogs = [];

    /// <summary>Manifests of nested versions: image name, version folder, manifest text.</summary>
    private readonly Dictionary<(string Name, string Dir), string> _nested = [];

    private bool _hasIds;

    /// <summary>Every script run in the engine, in order, apart from the clone probe and the status listing.</summary>
    private readonly List<string> _scripts = [];

    private bool _failDelete;

    public ImageListRemoveTests()
    {
        _world.WithEngine();
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            if (script == StatusReporter.ListingScript)
            {
                _world.Host.ImageFolders.Clear();
                _world.Host.ImageFolders.AddRange(_images.Keys);
                _world.Host.RemovingFolders.Clear();
                _world.Host.RemovingFolders.AddRange(_removing);
                _world.Host.BranchFolders.Clear();
                _world.Host.BranchFolders.AddRange(_branches.Keys.Select(b => (b, true, false)));
                foreach (var branch in _branches.Keys)
                {
                    _world.Connector.Databases[branch] = [$"/pool/branches/{branch}/data/db.mdf"];
                }

                return inner(container, command);
            }

            if (script.Contains("SQLBRANCH_PROBE", StringComparison.Ordinal) || script == EngineCredentials.RereadScript)
            {
                return inner(container, command);
            }

            _scripts.Add(script);
            if (script is ImageCatalog.ListingScript or ImageCatalog.ListingWithBranchBatchScript)
            {
                return FakeContainerRuntime.Ok(Listing(batchBranches: script == ImageCatalog.ListingWithBranchBatchScript));
            }

            if (script.Contains("SQLBRANCH_CATALOGFILE=", StringComparison.Ordinal))
            {
                const string prefix = "/pool/images/";
                var from = script.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
                var name = script[from..script.IndexOf('/', from)];
                var catalog = _catalogs.GetValueOrDefault(name);
                return FakeContainerRuntime.Ok("SQLBRANCH_CATALOGFILE=" +
                    (catalog is null ? "none" : Convert.ToBase64String(Encoding.UTF8.GetBytes(catalog))));
            }

            if (script.Contains("mv -T", StringComparison.Ordinal))
            {
                var name = NameIn(script, "/pool/images/");
                if (_removing.Contains(".removing-" + name))
                {
                    return FakeContainerRuntime.Ok("SQLBRANCH_LEFTOVER=yes");
                }

                _images.Remove(name);
                _catalogs.Remove(name);
                _removing.Add(".removing-" + name);
                return FakeContainerRuntime.Ok("SQLBRANCH_RENAMED=yes");
            }

            if (script.StartsWith("rm -rf '/pool/images/.removing-", StringComparison.Ordinal))
            {
                if (_failDelete)
                {
                    return FakeContainerRuntime.Fail(1, "rm: cannot remove '/pool/images/.removing-crm/data/crm.mdf': Read-only file system");
                }

                _removing.Remove(NameIn(script, "/pool/images/"));
                return FakeContainerRuntime.Ok();
            }

            return FakeContainerRuntime.Ok();
        };
    }

    /// <summary>The folder name after <paramref name="prefix"/> in the first quoted path of a script.</summary>
    private static string NameIn(string script, string prefix)
    {
        if (script.Contains(".removing-", StringComparison.Ordinal) && script.StartsWith("rm -rf", StringComparison.Ordinal))
        {
            var start = script.IndexOf(".removing-", StringComparison.Ordinal);
            return script[start..].TrimEnd('\'');
        }

        var from = script.IndexOf("mv -T '" + prefix, StringComparison.Ordinal) + "mv -T '".Length + prefix.Length;
        return script[from..script.IndexOf('\'', from)];
    }

    private string Listing(bool batchBranches = false)
    {
        var lines = new List<string>();
        if (_hasIds)
        {
            lines.Add("SQLBRANCH_FORMAT2CONTENT");
        }
        foreach (var (name, json) in _catalogs)
        {
            lines.Add($"SQLBRANCH_CATALOG|{name}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(json))}");
        }

        foreach (var ((name, dir), json) in _nested)
        {
            lines.Add($"SQLBRANCH_VMANIFEST|{name}|{dir}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(json))}");
        }

        foreach (var (name, manifest) in _images.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            var json = _rawManifests.GetValueOrDefault(name) ?? manifest.ToJson();
            lines.Add($"SQLBRANCH_IMAGE|{name}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(json))}");
        }

        if (batchBranches)
        {
            using var batch = new MemoryStream();
            using (var writer = new TarWriter(batch, TarEntryFormat.Gnu, leaveOpen: true))
            {
                foreach (var (name, json) in _branches)
                {
                    using var record = new MemoryStream(Encoding.UTF8.GetBytes(json));
                    writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, $"./{name}/branch.json") { DataStream = record });
                }
            }
            lines.Add("SQLBRANCH_BRANCHTAR|" + Convert.ToBase64String(batch.ToArray()));
        }
        else
        {
            foreach (var (name, json) in _branches)
            {
                lines.Add($"SQLBRANCH_BRANCHJSON|{name}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(json))}");
            }
        }

        return string.Join('\n', lines);
    }

    private void AddImage(string name, string source, long dataBytes = 8L << 20, DateTimeOffset? built = null)
    {
        _images[name] = new ImageManifest(
            ImageManifest.CurrentFormat, name, source, "16.0.4125.3",
            [new ImageFile(source, source + ".mdf", "data", dataBytes), new ImageFile(source + "_log", source + "_log.ldf", "log", 524_288)],
            "FULL", "SIMPLE", 268_435_456, LogRebuilt: true,
            built ?? new DateTimeOffset(2026, 11, 16, 10, 30, 0, TimeSpan.Zero),
            source + ".bak", new string('a', 64), new Dictionary<string, string>());
    }

    /// <summary>Makes the pool a format-2 pool, as the helper writes it (design D2).</summary>
    private void UseFormat2()
    {
        _world.Host.CredentialsJson = Format2Pool.Credentials();
    }

    private void AddVersion(string name, string source, string stamp = "20261201T090000000Z")
    {
        AddImage(name, source);
        _catalogs[name] = Format2Pool.Catalog(name, Format2Pool.VersionId(name, stamp));
    }

    /// <summary>An image with two versions: the older in the top folder, the newer, current one under <c>versions/</c>.</summary>
    private void AddTwoVersions(string name, string source)
    {
        var older = Format2Pool.VersionId(name, "20261201T020000000Z");
        var newer = Format2Pool.VersionId(name, "20261202T020000000Z");
        AddImage(name, source);
        _nested[(name, $"versions/{newer}")] = _images[name].ToJson();
        _catalogs[name] = new ImageCatalogFile(name, newer, [new ImageVersionRef(older, "."), new ImageVersionRef(newer, $"versions/{newer}")]).ToJson();
    }

    private void AddBranch(string name, string image, string? version) =>
        _branches[name] = $"{{\"image\":\"{image}\",\"imageVersion\":\"{version}\",\"cloneMode\":\"thin\",\"created\":\"2026-12-01T11:00:00Z\"}}";

    private void AddBranch(string name, string image) =>
        _branches[name] = $"{{\"image\":\"{image}\",\"cloneMode\":\"thin\",\"created\":\"2026-11-16T11:00:00Z\"}}";

    private (int Exit, JsonElement Json, string Err) Json(params string[] args)
    {
        var run = _world.Run([.. args, "--format", "json"]);
        return (run.Exit, JsonDocument.Parse(run.Out).RootElement, run.Err);
    }

    private static string Code(JsonElement json) => json.GetProperty("error").GetProperty("code").GetString()!;

    private static string Message(JsonElement json) => json.GetProperty("error").GetProperty("message").GetString()!;

    private bool Ran(string marker) => _scripts.Any(s => s.Contains(marker, StringComparison.Ordinal));

    // ---- 5.11: image list ----

    [Fact]
    public void The_list_shows_each_image_with_its_source_size_build_time_and_branch_count()
    {
        AddImage("shop", "Shop", 100L << 20, new DateTimeOffset(2026, 11, 16, 10, 30, 0, TimeSpan.Zero));
        AddImage("crm", "Crm", 8L << 20, new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        AddBranch("pr-142", "shop");
        AddBranch("pr-143", "shop");
        AddBranch("other", "elsewhere");
        _removing.Add(".removing-old");

        var text = _world.Run("image", "list");
        var json = Json("image", "list");

        Assert.Equal(0, text.Exit);
        var lines = text.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("NAME", lines[0], StringComparison.Ordinal);
        Assert.Contains("SOURCE DATABASE", lines[0], StringComparison.Ordinal);
        Assert.Contains("BRANCHES", lines[0], StringComparison.Ordinal);
        var crm = lines.Single(l => l.StartsWith("crm", StringComparison.Ordinal));
        var shop = lines.Single(l => l.StartsWith("shop", StringComparison.Ordinal));
        Assert.EndsWith("0", crm, StringComparison.Ordinal);
        Assert.EndsWith("2", shop, StringComparison.Ordinal);
        Assert.Contains("Shop", shop, StringComparison.Ordinal);
        Assert.Contains("2026-11-16 10:30 UTC", shop, StringComparison.Ordinal);
        Assert.DoesNotContain("old", text.Out, StringComparison.Ordinal);

        Assert.Equal(0, json.Exit);
        var images = json.Json.GetProperty("images").EnumerateArray().ToList();
        Assert.Equal(["crm", "shop"], images.Select(i => i.GetProperty("name").GetString()!).ToArray());
        var shopJson = images.Single(i => i.GetProperty("name").GetString() == "shop");
        Assert.Equal(2, shopJson.GetProperty("branches").GetInt32());
        Assert.Equal(["pr-142", "pr-143"], shopJson.GetProperty("branchNames").EnumerateArray().Select(b => b.GetString()!).ToArray());
        Assert.Equal(0, images.Single(i => i.GetProperty("name").GetString() == "crm").GetProperty("branches").GetInt32());
        Assert.Equal("Shop", shopJson.GetProperty("sourceDatabase").GetString());
        Assert.Equal((100L << 20) + 524_288, shopJson.GetProperty("sizeBytes").GetInt64());
        Assert.Equal("2026-11-16T10:30:00Z", shopJson.GetProperty("builtAt").GetString());
        Assert.Equal(2, shopJson.GetProperty("files").GetArrayLength());
    }

    [Fact]
    public void The_list_shows_the_snapshot_source_and_only_snapshots_have_a_parent()
    {
        AddImage("shop", "Shop");
        _images["shop"] = _images["shop"] with { BackupFile = "shop.bak" };
        _images["remote"] = _images["shop"] with { Name = "remote", BackupUrl = "https://example.com/shop.bak" };
        _images["logical"] = _images["shop"] with { Name = "logical", SourceType = "bacpac", BacpacFile = "shop.bacpac", BackupFile = null };
        _images["seed"] = _images["shop"] with { Name = "seed", SourceType = "scripts", BackupFile = null };
        _images["base1"] = _images["shop"] with
        {
            Name = "base1", SourceType = "branch", SourceDatabase = "dev1", BackupFile = null,
            Parent = new ImageParent("dev1", "shop", "shop@20261201T020000000Z"),
        };

        var text = _world.Run("image", "list");
        var json = Json("image", "list");

        Assert.Equal(0, text.Exit);
        var lines = text.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("branch dev1", lines.Single(l => l.StartsWith("base1", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("shop.bak", lines.Single(l => l.StartsWith("shop", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal(0, json.Exit);
        var images = json.Json.GetProperty("images").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!);
        var parent = images["base1"].GetProperty("parent");
        Assert.Equal("dev1", parent.GetProperty("branch").GetString());
        Assert.Equal("shop", parent.GetProperty("image").GetString());
        Assert.Equal("shop@20261201T020000000Z", parent.GetProperty("imageVersion").GetString());
        Assert.Equal(5, images.Count);
        Assert.All(images.Where(entry => entry.Key != "base1"), entry =>
            Assert.Equal(JsonValueKind.Null, entry.Value.GetProperty("parent").ValueKind));
    }

    [Fact]
    public void A_pool_without_images_lists_none_and_exits_0()
    {
        var text = _world.Run("image", "list");
        var json = Json("image", "list");

        Assert.Equal(0, text.Exit);
        Assert.Contains("No images", text.Out, StringComparison.Ordinal);
        Assert.Equal(0, json.Json.GetProperty("images").GetArrayLength());
    }

    [Fact]
    public void A_branch_file_that_cannot_be_read_counts_for_no_image_and_a_damaged_manifest_is_a_warning()
    {
        AddImage("shop", "Shop");
        AddImage("broken", "Broken");
        _rawManifests["broken"] = "{ not json";
        _branches["junk"] = "also not json";

        var run = _world.Run("image", "list");

        Assert.Equal(0, run.Exit);
        Assert.Contains("shop", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("broken", run.Out, StringComparison.Ordinal);
        Assert.Contains("/pool/images/broken", run.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stopped_engine_cannot_list_and_exits_3()
    {
        _world.Runtime.Containers["sqlbranch-engine"] = _world.Runtime.Containers["sqlbranch-engine"] with { Running = false };

        var json = Json("image", "list");

        Assert.Equal(3, json.Exit);
        Assert.Equal("engine_stopped", Code(json.Json));
    }

    // ---- 5.12: image rm ----

    [Fact]
    public void An_unused_image_is_renamed_before_it_is_deleted_and_then_not_listed()
    {
        AddImage("crm", "Crm");
        AddImage("shop", "Shop");

        var json = Json("image", "rm", "crm");

        Assert.Equal(0, json.Exit);
        Assert.Equal("crm", json.Json.GetProperty("image").GetProperty("name").GetString());
        Assert.True(json.Json.GetProperty("image").GetProperty("removed").GetBoolean());
        var rename = _scripts.FindIndex(s => s.Contains("mv -T '/pool/images/crm' '/pool/images/.removing-crm'", StringComparison.Ordinal));
        var delete = _scripts.FindIndex(s => s == "rm -rf '/pool/images/.removing-crm'");
        Assert.True(rename >= 0 && delete > rename, "The rename must come first, then the delete.");
        Assert.Equal(["sqlbranch:image:crm"], _world.Connector.TakenLocks.ToArray());
        Assert.Empty(_removing);

        var list = Json("image", "list");
        Assert.Equal(["shop"], list.Json.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray());
        Assert.Equal(0, _world.Run("status").Exit);
    }

    [Fact]
    public void An_unknown_image_exits_1_with_image_not_found_and_changes_nothing()
    {
        AddImage("shop", "Shop");

        var json = Json("image", "rm", "nope");

        Assert.Equal(1, json.Exit);
        Assert.Equal("image_not_found", Code(json.Json));
        Assert.Contains("nope", Message(json.Json), StringComparison.Ordinal);
        Assert.False(Ran("mv -T"));
        Assert.False(Ran("rm -rf"));
    }

    [Theory]
    [InlineData("../branches/pr-142")]
    [InlineData("Shop DB")]
    [InlineData("sqlbranch_x")]
    public void A_name_that_breaks_the_rules_exits_2_before_any_script_or_statement(string name)
    {
        AddImage("shop", "Shop");

        var json = Json("image", "rm", name);

        Assert.Equal(2, json.Exit);
        Assert.Equal("invalid_name", Code(json.Json));
        Assert.Empty(_scripts);
        Assert.Empty(_world.Connector.Statements);
        Assert.Empty(_world.Connector.Attempts);
    }

    [Fact]
    public void A_removal_that_is_already_half_done_for_the_name_is_not_overwritten()
    {
        AddImage("crm", "Crm");
        _removing.Add(".removing-crm");

        var json = Json("image", "rm", "crm");

        Assert.Equal(1, json.Exit);
        Assert.Contains("/pool/images/.removing-crm", Message(json.Json), StringComparison.Ordinal);
        Assert.True(_images.ContainsKey("crm"));
        Assert.False(Ran("rm -rf"));
    }

    [Fact]
    public void A_build_or_removal_of_the_same_name_that_is_running_makes_rm_exit_1_without_touching_files()
    {
        AddImage("crm", "Crm");
        _world.Connector.HeldLocks.Add("sqlbranch:image:crm");

        var json = Json("image", "rm", "crm");

        Assert.Equal(1, json.Exit);
        Assert.False(Ran("mv -T"));
        Assert.True(_images.ContainsKey("crm"));
    }

    [Fact]
    public void A_failed_delete_exits_1_names_the_leftover_and_status_then_reports_it()
    {
        AddImage("crm", "Crm");
        AddImage("shop", "Shop");
        _failDelete = true;

        var json = Json("image", "rm", "crm");

        Assert.Equal(1, json.Exit);
        Assert.Equal("operation_failed", Code(json.Json));
        Assert.Contains("/pool/images/.removing-crm", Message(json.Json), StringComparison.Ordinal);

        // The image is no longer listed, and a new branch could not be made from it.
        var list = Json("image", "list");
        Assert.Equal(["shop"], list.Json.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray());
        var again = Json("image", "rm", "crm");
        Assert.Equal(1, again.Exit);
        Assert.Equal("image_not_found", Code(again.Json));

        // status exits 1 and lists the leftover path.
        var status = Json("status");
        Assert.Equal(1, status.Exit);
        var mismatch = status.Json.GetProperty("mismatches").EnumerateArray().Single();
        Assert.Equal("image_removal", mismatch.GetProperty("kind").GetString());
        Assert.Contains("/pool/images/.removing-crm", mismatch.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    // ---- 5.13: the in-use check and --force ----

    [Fact]
    public void An_image_with_branches_is_refused_without_force_and_the_branches_are_listed()
    {
        AddImage("shop", "Shop");
        AddBranch("pr-142", "shop");
        AddBranch("pr-143", "shop");
        AddBranch("unrelated", "crm");

        var json = Json("image", "rm", "shop");

        Assert.Equal(1, json.Exit);
        Assert.Equal("image_in_use", Code(json.Json));
        var message = Message(json.Json);
        Assert.Contains("pr-142", message, StringComparison.Ordinal);
        Assert.Contains("pr-143", message, StringComparison.Ordinal);
        Assert.DoesNotContain("unrelated", message, StringComparison.Ordinal);
        Assert.Contains("--force", message, StringComparison.Ordinal);
        Assert.Contains("no longer be reset", message, StringComparison.Ordinal);
        Assert.DoesNotContain("--latest", message, StringComparison.Ordinal);
        Assert.True(_images.ContainsKey("shop"));
        Assert.False(Ran("mv -T"));
    }

    [Fact]
    public void Force_removes_an_image_in_use_and_never_touches_a_branch()
    {
        AddImage("shop", "Shop");
        AddBranch("pr-142", "shop");

        var json = Json("image", "rm", "shop", "--force");
        var text = _world.Run("image", "list");

        Assert.Equal(0, json.Exit);
        Assert.True(json.Json.GetProperty("image").GetProperty("forced").GetBoolean());
        Assert.Equal(["pr-142"], json.Json.GetProperty("image").GetProperty("branches").EnumerateArray().Select(b => b.GetString()!).ToArray());
        Assert.False(_images.ContainsKey("shop"));
        Assert.True(_branches.ContainsKey("pr-142"));
        // The scripts of the removal name the image folders only; none of them names the branches area.
        Assert.DoesNotContain(_scripts.Where(s => s != ImageCatalog.ListingScript), s => s.Contains("/pool/branches", StringComparison.Ordinal));
        // The branch's database is untouched too.
        Assert.DoesNotContain(_world.Connector.Statements, s => s.Contains("DROP", StringComparison.OrdinalIgnoreCase) || s.Contains("pr-142", StringComparison.Ordinal));
        Assert.Contains("No images", text.Out, StringComparison.Ordinal);

        AddImage("shop", "Shop");
        var forced = _world.Run("image", "rm", "shop", "--force");
        Assert.Equal(0, forced.Exit);
        Assert.Contains("no longer be reset", forced.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("--latest", forced.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Force_on_an_unused_image_is_the_same_as_no_force()
    {
        AddImage("crm", "Crm");

        var json = Json("image", "rm", "crm", "--force");

        Assert.Equal(0, json.Exit);
        Assert.Empty(json.Json.GetProperty("image").GetProperty("branches").EnumerateArray());
    }

    // ---- format 2: the per-name catalog (task 3.3) ----

    [Fact]
    public void On_a_format_2_pool_the_list_reads_each_catalog_and_shows_the_version_of_each_row()
    {
        UseFormat2();
        AddVersion("shop", "Shop");
        AddImage("legacy", "Legacy");

        var text = _world.Run("image", "list");
        var json = Json("image", "list");

        Assert.Equal(0, json.Exit);
        var images = json.Json.GetProperty("images").EnumerateArray().ToList();
        Assert.All(images, i => Assert.True(i.GetProperty("catalogReadable").GetBoolean()));
        Assert.Equal(["legacy", "shop"], images.Select(i => i.GetProperty("name").GetString()!).ToArray());
        Assert.Equal("shop@20261201T090000000Z", images.Single(i => i.GetProperty("name").GetString() == "shop").GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.Null, images.Single(i => i.GetProperty("name").GetString() == "legacy").GetProperty("version").ValueKind);
        Assert.Contains("VERSION", text.Out, StringComparison.Ordinal);
        Assert.Contains("shop@20261201T090000000Z", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void On_a_format_1_pool_the_list_has_version_null_and_the_0_2_2_columns_even_when_a_catalog_is_there()
    {
        AddImage("shop", "Shop");
        _catalogs["shop"] = Format2Pool.Catalog("shop", Format2Pool.VersionId("shop"));

        var text = _world.Run("image", "list");
        var json = Json("image", "list");

        Assert.Equal(JsonValueKind.Null, json.Json.GetProperty("images")[0].GetProperty("version").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.Json.GetProperty("images")[0].GetProperty("catalogReadable").ValueKind);
        Assert.DoesNotContain("VERSION", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void A_name_whose_catalog_has_no_current_version_does_not_exist_and_an_unreadable_catalog_is_listed()
    {
        UseFormat2();
        AddImage("gone", "Gone");
        _catalogs["gone"] = Format2Pool.Catalog("gone", null);
        AddImage("broken", "Broken");
        _catalogs["broken"] = "{not json";
        AddVersion("shop", "Shop");

        var json = Json("image", "list");

        Assert.Equal(["broken", "shop"], json.Json.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray());
        Assert.False(json.Json.GetProperty("images")[0].GetProperty("catalogReadable").GetBoolean());
    }

    [Fact]
    public void The_listing_script_does_not_touch_the_credentials_file()
    {
        // The file belongs to root (design D6), and the listing runs as the engine's user.
        Assert.DoesNotContain("credentials", ImageCatalog.ListingScript, StringComparison.Ordinal);
        Assert.DoesNotContain("credentials", ImageCatalog.ListingWithBranchBatchScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Image_list_reads_the_format_by_one_root_exec_and_starts_no_container_for_it()
    {
        _world.Host.CredentialsJson = Format2Pool.Credentials();
        AddVersion("crm", "Crm");

        Assert.Equal(0, _world.Run("image", "list").Exit);

        var root = Assert.Single(_world.Runtime.RootExecs);
        Assert.Equal(EngineCredentials.RereadScript, root.Command[2]);
        Assert.DoesNotContain(_world.Runtime.Runs, r => FakeContainerRuntime.ScriptOf(r).Contains("SQLBRANCH_CREDENTIALS=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Credentials_that_neither_the_exec_nor_a_container_can_read_count_as_format_1_only_without_format_2_content(bool ids, int exit)
    {
        _hasIds = ids;
        AddImage("shop", "Shop");
        var exec = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) => command[^1] == EngineCredentials.RereadScript
            ? FakeContainerRuntime.Fail(126, "exec failed")
            : exec(container, command);
        var run = _world.Runtime.RunHandler;
        _world.Runtime.RunHandler = spec => FakeContainerRuntime.ScriptOf(spec).Contains("SQLBRANCH_CREDENTIALS=", StringComparison.Ordinal)
            ? FakeContainerRuntime.Fail(1, "no such image")
            : run(spec);

        var list = Json("image", "list");

        Assert.Equal(exit, list.Exit);
        if (exit == 1)
        {
            Assert.Equal("operation_failed", Code(list.Json));
        }
    }

    [Fact]
    public void A_catalog_whose_dir_leaves_the_image_folder_is_an_unreadable_catalog()
    {
        UseFormat2();
        AddImage("shop", "Shop");
        var id = Format2Pool.VersionId("shop");
        _catalogs["shop"] = new ImageCatalogFile("shop", id, [new ImageVersionRef(id, "../..")]).ToJson();
        AddVersion("ok", "Ok");

        var json = Json("image", "list");

        Assert.Equal(["ok", "shop"], json.Json.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray());
        Assert.False(json.Json.GetProperty("images")[1].GetProperty("catalogReadable").GetBoolean());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void A_missing_credentials_file_counts_as_format_1_only_without_format_2_content(bool ids, int exit)
    {
        _world.Host.CredentialsJson = null;
        _hasIds = ids;
        AddImage("shop", "Shop");

        var list = Json("image", "list");

        Assert.Equal(exit, list.Exit);
        if (exit == 1)
        {
            Assert.Equal("operation_failed", Code(list.Json));
            Assert.Contains("credentials are missing", Message(list.Json), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Listing_without_a_pool_location_or_parsed_credentials_fails_before_any_exec()
    {
        var catalog = new ImageCatalog(_world.Runtime);

        await Assert.ThrowsAsync<ArgumentNullException>(() => catalog.ListAsync(CancellationToken.None));

        Assert.Empty(_scripts);
    }

    [Fact]
    public void A_pool_format_above_2_makes_the_list_exit_1_with_operation_failed()
    {
        _world.Host.CredentialsJson = """{"format":3,"engine":{"user":"sa","password":"x"}}""";

        var json = Json("image", "list");

        Assert.Equal(1, json.Exit);
        Assert.Equal("operation_failed", Code(json.Json));
        Assert.Contains("format 3", Message(json.Json), StringComparison.Ordinal);
    }

    [Fact]
    public void Remove_on_a_format_2_pool_removes_the_name_and_reports_the_version_ids()
    {
        UseFormat2();
        AddVersion("crm", "Crm");

        var rm = Json("image", "rm", "crm");
        var list = Json("image", "list");

        Assert.Equal(0, rm.Exit);
        Assert.Equal(["crm@20261201T090000000Z"], rm.Json.GetProperty("image").GetProperty("versions").EnumerateArray().Select(v => v.GetString()!).ToArray());
        Assert.Empty(list.Json.GetProperty("images").EnumerateArray());
    }

    [Fact]
    public void An_unused_image_with_two_versions_reports_every_id_newest_first()
    {
        UseFormat2();
        AddTwoVersions("shop", "Shop");

        var rm = Json("image", "rm", "shop");
        var list = Json("image", "list");

        Assert.Equal(0, rm.Exit);
        Assert.Equal(["shop@20261202T020000000Z", "shop@20261201T020000000Z"],
            rm.Json.GetProperty("image").GetProperty("versions").EnumerateArray().Select(v => v.GetString()!).ToArray());
        Assert.Empty(list.Json.GetProperty("images").EnumerateArray());
    }

    [Fact]
    public void A_branch_on_an_older_version_blocks_removal_and_keeps_both_versions_listed()
    {
        UseFormat2();
        AddTwoVersions("shop", "Shop");
        AddBranch("dev1", "shop", "shop@20261201T020000000Z");

        var rm = Json("image", "rm", "shop");
        var versions = Json("image", "list", "--versions");

        Assert.Equal(1, rm.Exit);
        Assert.Equal("image_in_use", Code(rm.Json));
        Assert.Contains("dev1", Message(rm.Json), StringComparison.Ordinal);
        Assert.Contains("--force", Message(rm.Json), StringComparison.Ordinal);
        Assert.Equal(2, versions.Json.GetProperty("versions").GetArrayLength());
        Assert.False(Ran("mv -T"));
    }

    [Fact]
    public void A_forced_removal_says_the_branches_can_only_be_reset_with_latest_on_format_2()
    {
        UseFormat2();
        AddVersion("crm", "Crm");
        AddBranch("dev1", "crm");

        var refused = Json("image", "rm", "crm");
        var forced = _world.Run("image", "rm", "crm", "--force");

        Assert.Contains("--latest", Message(refused.Json), StringComparison.Ordinal);
        Assert.Equal(0, forced.Exit);
        Assert.Contains("--latest", forced.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Build", "a build of 'shop' is running")]
    [InlineData("Import", "an import of 'shop' is running")]
    [InlineData("Prune", "a prune of 'shop' is running")]
    [InlineData("Removal", "a removal of 'shop' is running")]
    public void Removal_during_another_writer_is_catalog_busy_at_once_naming_the_holder(string holder, string text)
    {
        UseFormat2();
        AddTwoVersions("shop", "Shop");
        var clock = new AdvancingClock();
        _world.Clock = clock;
        _world.Connector.HeldLocks.Add(EngineLocks.Image("shop"));
        _world.Connector.HeldSharedLocks.Add(ImageWriterLocks.Marker("shop", Enum.Parse<ImageWriterKind>(holder)));

        var rm = Json("image", "rm", "shop", "--force");
        var versions = Json("image", "list", "--versions");

        Assert.Equal(1, rm.Exit);
        Assert.Equal("catalog_busy", Code(rm.Json));
        Assert.Contains(text, Message(rm.Json), StringComparison.Ordinal);
        Assert.Empty(clock.Delays);
        Assert.False(Ran("mv -T"));
        Assert.Equal(2, versions.Json.GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public void A_removal_marks_its_reservation_and_waits_for_running_resets_until_publish_wait_then_leaves_every_version()
    {
        UseFormat2();
        AddTwoVersions("shop", "Shop");
        AddBranch("dev1", "shop", "shop@20261202T020000000Z");
        var clock = new AdvancingClock();
        _world.Clock = clock;
        var catalog = CatalogLocks.Catalog("shop");
        var marker = ImageWriterLocks.Marker("shop", ImageWriterKind.Removal);
        var connector = _world.Connector;
        connector.HeldSharedLocks.Add(catalog);
        var markerRequest = -1;
        connector.OnTakeLock = name =>
        {
            if (name == marker)
            {
                markerRequest = connector.Parameters.Count - 1;
            }
        };

        var rm = Json("image", "rm", "shop", "--force");
        var versions = Json("image", "list", "--versions");

        Assert.Equal(1, rm.Exit);
        Assert.Equal("catalog_busy", Code(rm.Json));
        Assert.Contains("'shop'", Message(rm.Json), StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var firstCatalogRequest = connector.Parameters.FindIndex(p => Equals(p.GetValueOrDefault("resource"), catalog));
        Assert.True(markerRequest >= 0 && firstCatalogRequest > markerRequest,
            "Expected the removal marker lock before the first catalog lock request.");
        Assert.Contains("Waiting for operations on image 'shop'", rm.Err, StringComparison.Ordinal);
        Assert.False(Ran("mv -T"));
        Assert.Equal(2, versions.Json.GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public void A_create_that_finishes_during_the_wait_of_a_protected_removal_counts_as_a_branch()
    {
        UseFormat2();
        AddVersion("crm", "Crm");
        var clock = new AdvancingClock();
        _world.Clock = clock;
        _world.Connector.HeldSharedLocks.Add(CatalogLocks.Catalog("crm"));
        clock.OnDelay = () =>
        {
            if (clock.Elapsed >= TimeSpan.FromMinutes(1) && _world.Connector.HeldSharedLocks.Remove(CatalogLocks.Catalog("crm")))
            {
                AddBranch("tmp1", "crm", "crm@20261201T090000000Z");
            }
        };

        var rm = Json("image", "rm", "crm");
        var list = Json("image", "list");

        Assert.Equal(1, rm.Exit);
        Assert.Equal("image_in_use", Code(rm.Json));
        Assert.Contains("tmp1", Message(rm.Json), StringComparison.Ordinal);
        Assert.Contains("--force", Message(rm.Json), StringComparison.Ordinal);
        Assert.False(Ran("mv -T"));
        Assert.Single(list.Json.GetProperty("images").EnumerateArray());
    }

    [Fact]
    public void Format_2_removal_checks_branch_references_in_one_batched_read()
    {
        UseFormat2();
        AddVersion("crm", "Crm");
        AddBranch("unrelated", "shop");
        AddBranch("dev9", "crm");

        var rm = Json("image", "rm", "crm");

        Assert.Equal(1, rm.Exit);
        Assert.Equal("image_in_use", Code(rm.Json));
        Assert.Contains("dev9", Message(rm.Json), StringComparison.Ordinal);
        Assert.DoesNotContain("unrelated", Message(rm.Json), StringComparison.Ordinal);
        Assert.Single(_scripts, s => s == ImageCatalog.ListingWithBranchBatchScript);
        Assert.DoesNotContain(ImageCatalog.ListingScript, _scripts);
        Assert.False(Ran("mv -T"));
    }

    [Fact]
    public void Remove_on_a_format_1_pool_reports_no_versions()
    {
        AddImage("crm", "Crm");

        var rm = Json("image", "rm", "crm");

        Assert.Equal(0, rm.Exit);
        Assert.Equal(0, rm.Json.GetProperty("image").GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public void Remove_of_an_image_an_older_client_wrote_reports_no_versions()
    {
        UseFormat2();
        AddImage("crm", "Crm");

        var rm = Json("image", "rm", "crm");

        Assert.Equal(0, rm.Exit);
        Assert.Equal(0, rm.Json.GetProperty("image").GetProperty("versions").GetArrayLength());
        Assert.Empty(Json("image", "list").Json.GetProperty("images").EnumerateArray());
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void List_an_image_with_an_unreadable_catalog_and_status_names_the_repair(bool hasManifest)
    {
        UseFormat2();
        if (hasManifest)
        {
            AddImage("crm", "Crm");
        }
        _catalogs["crm"] = "{not json";

        var list = Json("image", "list");
        Assert.Equal(0, list.Exit);
        var row = Assert.Single(list.Json.GetProperty("images").EnumerateArray());
        Assert.Equal("crm", row.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("version").ValueKind);
        Assert.False(row.GetProperty("catalogReadable").GetBoolean());
        Assert.Contains("catalog unreadable", _world.Run("image", "list").Out, StringComparison.Ordinal);
        var status = Json("status");
        Assert.Equal(1, status.Exit);
        Assert.Contains("sqlbranch image rm crm", status.Json.GetProperty("mismatches")[0].GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal("{not json", _catalogs["crm"]);
        Assert.False(Ran("mv -T"));
    }

    [Fact]
    public void Export_of_an_image_with_an_unreadable_catalog_exits_1_operation_failed_naming_image_rm_and_writes_no_file()
    {
        UseFormat2();
        AddImage("crm", "Crm");
        _catalogs["crm"] = "{not json";
        var destination = Path.Combine(Path.GetTempPath(), "unreadable-catalog-" + Guid.NewGuid().ToString("N") + ".sbimg");
        _world.Directories.Add(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));

        var export = Json("image", "export", "crm", "--to", destination);

        Assert.Equal(1, export.Exit);
        Assert.Equal("operation_failed", Code(export.Json));
        Assert.Contains("sqlbranch image rm crm", Message(export.Json), StringComparison.Ordinal);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void Remove_an_image_with_an_unreadable_catalog_reports_no_versions_and_keeps_the_mark()
    {
        UseFormat2();
        AddImage("crm", "Crm");
        _catalogs["crm"] = "{not json";

        var removed = Json("image", "rm", "crm");
        Assert.Equal(0, removed.Exit);
        Assert.Empty(removed.Json.GetProperty("image").GetProperty("versions").EnumerateArray());
        Assert.Empty(Json("image", "list").Json.GetProperty("images").EnumerateArray());
        Assert.DoesNotContain(_scripts.Where(s => s is not (ImageCatalog.ListingScript or ImageCatalog.ListingWithBranchBatchScript)), s => s.Contains("/pool/images/.ids", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Image_list_and_export_with_unreadable_credentials_refuse_format_2_content(bool ids, bool catalog)
    {
        _world.Host.CredentialsJson = "{not json";
        _hasIds = ids;
        AddImage("shop", "Shop");
        if (catalog)
        {
            _catalogs["shop"] = Format2Pool.Catalog("shop", Format2Pool.VersionId("shop"));
        }

        var list = Json("image", "list");
        Assert.Equal(ids || catalog ? 1 : 0, list.Exit);
        if (ids || catalog)
        {
            var text = _world.Run("image", "list");
            Assert.Equal(1, text.Exit);
            Assert.DoesNotContain("shop", text.Out, StringComparison.Ordinal);
            Assert.DoesNotContain("NAME", text.Out, StringComparison.Ordinal);
            _world.Directories.Add(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));
            var export = Json("image", "export", "shop", "--to", Path.Combine(Path.GetTempPath(), "unreadable-credentials.sbimg"));
            foreach (var result in new[] { list, export })
            {
                Assert.Equal(1, result.Exit);
                Assert.Equal("operation_failed", Code(result.Json));
                Assert.Equal($"The engine credentials file in {FakeInitHost.PoolDir} is not valid.", Message(result.Json));
                Assert.False(result.Json.TryGetProperty("images", out _));
            }
        }
    }

}
