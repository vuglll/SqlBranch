using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Tests.Configuration;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

/// <summary>Where <c>image build</c> puts its copy of a local backup, the early size, the lock and the delete (design D1 to D6).</summary>
public sealed partial class ImageBuildTests
{
    private const string Waiting = "Waiting for another build that is copying its backup";

    private const string NotChecked =
        "The backup itself was not checked yet: SqlBranch can only restore a full backup from the same or an older SQL Server version, so make sure of that before you change the pool.";

    private void Sizes(long backup, long restored)
    {
        _world.Files["/work/shop.bak"] = backup;
        _files =
        [
            FileRow("Shop", @"C:\Data\Shop.mdf", "D", "PRIMARY", restored),
            FileRow("Shop_log", @"C:\Data\Shop_log.ldf", "L", string.Empty, 0),
        ];
    }

    private void ManagedPool()
    {
        _world.WithEngine(backend: "loop-xfs", pool: "/var/lib/sqlbranch/pool");
        _sharedDisk = false;
    }

    private bool IsHeadRead => _world.Connector.Parameters.Count > 0 &&
        _world.Connector.Parameters[^1].TryGetValue("bak", out var path) && ((string)path!).Contains("/sqlbranch-head-", StringComparison.Ordinal);

    private (string Container, string HostPath, string ContainerPath, string Owner) Copy() => Assert.Single(_world.Runtime.Copies);

    private bool CopiedToEngineDisk() => Copy().ContainerPath.StartsWith(StagingFolder.Root + "/", StringComparison.Ordinal);

    private bool Deleted(string path) => _timeline.Contains($"sh: {StagingFolder.DeleteScript} {path}");

    private bool BuildFolderRemoved() => RemovedFolders().Any(l => l.Contains("/pool/build/", StringComparison.Ordinal) && !l.Contains("/sqlbranch-head-", StringComparison.Ordinal));

    private bool HeadDeleted() => _timeline.Any(l => l.StartsWith("sh: rm -rf '/tmp/sqlbranch-head-", StringComparison.Ordinal));

    private async Task<FoundPool> PoolAsync() => await new PoolFinder(_world.Runtime, ManagedPaths.Default, _ => true).RequireAsync(
        _world.Services().LoadSettings(null), "/home/u/.sqlbranch/pool", CancellationToken.None);

    private ImageBuilder DirectBuilder(Func<string, CancellationToken, Task>? afterStep = null) =>
        new(_world.Runtime, _world.Connector, _world.Redactor)
        {
            AfterStep = afterStep,
            OpenBackup = _world.Services().OpenRead,
        };

    private async Task<Exception?> BuildDirectAsync(ImageBuilder builder, ImageBuildRequest? request = null, CancellationToken token = default)
    {
        var pool = await PoolAsync();
        return await Record.ExceptionAsync(() => builder.BuildAsync(pool, 14330,
            request ?? new ImageBuildRequest("shop", "/work/shop.bak", _world.Files["/work/shop.bak"]), token));
    }

    // ---- "Build checks space before staging" ----

    [Fact]
    public void A_backup_that_fits_only_without_its_copy_is_staged_on_the_engines_disk()
    {
        ManagedPool();
        Sizes(15 * Gib, 50 * Gib);
        _free = 54 * Gib;
        _engineFree = 100 * Gib;

        var run = Build();

        Assert.Equal(0, run.Exit);
        Assert.True(CopiedToEngineDisk());
        Assert.Matches("^/sqlbranch-staging/[0-9a-f]{12}-[0-9a-f]{32}\\.bak$", Copy().ContainerPath);
        Assert.Equal("0:10001", Copy().Owner);
        // An engine of an older release has no staging folder: every build makes it, as root, before it copies.
        Assert.True(IndexOf(StagingFolder.CreateScript) < IndexOf("cp:"));
    }

    [Fact]
    public void A_host_disk_too_small_for_the_copy_and_the_growing_pool_is_pool_full_before_the_copy()
    {
        ManagedPool();
        Sizes(15 * Gib, 50 * Gib);
        _free = 54 * Gib;
        _engineFree = 62 * Gib;

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("65 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("54 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("mkdir '/pool/build/"));
    }

