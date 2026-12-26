using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

public class ImageBuildSnapshotTests
{
    private readonly SnapshotWorld _world = new();

    private const string BuildFolder = "/pool/build/7f3a";

    private const string Temporary = "sqlbranch_build_7f3a";

    private Task<SqlBranchException> FailsAsync(ImageBuilder? builder = null, string image = "base1") =>
        Assert.ThrowsAsync<SqlBranchException>(() => _world.SnapshotAsync(builder, image));

    private bool Sent(string statement) => _world.Connector.Statements.Any(s => s.Contains(statement, StringComparison.Ordinal));

    [Fact]
    public async Task A_snapshot_runs_its_steps_in_order()
    {
        var steps = new List<string>();

        var result = await _world.SnapshotAsync(_world.Builder((step, _) =>
        {
            steps.Add(step);
            return Task.CompletedTask;
        }));

        Assert.Equal(ImageBuilder.StepNames(ImageSource.Branch), steps);
        Assert.Equal(CloneMode.Thin, result.Mode);
        Assert.Null(result.Version);
        var manifest = result.Manifest;
        Assert.Equal("base1", manifest.Name);
        Assert.Equal("branch", manifest.SourceType);
        Assert.Equal("dev1", manifest.SourceDatabase);
        Assert.Equal("FULL", manifest.OriginalRecoveryModel);
        Assert.Equal("FULL", manifest.SealedRecoveryModel);
        Assert.Equal(524_288, manifest.OriginalLogSizeBytes);
        Assert.Equal("disabled", manifest.ServiceBroker);
        Assert.Null(manifest.BackupFile);
        Assert.Null(manifest.BackupUrl);
        Assert.Null(manifest.BackupSha256);
        Assert.Null(manifest.BacpacFile);
        Assert.Null(manifest.BacpacUrl);
        Assert.Null(manifest.BacpacSha256);
        Assert.Empty(manifest.Scripts);
        Assert.Empty(manifest.PostScripts);
        Assert.Equal(new ImageParent("dev1", "shop", null), manifest.Parent);
        // The recovery model is kept, and set again after the new log.
        Assert.False(Sent("SET RECOVERY SIMPLE"));
        Assert.True(Sent("SET RECOVERY FULL"));
        // No script login, and the owner is not changed.
        Assert.False(Sent("CREATE LOGIN"));
        Assert.False(Sent("ALTER AUTHORIZATION"));
        Assert.DoesNotContain(_world.Connector.Statements, s => s.Contains("SNAPSHOT_BACKUP = OFF", StringComparison.OrdinalIgnoreCase));
        Assert.True(_world.Ran($"rm -rf '{BuildFolder}'"));
        Assert.False(_world.Ran("rm -rf '/pool/images/base1'"));
    }

