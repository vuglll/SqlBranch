using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Tests.Fakes;
using SqlBranch.Core.Tests.Images;

namespace SqlBranch.Core.Tests.Branches;

public class SnapshotCopyTests
{
    private const long MiB = 1L << 20;

    private static readonly IReadOnlyList<SnapshotFile> Files =
    [
        new(1, "ROWS", "Shop", "/pool/branches/dev1/data/Shop.mdf", 8 * MiB),
        new(2, "LOG", "Shop_log", "/pool/branches/dev1/data/Shop_log.ldf", MiB),
    ];

    private readonly FakeContainerRuntime _runtime = new();

    private readonly List<string> _events = [];

    private ContainerResult _copy = FakeContainerRuntime.Ok();

    private bool _stops = true;

    public SnapshotCopyTests()
    {
        _runtime.Containers["engine"] = new ContainerInfo("engine", "image", true, new Dictionary<string, string> { [ContainerLabels.Managed] = "true" }, []);
        _runtime.ExecHandler = (_, command) =>
        {
            var script = command[2];
            if (script.Contains("SQLBRANCH_FREE=", StringComparison.Ordinal))
            {
                return FakeContainerRuntime.Ok("SQLBRANCH_FREE=" + Free);
            }

            if (script == SnapshotCopy.StopScript)
            {
                _events.Add("stop");
                return FakeContainerRuntime.Ok(_stops ? "SQLBRANCH_COPY=gone" : "SQLBRANCH_COPY=running");
            }

            _events.Add("copy");
            return _copy;
        };
    }

    private long Free { get; set; }

    private SnapshotCopy Copy(CloneMode mode = CloneMode.Copy, long total = 10L << 30, int limit = 60) =>
        new(_runtime, "engine", "/pool/build/7f3a", "dev1", mode, total, TimeSpan.FromSeconds(limit), _ => Task.FromResult(Files));

    [Theory]
    [InlineData(CloneMode.Thin, 128 * MiB)]
    [InlineData(CloneMode.Copy, 128 * MiB + 10 * 1024 * MiB)]
    public async Task The_space_check_needs_the_base_and_for_a_copy_the_files(CloneMode mode, long needed)
    {
        Free = needed;
        await SnapshotCopy.RequireSpaceAsync(_runtime, "engine", mode, 10L << 30, "dev1", CancellationToken.None);

        Free = needed - 1;
        var error = await Assert.ThrowsAsync<SqlBranchException>(
            () => SnapshotCopy.RequireSpaceAsync(_runtime, "engine", mode, 10L << 30, "dev1", CancellationToken.None));

        Assert.Equal(ErrorCodes.PoolFull, error.Code);
        Assert.Contains("a snapshot of branch 'dev1'", error.Message, StringComparison.Ordinal);
        Assert.Contains(mode == CloneMode.Copy ? "10.12 GiB is available" : "128 MiB is available", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CloneMode.Thin, new[] { "--reflink=always", "--" })]
    [InlineData(CloneMode.Copy, new[] { "--" })]
    public async Task The_copy_runs_under_timeout_and_records_its_process_id(CloneMode mode, string[] options)
    {
        IReadOnlyList<string> command = [];
        var handler = _runtime.ExecHandler;
        _runtime.ExecHandler = (container, sent) =>
        {
            command = sent;
            return handler(container, sent);
        };
        var copy = Copy(mode);

        Assert.Equal(0, await copy.RunAsync(CancellationToken.None));

        Assert.Equal(
            ["sh", "-c", "echo $$ > \"$1\" && [ ! -e \"$1.stop\" ] && shift && exec timeout -k 5 \"$@\"", "sh", "/pool/build/7f3a/.copy.pid", "60", "cp", .. options,
                "/pool/branches/dev1/data/Shop.mdf", "/pool/branches/dev1/data/Shop_log.ldf", "/pool/build/7f3a/"],
            command);
        Assert.True(copy.Started);
        Assert.Equal(Files, copy.Copied);
    }