    [Theory]
    [InlineData("thin")]
    [InlineData("copy")]
    public void A_small_engine_disk_stages_in_the_pool_directly_in_the_build_folder(string mode)
    {
        _world.Host.DirectoryReflink = mode == "thin";
        Sizes(15 * Gib, 50 * Gib);
        _engineFree = 10 * Gib;

        var run = Build();

        Assert.Equal(0, run.Exit);
        Assert.Matches("^/pool/build/(?<id>[0-9a-f]{12})/\\k<id>-[0-9a-f]{32}\\.bak$", Copy().ContainerPath);
        Assert.Equal("0:10001", Copy().Owner);
        Assert.True(Deleted(Copy().ContainerPath));
    }

    [Fact]
    public void Not_enough_space_to_stage_with_an_unknown_size_is_pool_full_naming_the_backup()
    {
        Sizes(20 * Gib, 0);
        _free = 10 * Gib;
        _engineFree = 5 * Gib;
        _inspectFailure = new EngineSqlException("cut off", [3013]);

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("20 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("10 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains(NotChecked, ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("mkdir '/pool/build/"));
    }

    // ---- "Build checks space before restoring" ----

    [Fact]
    public void Not_enough_space_to_restore_fails_before_the_full_copy()
    {
        Sizes(20 * Gib, 50 * Gib);
        _free = 40 * Gib;
        _engineFree = 100 * Gib;

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("50 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("40 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(_world.Runtime.Copies);
        Assert.True(HeadDeleted());
        Assert.EndsWith(" available. " + NotChecked, ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.False(Ran("mkdir '/pool/build/"));
    }

    [Fact]
    public void A_pool_on_the_engines_disk_needs_room_for_both_before_the_copy()
    {
        Sizes(20 * Gib, 50 * Gib);
        _free = 60 * Gib;
        _sharedDisk = true;

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("70 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("60 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(_world.Runtime.Copies);
    }

    [Fact]
    public void A_size_that_cannot_be_read_early_stages_in_a_managed_pool_and_is_checked_after_the_copy()
    {
        ManagedPool();
        Sizes(20 * Gib, 50 * Gib);
        _free = 40 * Gib;
        _engineFree = 100 * Gib;
        _world.Connector.RowsHandler = (sql, parameters) =>
            IsHeadRead ? throw new EngineSqlException("cut off", [3013]) : Rows(sql, parameters);

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("50 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("20 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.DoesNotContain("not checked yet", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.StartsWith("/pool/build/", Copy().ContainerPath, StringComparison.Ordinal);
        Assert.True(Deleted(Copy().ContainerPath));
        Assert.False(Ran("RESTORE DATABASE"));
    }

    // ---- what the head shows about the kind ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_striped_or_log_backup_is_not_refused_early_and_ends_in_its_own_error(bool striped)
    {
        Sizes(Gib, 50 * Gib);
        _free = 40 * Gib;
        _engineFree = 100 * Gib;
        if (striped)
        {
            _familyCount = 2;
        }
        else
        {
            _headers = [Header(1, 2, "Transaction Log")];
            _files = [FileRow("Shop", @"C:\Data\Shop.mdf", "D", "PRIMARY", 50 * Gib, backedUp: 0), FileRow("Shop_log", @"C:\Data\Shop_log.ldf", "L", string.Empty, 0, backedUp: 0)];
        }

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("unsupported_backup_type", ErrorCode(run.Json));
        Assert.Single(_world.Runtime.Copies);
    }

    [Theory]
    [InlineData("thin")]
    [InlineData("copy")]
    public void A_completely_full_pool_is_pool_full_before_the_build_folder_is_made(string mode)
    {
        _world.Host.DirectoryReflink = mode == "thin";
        _free = 0;
        _engineFree = 100 * Gib;
        _failScript = script => script.Contains("mkdir '/pool/build/", StringComparison.Ordinal);

        foreach (var sizeKnown in new[] { true, false })
        {
            _familyCount = sizeKnown ? 1 : 2;
            var run = Build();

            Assert.Equal("pool_full", ErrorCode(run.Json));
        }

        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("mkdir '/pool/build/"));
    }

    // ---- 1.2: the early read ----

    public enum HeadFault
    {
        EngineError,
        LostConnection,
        ExecFails,
    }

    private void Break(HeadFault fault)
    {
        var connections = 0;
        switch (fault)
        {
            case HeadFault.EngineError:
                _world.Connector.RowsHandler = (sql, parameters) =>
                    IsHeadRead ? throw new EngineSqlException("head failed", [3013]) : Rows(sql, parameters);
                break;
            case HeadFault.LostConnection:
                _world.Connector.OnConnect = () =>
                {
                    if (++connections == 2)
                    {
                        throw new InvalidOperationException("The connection was lost.");
                    }
                };
                break;
            default:
                _world.Runtime.StreamHandler = (_, _, _, _) => new FakeStreamingProcess(new MemoryStream(), exitCode: 1, stdErr: "No space left on device");
                break;
        }
    }

    [Theory]
    [InlineData(HeadFault.EngineError)]
    [InlineData(HeadFault.LostConnection)]
    [InlineData(HeadFault.ExecFails)]
    public void A_failed_early_read_lets_the_build_go_on(HeadFault fault)
    {
        Break(fault);

        var run = Build();

        Assert.Equal(0, run.Exit);
        Assert.True(HeadDeleted());
    }

    [Theory]
    [InlineData(HeadFault.EngineError)]
    [InlineData(HeadFault.LostConnection)]
    [InlineData(HeadFault.ExecFails)]
    public void A_failed_early_read_ends_with_the_same_error_as_without_it(HeadFault fault)
    {
        _headers = [Header(1, 5, "Database Differential")];
        var without = Build("--backup-set", "1");
        _timeline.Clear();
        Break(fault);

        var with = Build();

        Assert.Equal("unsupported_backup_type", ErrorCode(with.Json));
        Assert.Equal(ErrorMessage(without.Json), ErrorMessage(with.Json));
        Assert.Single(_world.Runtime.Copies.Skip(1));
    }

    [Fact]
    public async Task A_cancel_during_the_early_read_stops_the_build()
    {
        using var cancel = new CancellationTokenSource();
        _world.Connector.RowsHandler = (sql, parameters) =>
        {
            if (IsHeadRead)
            {
                cancel.Cancel();
                throw new InvalidOperationException("Operation cancelled by user.");
            }

            return Rows(sql, parameters);
        };

        var failure = await BuildDirectAsync(DirectBuilder(), token: cancel.Token);

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Empty(_world.Runtime.Copies);
        Assert.True(HeadDeleted());
        Assert.False(Ran("mkdir '/pool/build/"));
    }

    [Fact]
    public void A_later_backup_set_skips_the_early_read()
    {
        _headers = [Header(1, 5, "Database Differential"), Header(2, 1, "Database")];

        var run = Build("--backup-set", "2");

        Assert.Equal(0, run.Exit);
        Assert.Empty(_world.Runtime.StreamExecs);
        Assert.False(Ran("/sqlbranch-head-"));
    }

    [Theory]
    [InlineData(3 * 1024 * 1024, 1024 * 1024)]
    [InlineData(1000, 1000)]
    public async Task The_early_read_sends_at_most_the_first_mebibyte_outside_the_pool_and_deletes_it(int size, int sent)
    {
        var sink = new CountingSink();
        _world.Runtime.StreamHandler = (_, _, _, _) => new FakeStreamingProcess(sink);
        var builder = new ImageBuilder(_world.Runtime, _world.Connector, _world.Redactor)
        {
            OpenBackup = _ => new SyntheticStream(size),
        };

        Assert.Null(await BuildDirectAsync(builder));

        Assert.Equal(sent, sink.Count);
        var write = Assert.Single(_world.Runtime.StreamExecs);
        Assert.Matches("^/tmp/sqlbranch-head-[0-9a-f]{12}-[0-9a-f]{32}\\.bak$", write.Command[^1]);
        Assert.Contains($"sh: rm -rf '{write.Command[^1]}'", _timeline);
        Assert.True(IndexOf("/sqlbranch-head-") < IndexOf("cp:"));
    }

    // ---- 1.3: one copy at a time ----

    [Fact]
    public async Task A_second_build_waits_says_so_once_and_then_reads_the_free_space_itself()
    {
        // The first build holds the lock. When it ends, its copy has taken the engine's disk, so this one stages in the pool.
        _world.Connector.HeldLocks.Add(EngineLocks.Staging);
        var waits = 0;
        var lines = new List<string>();
        var builder = new ImageBuilder(_world.Runtime, _world.Connector, _world.Redactor)
        {
            Progress = lines.Add,
            Delay = (_, _) =>
            {
                Assert.False(Ran("SQLBRANCH_DF="), "Free space must not be read while another build copies.");
                if (++waits == 2)
                {
                    _world.Connector.HeldLocks.Remove(EngineLocks.Staging);
                    _engineFree = 0;
                }

                return Task.CompletedTask;
            },
        };
        _world.Files["/work/shop.bak"] = Gib;

        Assert.Null(await BuildDirectAsync(builder));

        Assert.Equal(2, waits);
        Assert.Equal(Waiting, Assert.Single(lines, l => l.StartsWith("Waiting", StringComparison.Ordinal)));
        Assert.StartsWith("/pool/build/", Copy().ContainerPath, StringComparison.Ordinal);
        Assert.Contains(EngineLocks.Staging, _world.Connector.ReleasedLocks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_lock_covers_the_free_space_and_the_copy_only(bool copyFails)
    {
        if (copyFails)
        {
            _world.Runtime.CopyFailure = new InvalidOperationException("docker cp failed");
        }

        _world.Connector.OnTakeLock = resource => _timeline.Add("lock: " + resource);
        _world.Connector.OnReleaseLock = resource => _timeline.Add("release: " + resource);

        var run = Build();

        Assert.Equal(copyFails ? 1 : 0, run.Exit);
        var take = _timeline.IndexOf("lock: " + EngineLocks.Staging);
        var release = _timeline.IndexOf("release: " + EngineLocks.Staging);
        Assert.True(take >= 0 && release > take);
        var held = _timeline.Skip(take + 1).Take(release - take - 1).ToList();
        // Free space, the staging folder, the build folder, then the copy.
        Assert.Equal(copyFails ? 3 : 4, held.Count);
        Assert.Contains("SQLBRANCH_DF=", held[0], StringComparison.Ordinal);
        Assert.Equal("sh: " + StagingFolder.CreateScript, held[1]);
        Assert.Contains("mkdir '/pool/build/", held[2], StringComparison.Ordinal);
        Assert.Equal(!copyFails, held.Count == 4 && held[3].StartsWith("cp:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_engine_error_or_a_cancel_while_waiting_ends_the_build_and_leaves_nothing(bool cancelled)
    {
        using var cancel = new CancellationTokenSource();
        var fail = false;
        _world.Connector.HeldLocks.Add(EngineLocks.Staging);
        _world.Connector.LockFailure = resource =>
            fail && resource == EngineLocks.Staging ? new EngineSqlException("The engine stopped.", [233]) : null;
        var builder = new ImageBuilder(_world.Runtime, _world.Connector, _world.Redactor)
        {
            Delay = async (_, token) =>
            {
                if (cancelled)
                {
                    await cancel.CancelAsync();
                    token.ThrowIfCancellationRequested();
                }

                fail = true;
            },
        };

        var failure = await BuildDirectAsync(builder, token: cancel.Token);

        Assert.NotNull(failure);
        Assert.Equal(cancelled, failure is OperationCanceledException);
        Assert.Empty(_world.Runtime.Copies);
        Assert.False(Ran("SQLBRANCH_DF="));
        Assert.False(Ran("mkdir '/pool/build/"));
        Assert.DoesNotContain(EngineLocks.Staging, _world.Connector.ReleasedLocks);
    }

    [Fact]
    public async Task Builds_that_copy_nothing_do_not_take_the_lock()
    {
        using var tree = new TempTree();
        tree.File("db/01.sql", "SELECT 1;");
        _world.Run("image", "build", "fromsql", "--from-scripts", Path.Combine(tree.Root, "db"), "--format", "json");
        Assert.Contains(EngineLocks.Image("fromsql"), _world.Connector.TakenLocks);
        await BuildDirectAsync(DirectBuilder(), new ImageBuildRequest("imported", "/work/shop.bak", 1_000_000, EngineBackupPath: "/pool/import/shop.bak"));

        Assert.DoesNotContain(EngineLocks.Staging, _world.Connector.TakenLocks);
        Assert.Contains(EngineLocks.Image("imported"), _world.Connector.TakenLocks);
        Assert.Empty(_world.Runtime.Copies);
        Assert.Empty(_world.Runtime.StreamExecs);
    }

    // ---- 1.4: the delete ----

    [Fact]
    public void The_copy_goes_right_after_the_restore_before_anything_is_read_from_the_database()
    {
        using var tree = new TempTree();
        var post = tree.File("mask.sql", "SELECT 42;");
        List<string>? atDelete = null;
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            if (command.Count > 2 && command[2] == StagingFolder.DeleteScript)
            {
                atDelete ??= [.. _world.Connector.Statements];
            }

            return inner(container, command);
        };

        Build("--post-script", post);

        Assert.NotNull(atDelete);
        Assert.Contains(atDelete, s => s.StartsWith("RESTORE DATABASE", StringComparison.Ordinal));
        Assert.DoesNotContain(atDelete, s => s.Contains("sys.triggers", StringComparison.Ordinal) || s.Contains("SELECT 42", StringComparison.Ordinal));
        Assert.Contains(_world.Connector.Statements, s => s.Contains("sys.triggers", StringComparison.Ordinal));
        Assert.Single(_timeline, l => l.StartsWith("sh: " + StagingFolder.DeleteScript, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("check-name")]
    [InlineData("check-backup-space")]
    [InlineData("copy")]
    [InlineData("stage")]
    [InlineData("inspect")]
    [InlineData("check-restore-space")]
    [InlineData("restore-statement")]
    [InlineData("restore")]
    public async Task A_failure_or_a_cancel_at_each_step_up_to_the_restore_leaves_no_copy(string step)
    {
        foreach (var cancelled in new[] { false, true })
        {
            _timeline.Clear();
            _world.Runtime.Copies.Clear();
            _world.Runtime.CopyFailure = null;
            _world.Connector.ReleasedLocks.Clear();
            _world.Connector.TakenLocks.Clear();
            _staged = 0;
            using var cancel = new CancellationTokenSource();
            Exception Fail()
            {
                if (!cancelled)
                {
                    return new InvalidOperationException("injected");
                }

                cancel.Cancel();
                return new OperationCanceledException();
            }

            string? partial = null;
            _world.Runtime.OnCopy = (host, container) =>
            {
                _timeline.Add($"cp: {host} -> {container}");
                if (step == "copy")
                {
                    partial = container;
                    throw Fail();
                }
            };
            _world.Connector.ParameterizedExecuteHandler = (sql, _) =>
            {
                if (step == "restore-statement" && sql.StartsWith("RESTORE DATABASE", StringComparison.Ordinal))
                {
                    throw Fail();
                }
            };
            var builder = DirectBuilder((done, _) => done == step ? throw Fail() : Task.CompletedTask);

            var failure = await BuildDirectAsync(builder, token: cancel.Token);

            Assert.NotNull(failure);
            foreach (var copy in _world.Runtime.Copies)
            {
                Assert.True(Deleted(copy.ContainerPath), $"{step}: the copy was left.");
            }

            Assert.Equal(step is "check-name" or "check-backup-space" ? 0 : 1, _world.Runtime.Copies.Count);
            Assert.Equal(step is not ("check-name" or "check-backup-space"), BuildFolderRemoved());
            Assert.Equal(_world.Connector.TakenLocks.Contains(EngineLocks.Staging), _world.Connector.ReleasedLocks.Contains(EngineLocks.Staging));
        }
    }

    [Fact]
    public void A_copy_that_cannot_be_deleted_after_the_restore_fails_the_build_and_is_reported()
    {
        _failScript = script => script == StagingFolder.DeleteScript;

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Contains("could not remove", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.False(Ran("base64 -d"));
    }

    // ---- the staging folder, a late shortage, FILESTREAM and a late cancel ----

    [Theory]
    [InlineData(0L)]
    [InlineData(2000L)]
    public void A_staging_folder_that_cannot_be_made_does_not_fail_a_build_that_stages_in_the_pool(long engineFreeGiB)
    {
        _engineFree = engineFreeGiB * Gib;
        _failScript = script => script == StagingFolder.CreateScript;

        var run = Build();

        Assert.Equal(0, run.Exit);
        Assert.StartsWith("/pool/build/", Copy().ContainerPath, StringComparison.Ordinal);
        Assert.Equal("0:10001", Copy().Owner);
        // With no room on the engine's disk the folder is not even tried.
        Assert.Equal(engineFreeGiB > 0, _timeline.Contains("sh: " + StagingFolder.CreateScript));
    }

    [Fact]
    public void After_a_staging_folder_that_cannot_be_made_the_pool_needs_room_for_both_and_a_warning_says_why()
    {
        Sizes(20 * Gib, 50 * Gib);
        _free = 60 * Gib;
        _engineFree = 100 * Gib;
        _failScript = script => script == StagingFolder.CreateScript;

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("70 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Empty(_world.Runtime.Copies);
        var warning = Assert.Single(run.Err.Split('\n'), line => line.Contains("copied into the pool", StringComparison.Ordinal));
        Assert.Contains("creating the staging folder", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void A_docker_that_is_gone_while_the_staging_folder_is_made_is_not_taken_for_a_full_disk()
    {
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) => command.Count > 2 && command[2] == StagingFolder.CreateScript
            ? throw new SqlBranchException(ErrorCodes.DockerUnavailable, "Docker is not running.")
            : inner(container, command);

        var run = Build();

        Assert.NotEqual(0, run.Exit);
        Assert.Equal("docker_unavailable", ErrorCode(run.Json));
        Assert.Empty(_world.Runtime.Copies);
    }

    [Fact]
    public void A_pool_that_shrinks_during_the_copy_to_the_engines_disk_is_pool_full_after_it()
    {
        Sizes(20 * Gib, 50 * Gib);
        _free = 200 * Gib;
        _engineFree = 100 * Gib;
        _world.Runtime.OnCopy = (host, container) =>
        {
            _timeline.Add($"cp: {host} -> {container}");
            _free = 40 * Gib;
        };

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Contains("40 GiB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.DoesNotContain("not checked yet", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.True(CopiedToEngineDisk());
        Assert.True(Deleted(Copy().ContainerPath));
        Assert.False(Ran("RESTORE DATABASE"));
    }

    [Fact]
    public void A_filestream_backup_with_little_space_is_not_refused_early()
    {
        Sizes(Gib, 50 * Gib);
        _files =
        [
            FileRow("Shop", @"C:\Data\Shop.mdf", "D", "PRIMARY", 50 * Gib),
            FileRow("Blobs", @"C:\Data\Blobs", "S", "BlobGroup", 0),
            FileRow("Shop_log", @"C:\Data\Shop_log.ldf", "L", string.Empty, 0),
        ];
        _free = 40 * Gib;
        _engineFree = 100 * Gib;

        var run = Build();

        Assert.Equal(1, run.Exit);
        Assert.Equal("unsupported_feature", ErrorCode(run.Json));
        Assert.Single(_world.Runtime.Copies);
    }

    [Fact]
    public async Task A_cancel_while_the_build_folder_is_removed_after_the_seal_still_succeeds()
    {
        using var cancel = new CancellationTokenSource();
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            if (command.Count > 2 && command[2].StartsWith("rm -rf '/pool/build/", StringComparison.Ordinal))
            {
                cancel.Cancel();
            }

            return inner(container, command);
        };

        var failure = await BuildDirectAsync(DirectBuilder(), token: cancel.Token);

        Assert.True(cancel.IsCancellationRequested);
        Assert.Null(failure);
        Assert.DoesNotContain(RemovedFolders(), l => l.Contains("/pool/images/shop", StringComparison.Ordinal));
    }

    [Fact]
    public void A_copy_that_stays_behind_is_named_by_its_build_and_never_by_its_token()
    {
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
            command.Count > 4 && command[2] == StagingFolder.DeleteScript
                ? FakeContainerRuntime.Fail(1, $"rm: cannot remove '{command[4]}': Read-only file system")
                : inner(container, command);

        var run = Build();

        Assert.Equal(1, run.Exit);
        var name = Path.GetFileNameWithoutExtension(Copy().ContainerPath).Split('-');
        Assert.Contains($"the staged backup of build {name[0]}", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.DoesNotContain(name[1], run.Json.GetRawText() + run.Err, StringComparison.Ordinal);
    }

    // ---- "Pool full names a pool size that fits" ----

    private const long HalfGib = 1L << 29;

    private const string Hint =
        "A pool with poolSize 100GB would fit them. The size is fixed when the pool is created: set poolSize, then run 'sqlbranch teardown --force' and 'sqlbranch init'. " +
        "This removes every image and branch. The container host needs 100GB of free space for the new pool, so check that first.";

    /// <summary>A pool with 1.5 GiB used and 54 GiB free, and restored files of 80 GiB.</summary>
    private void TooSmallPool(long backup = Gib)
    {
        Sizes(backup, 80 * Gib);
        _free = 54 * Gib;
        _poolTotal = _free + (3 * HalfGib);
        _engineFree = 1000 * Gib;
    }

    [Fact]
    public void A_refusal_before_the_copy_names_a_pool_size_after_saying_the_backup_was_not_checked()
    {
        ManagedPool();
        TooSmallPool();

        var run = Build();

        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.Equal($"The pool is too full for the restored database files: it needs 80 GiB and 54 GiB is available. {NotChecked} {Hint}", ErrorMessage(run.Json));
        Assert.Empty(_world.Runtime.Copies);
    }

    [Fact]
    public void A_shortage_found_after_the_inspection_names_the_same_pool_size()
    {
        ManagedPool();
        TooSmallPool();
        // The size is not known early, so the check comes after the copy, which is then part of what the pool holds.
        _world.Connector.RowsHandler = (sql, parameters) =>
            IsHeadRead ? throw new EngineSqlException("cut off", [3013]) : Rows(sql, parameters);

        var run = Build();

        Assert.Equal($"The pool is too full for the restored database files: it needs 80 GiB and 53 GiB is available. {Hint}", ErrorMessage(run.Json));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_copy_in_the_pool_counts_the_backup_in_the_suggested_size(bool folderFails)
    {
        ManagedPool();
        TooSmallPool(15 * Gib);
        if (folderFails)
        {
            _failScript = script => script == StagingFolder.CreateScript;
        }
        else
        {
            _engineFree = 0;
        }

        var run = Build();

        // (1.5 + 80 + 15) GiB with 10 percent added is 113.98 GB.
        Assert.Contains("it needs 95 GiB and 54 GiB is available", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("poolSize 120GB", ErrorMessage(run.Json), StringComparison.Ordinal);
        Assert.Contains("needs 120GB of free space", ErrorMessage(run.Json), StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_pool_names_no_pool_size()
    {
        TooSmallPool();

        var run = Build();

        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.DoesNotContain("poolSize", ErrorMessage(run.Json), StringComparison.Ordinal);
    }

    [Fact]
    public void A_shortage_with_an_unknown_restored_size_names_no_pool_size()
    {
        ManagedPool();
        Sizes(20 * Gib, 0);
        _free = 10 * Gib;
        _inspectFailure = new EngineSqlException("cut off", [3013]);

        var run = Build();

        Assert.Equal("pool_full", ErrorCode(run.Json));
        Assert.DoesNotContain("poolSize", ErrorMessage(run.Json), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_backup_in_the_import_folder_gets_the_pool_size_too()
    {
        ManagedPool();
        TooSmallPool();

        var failure = await BuildDirectAsync(DirectBuilder(), new ImageBuildRequest("shop", "/work/shop.bak", Gib, EngineBackupPath: "/pool/import/shop.bak"));

        Assert.Equal($"The pool is too full for the restored database files: it needs 80 GiB and 54 GiB is available. {Hint}", failure!.Message);
    }

    // ---- "Leftover staged backups are removed" ----

    private const string Dead = "7f3a00000001";
    private const string Running = "7f3a00000002";
    private const string LeftToken = "00112233445566778899aabbccddeeff";

    private static string CopyOf(string id) => $"{StagingFolder.Root}/{id}-{LeftToken}.bak";

    private static string HeadOf(string id) => $"/tmp/sqlbranch-head-{id}-{LeftToken}.bak";

    /// <summary>The engine lists these names in the staging folder and in <c>/tmp</c>.</summary>
    private void Leftovers(string[] staged, string[] heads)
    {
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
        {
            var result = inner(container, command);
            var names = command.Count > 2 && command[2] == StagingFolder.ListScript ? staged
                : command.Count > 2 && command[2] == StagingFolder.ListHeadsScript ? heads
                : null;
            return names is null ? result : FakeContainerRuntime.Ok(string.Concat(names.Select(n => $"SQLBRANCH_STAGED|{n}|1048576\n")));
        };
    }

    [Fact]
    public void Copies_and_head_files_of_builds_that_do_not_run_are_removed_before_the_space_check()
    {
        _world.Connector.HeldLocks.Add(EngineLocks.Build(Running));
        Leftovers(
            [$"{Dead}-{LeftToken}.bak", $"{Running}-{LeftToken}.bak", "notes.txt"],
            [$"sqlbranch-head-{Dead}-{LeftToken}.bak", $"sqlbranch-head-{Running}-{LeftToken}.bak", "sqlbranch-head-x.bak"]);

        var run = Build();

        Assert.Equal(0, run.Exit);
        Assert.True(Deleted(CopyOf(Dead)));
        Assert.True(Deleted(HeadOf(Dead)));
        Assert.False(Deleted(CopyOf(Running)));
        Assert.False(Deleted(HeadOf(Running)));
        Assert.False(Ran("notes.txt"));
        Assert.False(Ran("sqlbranch-head-x"));
        Assert.True(IndexOf(CopyOf(Dead)) < IndexOf("SQLBRANCH_DF="));
        Assert.Contains(EngineLocks.Build(Dead), _world.Connector.ReleasedLocks);
        Assert.DoesNotContain(LeftToken, run.Json.ToString() + run.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_build_does_not_remove_a_file_with_its_own_id()
    {
        const string own = "7f3a00000009";
        Leftovers([$"{own}-{LeftToken}.bak"], []);
        var builder = new ImageBuilder(_world.Runtime, _world.Connector, _world.Redactor, time: null, newId: () => own)
        {
            OpenBackup = _world.Services().OpenRead,
        };

        Assert.Null(await BuildDirectAsync(builder));

        Assert.False(Deleted(CopyOf(own)));
    }

    [Fact]
    public void A_leftover_that_cannot_be_removed_is_a_warning_that_names_its_build()
    {
        Leftovers([$"{Dead}-{LeftToken}.bak"], []);
        var inner = _world.Runtime.ExecHandler;
        _world.Runtime.ExecHandler = (container, command) =>
            command.Count > 4 && command[2] == StagingFolder.DeleteScript && command[4] == CopyOf(Dead)
                ? FakeContainerRuntime.Fail(1, $"rm: cannot remove '{CopyOf(Dead)}'")
                : inner(container, command);

        var run = Build();

        Assert.Equal(0, run.Exit);
        Assert.Contains($"build {Dead}", run.Err, StringComparison.Ordinal);
        Assert.DoesNotContain(LeftToken, run.Json.ToString() + run.Err, StringComparison.Ordinal);
    }

    // ---- "A cancelled build says what it left" ----

    private async Task<Exception?> CancelledAsync(Action<CancellationTokenSource> arrange)
    {
        using var cancel = new CancellationTokenSource();
        arrange(cancel);
        return await BuildDirectAsync(DirectBuilder(), token: cancel.Token);
    }

    [Fact]
    public async Task A_statement_that_fails_because_of_the_cancel_is_reported_as_a_cancel()
    {
        var failure = await CancelledAsync(cancel =>
        {
            var inner = _world.Connector.ParameterizedExecuteHandler!;
            _world.Connector.ParameterizedExecuteHandler = (sql, parameters) =>
            {
                if (sql.Contains("RESTORE DATABASE", StringComparison.Ordinal))
                {
                    cancel.Cancel();
                    throw new EngineSqlException("A severe error occurred on the current command.", [0]);
                }

                inner(sql, parameters);
            };
        });

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.IsNotType<BuildCancelledException>(failure);
    }

    [Fact]
    public async Task A_copy_that_fails_because_of_the_cancel_is_reported_as_a_cancel()
    {
        var failure = await CancelledAsync(cancel => _world.Runtime.OnCopy = (_, _) =>
        {
            cancel.Cancel();
            throw new SqlBranchException("docker cp failed");
        });

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.IsNotType<BuildCancelledException>(failure);
    }

    [Fact]
    public async Task A_cancel_during_the_cleanup_does_not_hide_why_the_build_failed()
    {
        var cancelledInCleanup = false;
        var failure = await CancelledAsync(cancel =>
        {
            var inner = _world.Connector.ParameterizedExecuteHandler!;
            _world.Connector.ParameterizedExecuteHandler = (sql, parameters) =>
            {
                if (sql.Contains("RESTORE DATABASE", StringComparison.Ordinal))
                {
                    throw new EngineSqlException("The backup set is damaged.", [3013]);
                }

                inner(sql, parameters);
            };
            _failScript = script =>
            {
                if (script == StagingFolder.DeleteScript)
                {
                    cancelledInCleanup = true;
                    cancel.Cancel();
                }

                return false;
            };
        });

        Assert.True(cancelledInCleanup);
        var known = Assert.IsType<SqlBranchException>(failure);
        Assert.Contains("The backup set is damaged.", known.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_that_leaves_a_file_says_so_and_not_that_everything_was_removed(bool head)
    {
        _failScript = script => head
            ? script == StagingFolder.DeleteScript || script.StartsWith("rm -rf '/tmp/sqlbranch-head-", StringComparison.Ordinal)
            : script == StagingFolder.DeleteScript;

        var failure = await CancelledAsync(cancel => _world.Runtime.OnCopy = (_, _) => cancel.Cancel());

        var cancelled = Assert.IsType<BuildCancelledException>(failure);
        Assert.StartsWith("The build was cancelled, but its cleanup could not remove ", cancelled.Message, StringComparison.Ordinal);
        Assert.Contains("the staged backup of build ", cancelled.Message, StringComparison.Ordinal);
        Assert.Equal(head, cancelled.Message.Contains("the backup head file of build ", StringComparison.Ordinal));
        Assert.Contains("'sqlbranch status' lists what is left.", cancelled.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was removed", cancelled.Message, StringComparison.Ordinal);
    }
}