    private sealed class PublicationClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(2, "base1@20261226T100000000Z")]
    public async Task The_version_of_a_snapshot_depends_on_the_pool_format(int format, string? version)
    {
        if (format == 2)
        {
            Format2Pool.Apply(_world.World.World);
        }

        var result = await _world.SnapshotAsync(_world.Builder(time: new PublicationClock()));

        Assert.Equal(version, result.Version);
    }

    [Theory]
    [InlineData(true, "shop@20261201T020000000Z", "shop@20261201T020000000Z")]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    public async Task A_snapshot_records_the_base_from_before_the_pause(bool known, string? version, string? expected)
    {
        Format2Pool.Apply(_world.World.World);
        _world.World.Manifest = _world.World.Manifest with { PostScripts = [new ScriptFile("mask.sql", new string('a', 64))] };
        _world.World.AddBranch("dev1", imageVersion: version, baseKnown: known);
        _world.OnPause = () => _world.World.AddBranch("dev1", "other");

        var manifest = (await _world.SnapshotAsync()).Manifest;

        Assert.Equal(1, manifest.Format);
        Assert.Equal(new ImageParent("dev1", "shop", expected), manifest.Parent);
        Assert.Empty(manifest.PostScripts);
        Assert.Equal(manifest.Parent, ImageManifest.FromJson(manifest.ToJson()).Parent);
    }

    [Fact]
    public async Task A_published_snapshot_returns_the_mode_of_its_only_probe()
    {
        Format2Pool.Apply(_world.World.World);
        var runtime = _world.World.World.Runtime;
        var exec = runtime.ExecHandler;
        var probes = 0;
        runtime.ExecHandler = (container, command) =>
            command[2].Contains("SQLBRANCH_PROBE=", StringComparison.Ordinal) && ++probes > 1
                ? FakeContainerRuntime.Ok()
                : exec(container, command);

        var result = await _world.SnapshotAsync(_world.Builder(time: new PublicationClock()));

        Assert.NotNull(result.Version);
        Assert.Equal(CloneMode.Thin, result.Mode);
        Assert.Equal(1, probes);
    }

    [Fact]
    public async Task Prune_skips_an_expired_branch_while_it_is_snapshotted()
    {
        _world.Connector.TrackSessionLocks = true;
        _world.World.Records["dev1"] = (_world.World.RecordOf("dev1") with
        {
            Ephemeral = true,
            ExpiresAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        }).ToJson();
        (int Exit, string Out, string Err) prune = default;
        _world.Copy = () =>
        {
            prune = _world.World.Run("branch", "prune", "--format", "json");
            return FakeContainerRuntime.Ok();
        };

        await _world.SnapshotAsync();

        Assert.Equal(0, prune.Exit);
        using var json = System.Text.Json.JsonDocument.Parse(prune.Out!);
        Assert.Equal("dev1", Assert.Single(json.RootElement.GetProperty("skipped").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Every_file_is_named_at_the_first_attach_logs_too()
    {
        _world.Files.Add(new FakeFile(3, "ROWS", "two", "/pool/branches/dev1/data/two.ndf", 1 << 20));
        _world.Files.Add(new FakeFile(4, "LOG", "log2", "/pool/branches/dev1/data/log2.ldf", 1 << 20));

        await _world.SnapshotAsync();

        var attach = _world.Connector.Statements.First(s => s.StartsWith($"CREATE DATABASE [{Temporary}]", StringComparison.Ordinal));
        Assert.Equal(
            $"CREATE DATABASE [{Temporary}] ON (FILENAME = N'{BuildFolder}/Shop.mdf'), (FILENAME = N'{BuildFolder}/Shop_log.ldf'), " +
            $"(FILENAME = N'{BuildFolder}/two.ndf'), (FILENAME = N'{BuildFolder}/log2.ldf') FOR ATTACH;",
            attach);
        // Both logs go before the new one is written.
        Assert.True(_world.Ran($"rm -f '{BuildFolder}/Shop_log.ldf' '{BuildFolder}/log2.ldf'"));
    }

    [Fact]
    public async Task The_source_lock_ends_with_the_pause_and_the_others_at_the_end()
    {
        await _world.SnapshotAsync();

        Assert.Equal(
            ["sqlbranch:image:base1", "sqlbranch:branch:dev1", "sqlbranch:build:7f3a", "sqlbranch:pause:7f3a"],
            _world.Connector.TakenLocks);
        Assert.Equal(["sqlbranch:pause:7f3a", "sqlbranch:branch:dev1"], _world.Connector.ReleasedLocks);
        var released = _world.IndexOf("release: sqlbranch:branch:dev1");
        Assert.True(_world.Timeline.IndexOf("copy") < released);
        Assert.True(released < _world.IndexOf($"CREATE DATABASE [{Temporary}]"));
    }

    [Fact]
    public async Task The_second_list_of_files_is_the_one_that_is_copied()
    {
        // Sizes may differ between the two checks; the copy takes the files of the second one.
        _world.OnPause = () => _world.Files[0] = _world.Files[0] with { Bytes = 16L << 20 };

        await _world.SnapshotAsync();

        Assert.Contains("/pool/branches/dev1/data/Shop.mdf", _world.CopyCommand);
        Assert.True(_world.Timeline.IndexOf("pause") < _world.Timeline.IndexOf("copy"));
    }

    [Fact]
    public async Task A_change_between_the_checks_ends_the_pause_and_copies_nothing()
    {
        _world.OnPause = () => _world.Files.Add(new FakeFile(3, "ROWS", "late", "/pool/branches/dev1/data/late.ndf", 1 << 20));

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Equal("Branch dev1 changed while the snapshot started; run it again.", error.Message);
        Assert.DoesNotContain("copy", _world.Timeline);
        Assert.True(_world.Ran("release: sqlbranch:pause:7f3a"));
        Assert.False(Sent($"CREATE DATABASE [{Temporary}]"));
        Assert.True(_world.Ran($"rm -rf '{BuildFolder}'"));
    }

    [Fact]
    public async Task A_path_outside_the_build_folder_is_detached_and_never_dropped()
    {
        _world.AttachedFiles = named => [.. named, "/pool/branches/dev1/data/Shop.mdf"];

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Contains("outside its build folder", error.Message, StringComparison.Ordinal);
        Assert.Contains("/pool/branches/dev1/data/Shop.mdf", error.Message, StringComparison.Ordinal);
        Assert.Contains("These files belong to branch dev1, were not touched and must not be deleted", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("The cleanup could not remove", error.Message, StringComparison.Ordinal);
        Assert.False(Sent("DROP DATABASE"));
        Assert.True(Sent("sp_detach_db"));
        Assert.DoesNotContain(Temporary, _world.Connector.Databases.Keys);
        Assert.False(_world.Ran("rm -f '/pool/branches"));
        Assert.False(_world.Ran("rm -rf '/pool/branches"));
    }

    [Fact]
    public async Task A_missing_file_after_the_attach_discards_the_snapshot()
    {
        _world.AttachedFiles = named => [.. named.Take(1)];

        var error = await FailsAsync();

        Assert.Contains("1 files after it was attached, and 2 were copied", error.Message, StringComparison.Ordinal);
        Assert.True(Sent("DROP DATABASE"));
    }

    [Fact]
    public async Task An_existing_database_with_no_file_list_keeps_its_database_and_folder()
    {
        _world.AttachedFiles = _ => [];

        var error = await FailsAsync();

        Assert.Contains("file list is empty", error.Message, StringComparison.Ordinal);
        Assert.Contains($"the temporary database {Temporary} and its build folder {BuildFolder}", error.Message, StringComparison.Ordinal);
        Assert.Contains(Temporary, _world.Connector.Databases.Keys);
        Assert.False(Sent("DROP DATABASE"));
        Assert.False(Sent("sp_detach_db"));
        Assert.False(_world.Ran($"rm -rf '{BuildFolder}'"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_failure_after_each_step_undoes_what_the_snapshot_made(int format)
    {
        foreach (var step in ImageBuilder.StepNames(ImageSource.Branch).Concat(format == 2 ? ["catalog"] : []))
        {
            var world = new SnapshotWorld();
            if (format == 2)
            {
                Format2Pool.Apply(world.World.World);
            }

            var builder = world.Builder((name, _) => name == step ? throw new InvalidOperationException("injected") : Task.CompletedTask);

            var error = await Assert.ThrowsAnyAsync<Exception>(() => world.SnapshotAsync(builder));

            Assert.Contains("injected", error.Message, StringComparison.Ordinal);
            var steps = ImageBuilder.StepNames(ImageSource.Branch).ToList();
            var at = step == "catalog" ? steps.Count : steps.IndexOf(step);
            bool Reached(string name) => at >= steps.IndexOf(name);
            Assert.Equal(Reached("build-folder"), world.Ran($"rm -rf '{BuildFolder}'"));
            Assert.Equal(Reached("clone"), world.Timeline.Contains("copy"));
            Assert.DoesNotContain(Temporary, world.Connector.Databases.Keys);
            // As for a build, a first version that fails after its publication is removed again.
            Assert.Equal(Reached("seal"), world.Ran("rm -rf '/pool/images/base1'"));
            Assert.Empty(world.Connector.HeldLocks);
            Assert.Equal(world.Connector.SessionsOpened, world.Connector.SessionsDisposed);
            Assert.Equal(world.Connector.PauseSessionsOpened, world.Connector.PauseSessionsDisposed);
            // Nothing of the source is ever removed or changed.
            Assert.False(world.Ran("rm -rf '/pool/branches"));
            Assert.DoesNotContain(world.Connector.Statements, s => s.Contains("[dev1]", StringComparison.Ordinal) && !s.Contains("SNAPSHOT_BACKUP", StringComparison.Ordinal) && !s.Contains("sys.filegroups", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(1, "yes")]
    [InlineData(2, "no")]
    public async Task A_taken_image_name_is_refused_before_any_pause(int format, string exists)
    {
        if (format == 2)
        {
            Format2Pool.Apply(_world.World.World);
        }

        var handler = _world.World.World.Runtime.ExecHandler;
        _world.World.World.Runtime.ExecHandler = (container, command) =>
        {
            var script = command.Count >= 3 ? command[2] : string.Empty;
            if (script.Contains("SQLBRANCH_EXISTS=", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok("SQLBRANCH_EXISTS=" + exists);
            }

            if (format == 2 && script.Contains("SQLBRANCH_CATALOG", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok("SQLBRANCH_CATALOGFILE=" + Convert.ToBase64String(
                    System.Text.Encoding.UTF8.GetBytes(Format2Pool.Catalog("shop", Format2Pool.VersionId("shop")))));
            }

            return handler(container, command);
        };
        if (format == 2)
        {
            _world.World.Catalog = Format2Pool.Catalog("shop", Format2Pool.VersionId("shop"));
        }

        var error = await FailsAsync(image: "shop");

        Assert.Equal(ErrorCodes.ImageExists, error.Code);
        Assert.Equal(0, _world.Connector.PauseSessionsOpened);
        Assert.False(_world.Ran("mkdir '/pool/build/"));
    }

    [Fact]
    public async Task An_image_that_is_being_built_is_image_exists_before_any_pause()
    {
        _world.Connector.HeldLocks.Add(EngineLocks.Image("base1"));

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.ImageExists, error.Code);
        Assert.Equal(0, _world.Connector.PauseSessionsOpened);
    }

    [Fact]
    public async Task A_branch_that_another_command_holds_is_refused_at_once()
    {
        _world.Connector.HeldLocks.Add(EngineLocks.Branch("dev1"));

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Contains("'dev1'", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, _world.Connector.PauseSessionsOpened);
        Assert.False(_world.Ran("mkdir '/pool/build/"));
    }

    private (int Exit, string Out, string Err) SecondSnapshot()
    {
        var error = Assert.ThrowsAsync<SqlBranchException>(() => _world.SnapshotAsync(image: "base2")).GetAwaiter().GetResult();
        return (error.Code.ExitCode == ExitCode.OperationFailed ? 1 : 0, $"{error.Code.Code} {error.Message}", string.Empty);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("rm")]
    [InlineData("snapshot")]
    public async Task A_snapshot_holds_the_branch_against_other_commands_until_the_pause_is_over(string other)
    {
        _world.Connector.TrackSessionLocks = true;
        (int Exit, string Out, string Err) run = default;
        _world.Copy = () =>
        {
            run = other == "snapshot" ? SecondSnapshot() : _world.World.Run("branch", other, "dev1", "--format", "json");
            return FakeContainerRuntime.Ok();
        };

        await _world.SnapshotAsync();

        Assert.Equal(1, run.Exit);
        Assert.Contains("operation_failed", run.Out, StringComparison.Ordinal);
        Assert.Contains("dev1", run.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unfinished_pool_upgrade_refuses()
    {
        _world.World.World.Host.CredentialsJson = Format2Pool.Credentials(UpgradeRecord.Running);

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolUpgradeRequired, error.Code);
        Assert.Equal(0, _world.Connector.PauseSessionsOpened);
    }

    [Fact]
    public async Task A_pool_without_room_refuses_before_a_folder_is_made()
    {
        _world.World.FreeBytes = (128L << 20) - 1;

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.False(_world.Ran("mkdir '/pool/build/"));
        Assert.Equal(0, _world.Connector.PauseSessionsOpened);
    }

    [Fact]
    public async Task A_full_pool_refuses_before_the_probe_can_make_a_file()
    {
        _world.World.FreeBytes = 0;
        var runtime = _world.World.World.Runtime;
        var exec = runtime.ExecHandler;
        var probed = false;
        runtime.ExecHandler = (container, command) =>
        {
            if (command[2].Contains("SQLBRANCH_PROBE=", StringComparison.Ordinal))
            {
                probed = true;
                return FakeContainerRuntime.Ok();
            }

            return exec(container, command);
        };

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.Contains("needs 128 MiB and 0 B is available", error.Message, StringComparison.Ordinal);
        Assert.False(probed);
        Assert.False(_world.Ran("mkdir '/pool/build/"));
    }

    [Fact]
    public async Task A_copy_that_does_not_fit_names_the_needed_and_available_space()
    {
        _world.World.World.Host.EngineProbe = "copy";
        _world.World.FreeBytes = 130L << 20;

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.Contains("needs 136.5 MiB and 130 MiB is available", error.Message, StringComparison.Ordinal);
        Assert.False(_world.Ran("mkdir '/pool/build/"));
    }

    [Fact]
    public async Task Copy_mode_says_that_writes_wait_before_the_pause_and_requireThin_is_ignored()
    {
        _world.World.World.Host.EngineProbe = "copy";
        _world.World.World.Environment["SQLBRANCH_REQUIRE_THIN"] = "true";
        _world.Files[0] = _world.Files[0] with { Bytes = (10L << 30) - 524_288 };
        var saidBeforeThePause = 0;
        _world.OnPause = () => saidBeforeThePause = _world.ProgressLines.Count;

        var result = await _world.SnapshotAsync();

        Assert.Equal(CloneMode.Copy, result.Mode);
        Assert.Equal(1, saidBeforeThePause);
        Assert.Equal(
            "Copying 10 GiB. Writes to branch dev1 wait until the copy ends. The copy limit is 1024 s. Clients with a shorter command timeout (often 30 s) can fail.",
            Assert.Single(_world.ProgressLines));
        Assert.DoesNotContain("--reflink=always", _world.CopyCommand);
    }

    [Fact]
    public async Task A_thin_snapshot_has_no_notice()
    {
        await _world.SnapshotAsync();

        Assert.Empty(_world.ProgressLines);
        Assert.Contains("--reflink=always", _world.CopyCommand);
    }

    [Fact]
    public async Task A_copy_that_could_not_be_seen_to_end_keeps_the_build_folder_and_names_it()
    {
        _world.Copy = () => FakeContainerRuntime.Fail(1, "cp: error: Input/output error");
        _world.CopyStops = false;

        var error = await FailsAsync();

        Assert.Contains("Input/output error", error.Message, StringComparison.Ordinal);
        Assert.Contains($"{BuildFolder} (the copy into it could not be seen to have ended", error.Message, StringComparison.Ordinal);
        Assert.False(_world.Ran($"rm -rf '{BuildFolder}'"));
    }

    [Fact]
    public async Task A_build_folder_that_cannot_be_deleted_is_named_with_the_first_failure()
    {
        _world.Copy = () => FakeContainerRuntime.Fail(1, "cp: error: Input/output error");
        _world.World.FailScript = script => script == $"rm -rf '{BuildFolder}'";

        var error = await FailsAsync();

        Assert.Contains("Input/output error", error.Message, StringComparison.Ordinal);
        Assert.Contains(BuildFolder, error.Message, StringComparison.Ordinal);
        Assert.Contains("'sqlbranch status' lists what is left", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_full_pool_during_the_copy_is_pool_full()
    {
        _world.Copy = () => FakeContainerRuntime.Fail(1, "cp: error writing: No space left on device");

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.Contains("The pool ran out of space", error.Message, StringComparison.Ordinal);
        Assert.Contains("cp: error writing: No space left on device", error.Message, StringComparison.Ordinal);
        Assert.True(_world.Ran($"rm -rf '{BuildFolder}'"));
    }

    [Fact]
    public async Task A_full_pool_during_the_attach_is_pool_full()
    {
        _world.OnStatement = sql =>
        {
            if (sql.EndsWith(" FOR ATTACH;", StringComparison.Ordinal))
            {
                throw new EngineSqlException("There is not enough space: OS error 28(No space left on device).", [5149], 16);
            }
        };

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.True(_world.Ran($"rm -rf '{BuildFolder}'"));
    }

    [Theory]
    [InlineData(1101, 2L << 20, false, true)]
    [InlineData(1105, 2L << 20, false, true)]
    [InlineData(1105, 2L << 30, false, false)]
    [InlineData(1105, 2L << 20, true, false)]
    public async Task A_file_allocation_error_needs_low_free_space_to_be_pool_full(int number, long free, bool freeReadFails, bool full)
    {
        var original = new EngineSqlException("Could not allocate space in the filegroup.", [number], 17);
        _world.OnStatement = sql =>
        {
            if (sql.EndsWith(" FOR ATTACH;", StringComparison.Ordinal))
            {
                _world.World.FreeBytes = free;
                _world.World.FailScript = script => freeReadFails && script.Contains("SQLBRANCH_FREE=", StringComparison.Ordinal);
                throw original;
            }
        };

        if (full)
        {
            var error = await FailsAsync();

            Assert.Equal(ErrorCodes.PoolFull, error.Code);
            Assert.Contains("The pool is almost full (2 MiB free), which probably caused the failure", error.Message, StringComparison.Ordinal);
            Assert.Contains(original.Message, error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Same(original, await Assert.ThrowsAsync<EngineSqlException>(() => _world.SnapshotAsync()));
        }
    }

    [Fact]
    public async Task A_raw_sql_error_reading_the_attached_files_can_be_pool_full()
    {
        var original = ImageBuildUrlTests.RealSqlException(823, 24, "The operating system returned error 31.");
        var rows = _world.Connector.RowsHandler!;
        var readFailed = false;
        _world.Connector.RowsHandler = (sql, parameters) =>
        {
            if (!readFailed && sql.StartsWith("SELECT name, physical_name, type_desc", StringComparison.Ordinal))
            {
                readFailed = true;
                _world.World.FreeBytes = 2L << 20;
                throw original;
            }

            return rows(sql, parameters);
        };

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.Contains("The pool is almost full (2 MiB free)", error.Message, StringComparison.Ordinal);
        Assert.Contains(original.Message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Low_free_space_does_not_relabel_a_snapshot_error_without_no_space_left()
    {
        _world.Copy = () =>
        {
            _world.World.FreeBytes = 0;
            return FakeContainerRuntime.Fail(1, "cp: Permission denied");
        };

        var error = await FailsAsync();

        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Contains("Permission denied", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_attach_that_breaks_the_connection_waits_for_the_old_build_lock_before_cleanup(bool released)
    {
        var lost = false;
        var sessions = 0;
        var clock = new AdvancingClock();
        var lockName = EngineLocks.Build("7f3a");
        _world.OnStatement = sql =>
        {
            if (sql.EndsWith(" FOR ATTACH;", StringComparison.Ordinal))
            {
                // Severity 20 and above closes the connection; the database is left behind.
                _world.Connector.Databases[Temporary] = [$"{BuildFolder}/Shop.mdf"];
                _world.Connector.HeldLocks.Add(lockName);
                clock.OnDelay = () =>
                {
                    Assert.False(Sent("DROP DATABASE"));
                    Assert.False(Sent("sp_detach_db"));
                    Assert.DoesNotContain($"sh: rm -f '{BuildFolder}/.reserve'", _world.Timeline);
                    if (released && clock.Elapsed >= TimeSpan.FromSeconds(1))
                    {
                        _world.Connector.HeldLocks.Remove(lockName);
                    }
                };
                _world.World.FreeBytes = 256 << 10;
                _world.Connector.ScalarHandler = probe =>
                {
                    if (probe != "SELECT 1" || lost)
                    {
                        return null;
                    }

                    lost = true;
                    throw new InvalidOperationException("The connection is closed.");
                };
                sessions = _world.Connector.SessionsOpened;
                throw new EngineSqlException("The operating system returned error 31 to SQL Server during a read.", [823], 24);
            }
        };

        var error = await FailsAsync(_world.Builder(time: clock));

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.Contains("error 31", error.Message, StringComparison.Ordinal);
        Assert.Equal(sessions + 1, _world.Connector.SessionsOpened);
        Assert.Equal(_world.Connector.SessionsOpened, _world.Connector.SessionsDisposed);
        Assert.Equal(TimeSpan.FromSeconds(released ? 1 : 30), clock.Elapsed);
        Assert.Equal(released, _world.Ran($"rm -rf '{BuildFolder}'"));
        Assert.Equal(released, Sent("DROP DATABASE"));
        Assert.Equal(!released, _world.Connector.Databases.ContainsKey(Temporary));
        Assert.Equal(released ? 2 : 1, _world.Connector.TakenLocks.Count(resource => resource == lockName));
        if (!released)
        {
            Assert.Contains($"the temporary database {Temporary} and its build folder {BuildFolder}", error.Message, StringComparison.Ordinal);
            Assert.Contains("the build lock could not be taken within 30 seconds", error.Message, StringComparison.Ordinal);
            Assert.False(Sent("sp_detach_db"));
            Assert.DoesNotContain($"sh: rm -f '{BuildFolder}/.reserve'", _world.Timeline);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_cancel_during_the_copy_is_final_and_says_so(int exit)
    {
        using var cancel = new CancellationTokenSource();
        _world.Copy = () =>
        {
            cancel.Cancel();
            return exit == 0 ? FakeContainerRuntime.Ok() : FakeContainerRuntime.Fail(exit, "cp: No space left on device");
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => _world.SnapshotAsync(cancellationToken: cancel.Token));

        Assert.Contains("The snapshot was cancelled", error.Message, StringComparison.Ordinal);
        Assert.Contains("Writes to branch dev1 go on.", error.Message, StringComparison.Ordinal);
        Assert.True(_world.IndexOf("release: sqlbranch:pause") < _world.Timeline.IndexOf("stop"));
        Assert.True(_world.Ran($"rm -rf '{BuildFolder}'"));
        Assert.False(Sent($"CREATE DATABASE [{Temporary}]"));
    }

    [Fact]
    public async Task A_cancel_while_the_pause_connection_opens_is_worded_as_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        var builder = _world.Builder((step, _) =>
        {
            if (step == "build-folder")
            {
                cancel.Cancel();
            }

            return Task.CompletedTask;
        });

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => _world.SnapshotAsync(builder, cancellationToken: cancel.Token));

        Assert.StartsWith("The snapshot was cancelled.", error.Message, StringComparison.Ordinal);
        Assert.Contains("were not paused", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancel_with_a_failed_cleanup_names_what_is_left()
    {
        using var cancel = new CancellationTokenSource();
        _world.Copy = () =>
        {
            cancel.Cancel();
            return FakeContainerRuntime.Ok();
        };
        _world.World.FailScript = script => script == $"rm -rf '{BuildFolder}'";

        var error = await Assert.ThrowsAsync<BuildCancelledException>(() => _world.SnapshotAsync(cancellationToken: cancel.Token));

        Assert.StartsWith("The snapshot was cancelled", error.Message, StringComparison.Ordinal);
        Assert.Contains(BuildFolder, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_main_session_that_did_not_answer_is_not_used_again()
    {
        var clock = new AdvancingClock();
        var statements = 0;
        _world.OnPause = () =>
        {
            statements = _world.Connector.Statements.Count;
            _world.Connector.Stall = sql => sql == BranchPause.HoldsSql ? new TaskCompletionSource<object?>().Task : null;
            _world.Connector.OnReleaseLock = _ => { };
        };
        _world.Connector.PauseBatch = _ =>
        {
            _world.OnPause();
            return new TaskCompletionSource<string?>().Task;
        };

        await Assert.ThrowsAsync<SqlBranchException>(() => _world.SnapshotAsync(_world.Builder(time: clock)));

        // After the poll that was given up: the KILL on a connection of its own, and nothing else on the main session.
        var after = _world.Connector.Statements.Skip(statements).Where(s => !s.Contains("SUSPEND_FOR_SNAPSHOT_BACKUP", StringComparison.Ordinal)).ToList();
        Assert.All(after, s => Assert.True(s == BranchPause.HoldsSql || s.StartsWith("IF EXISTS", StringComparison.Ordinal), s));
    }
}