    [UnixFact]
    public async Task A_stop_with_no_process_prevents_a_late_copy_from_starting()
    {
        var root = Directory.CreateTempSubdirectory("sqlbranch-stop-");
        try
        {
            var build = root.CreateSubdirectory("build").FullName;
            var source = Path.Combine(root.FullName, "Shop.mdf");
            await File.WriteAllTextAsync(source, "source");
            var pid = SnapshotCopy.PidFile(build);
            var runner = new SystemProcessRunner();

            var stop = await runner.RunAsync("/bin/sh", ["-c", SnapshotCopy.StopScript, "sh", pid, build], null, CancellationToken.None);

            Assert.Equal(0, stop.ExitCode);
            Assert.Contains("SQLBRANCH_COPY=gone", stop.StdOut, StringComparison.Ordinal);
            Assert.True(File.Exists(pid + ".stop"));
            var command = SnapshotCopy.Command(build, CloneMode.Copy, TimeSpan.FromSeconds(60), [Files[0] with { Path = source }]);
            var copy = await runner.RunAsync("/bin/sh", command[1..], null, CancellationToken.None);

            Assert.Equal(1, copy.ExitCode);
            Assert.Empty(copy.StdErr);
            Assert.True(File.Exists(pid));
            Assert.False(File.Exists(Path.Combine(build, "Shop.mdf")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [UnixFact]
    public async Task A_stop_that_cannot_mark_the_folder_goes_on_and_does_not_confirm_the_end()
    {
        var build = Directory.CreateTempSubdirectory("sqlbranch-stop-");
        try
        {
            var pid = SnapshotCopy.PidFile(build.FullName);
            Directory.CreateDirectory(pid + ".stop");

            var stop = await new SystemProcessRunner().RunAsync("/bin/sh", ["-c", SnapshotCopy.StopScript, "sh", pid, build.FullName], null, CancellationToken.None);

            Assert.Equal(1, stop.ExitCode);
            Assert.Contains("SQLBRANCH_COPY=unmarked", stop.StdOut, StringComparison.Ordinal);
        }
        finally
        {
            build.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(1, "cp: error writing '/pool/build/7f3a/Shop.mdf': No space left on device\nmore", "pool_full", "No space left on device")]
    [InlineData(1, "cp: cannot open: Permission denied", "operation_failed", "Permission denied")]
    [InlineData(124, "", "operation_failed", "copy limit of 60 s")]
    public async Task A_failed_copy_throws_with_the_text_of_its_error(int exit, string error, string code, string message)
    {
        _copy = new ContainerResult(exit, string.Empty, error);

        var failure = await Assert.ThrowsAsync<SqlBranchException>(() => Copy().RunAsync(CancellationToken.None));

        Assert.Equal(code, failure.Code.Code);
        Assert.Contains(message, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_read_of_the_files_starts_no_copy()
    {
        var copy = new SnapshotCopy(_runtime, "engine", "/pool/build/7f3a", "dev1", CloneMode.Thin, 0, TimeSpan.FromSeconds(30),
            _ => throw new SqlBranchException(ErrorCodes.OperationFailed, "Branch dev1 changed."));

        await Assert.ThrowsAsync<SqlBranchException>(() => copy.RunAsync(CancellationToken.None));

        Assert.False(copy.Started);
        Assert.Empty(_events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_end_of_the_copy_is_confirmed_by_the_process_id_file_alone(bool stops)
    {
        _stops = stops;

        // A new object, which has started nothing: stop and check need only the folder.
        Assert.Equal(stops, await Copy().EnsureGoneAsync());
        await Copy().StopAsync();
        Assert.Equal(["stop", "stop"], _events);
    }

    [Fact]
    public async Task A_check_that_cannot_run_does_not_confirm_the_end()
    {
        _runtime.ExecHandler = (_, _) => FakeContainerRuntime.Fail();

        Assert.False(await Copy().EnsureGoneAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_copy_that_ends_after_a_cancel_counts_as_cancelled_and_the_pause_ends_first(int exit)
    {
        using var cancel = new CancellationTokenSource();
        var reply = new TaskCompletionSource<string?>();
        var connector = new FakeEngineConnector { SaPassword = "pw", TrackSessionLocks = true };
        connector.PauseBatch = _ => reply.Task;
        connector.ParameterizedScalarHandler = (_, _) => 1;
        connector.OnReleaseLock = _ =>
        {
            _events.Add("release");
            reply.TrySetResult("sqlbranch pause held");
        };
        var handler = _runtime.ExecHandler;
        _runtime.ExecHandler = (container, command) =>
        {
            var result = handler(container, command);
            if (command[2] != SnapshotCopy.StopScript)
            {
                // Ctrl+C while cp runs, which then ends on its own.
                cancel.Cancel();
                return new ContainerResult(exit, string.Empty, exit == 0 ? string.Empty : "cp: interrupted");
            }

            return result;
        };
        var endpoint = EngineEndpoint.Loopback(14330);
        await using var main = await connector.ConnectAsync(endpoint, "pw", CancellationToken.None);

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => new BranchPause(connector, TimeProvider.System).RunAsync(
            main, endpoint, "pw", new PauseRequest("dev1", "7f3a", 0, CloneMode.Thin), Copy(CloneMode.Thin), _ => Task.FromResult(false), cancel.Token));

        Assert.Contains("cancelled", error.Message, StringComparison.Ordinal);
        Assert.Equal(["copy", "release", "stop"], _events);
    }
}
