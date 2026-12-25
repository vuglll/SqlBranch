using System.Diagnostics;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Tests.Fakes;
using SqlBranch.Core.Tests.Images;

namespace SqlBranch.Core.Tests.Engine;

/// <summary>
/// The repair and check scripts, run by a real shell in a temporary folder. Changing owners needs root, so
/// <c>chown</c> only records its arguments, and <c>stat</c> answers what a test says.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class CredentialsProtectionTests : IDisposable
{
    private const string Content = "{\"user\":\"sa\",\"password\":\"Old#Secret1\"}";
    private const UnixFileMode Loose = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly PoolLocation Pool = new(PoolKind.Directory, "/data/sb");

    private readonly string _temp = Directory.CreateTempSubdirectory("sqlbranch-harden-").FullName;
    private readonly string _root;
    private readonly string _engine;
    private readonly string _file;
    private readonly string _shims;
    private readonly string _log;

    public CredentialsProtectionTests()
    {
        _root = Path.Combine(_temp, "pool");
        _engine = Path.Combine(_root, "engine");
        _file = Path.Combine(_engine, "credentials.json");
        _shims = Path.Combine(_temp, "shims");
        _log = Path.Combine(_temp, "calls");
        Directory.CreateDirectory(_engine);
        Directory.CreateDirectory(_shims);
        Shim("id", "echo 4242");

        // Each records its call, and fails when the call is the one a test names.
        Shim("chown", $"echo \"chown $*\" >> '{_log}'; [ \"chown $*\" != \"$FAIL\" ]");
        Shim("chmod", $"echo \"chmod $*\" >> '{_log}'; [ \"chmod $*\" != \"$FAIL\" ] || exit 1; exec /bin/chmod \"$@\"");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root) && !new FileInfo(_engine).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            File.SetUnixFileMode(_engine, OwnerOnly | UnixFileMode.UserExecute);
        }

        Directory.Delete(_temp, recursive: true);
    }

    private void Shim(string name, string body)
    {
        var path = Path.Combine(_shims, name);
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
        File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.UserExecute);
    }

    private (int Exit, string Out) Shell(string script, string fail = "")
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        start.Environment["PATH"] = _shims + ":/bin:/usr/bin";
        start.Environment["FAIL"] = fail;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private string[] Calls() => File.Exists(_log) ? File.ReadAllLines(_log) : [];

    private string[] Steps() =>
    [
        $"chmod 1775 {_root}", $"chown 0:4242 {_root}", $"chmod 1775 {_engine}", $"chown 0:4242 {_engine}",
        $"chown -h 0:0 {_file}", $"chmod 600 {_file}",
    ];

    private void WriteFile()
    {
        File.WriteAllText(_file, Content);
        File.SetUnixFileMode(_file, Loose);
    }

    [UnixFact]
    public void The_repair_sets_mode_before_owner_on_the_pool_then_the_engine_folder_then_the_file_and_can_run_twice()
    {
        WriteFile();

        var first = Shell(CredentialsProtection.HardenScript(_root));
        var second = Shell(CredentialsProtection.HardenScript(_root));

        Assert.Equal((0, string.Empty), first);
        Assert.Equal((0, string.Empty), second);
        Assert.Equal([.. Steps(), .. Steps()], Calls());
        Assert.Equal(Content, File.ReadAllText(_file));
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(_file));
        Assert.True(File.GetUnixFileMode(_root).HasFlag(UnixFileMode.StickyBit | UnixFileMode.GroupWrite));
        Assert.True(File.GetUnixFileMode(_engine).HasFlag(UnixFileMode.StickyBit | UnixFileMode.GroupWrite));
    }

    [UnixFact]
    public void A_stop_at_each_step_keeps_the_content_says_refused_without_an_error_and_the_next_run_completes()
    {
        WriteFile();
        for (var step = 0; step < Steps().Length; step++)
        {
            File.Delete(_log);

            var stopped = Shell(CredentialsProtection.HardenScript(_root), fail: Steps()[step]);

            Assert.Equal((0, "SQLBRANCH_HARDEN=refused\n"), stopped);
            Assert.Equal(Steps()[..(step + 1)], Calls());
            Assert.Equal(Content, File.ReadAllText(_file));

            File.Delete(_log);
            Assert.Equal((0, string.Empty), Shell(CredentialsProtection.HardenScript(_root)));
            Assert.Equal(Steps(), Calls());
        }
    }

    [UnixFact]
    public void A_pool_without_a_file_gets_the_folders_only_and_the_group_falls_back_to_10001()
    {
        Shim("id", "echo 'id: no such user' >&2; exit 1");

        Assert.Equal(0, Shell(CredentialsProtection.HardenScript(_root)).Exit);

        Assert.Equal([$"chmod 1775 {_root}", $"chown 0:10001 {_root}", $"chmod 1775 {_engine}", $"chown 0:10001 {_engine}"], Calls());
        Assert.False(File.Exists(_file));
    }

    [UnixTheory]
    [InlineData("file link")]
    [InlineData("folder link")]
    [InlineData("folder in the file's place")]
    public void A_link_or_another_kind_of_entry_is_refused_and_the_target_is_unchanged(string shape)
    {
        var target = Path.Combine(_root, "other.json");
        File.WriteAllText(target, Content);
        File.SetUnixFileMode(target, Loose);
        var named = _file;
        switch (shape)
        {
            case "file link":
                File.CreateSymbolicLink(_file, target);
                break;
            case "folder link":
                Directory.Delete(_engine);
                var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
                Directory.CreateSymbolicLink(_engine, elsewhere);
                named = _engine;
                break;
            default:
                Directory.CreateDirectory(_file);
                break;
        }

        var (exit, output) = Shell(CredentialsProtection.HardenScript(_root));

        Assert.Equal(3, exit);
        Assert.Equal($"SQLBRANCH_HARDEN_LINK={named}\n", output);
        Assert.Empty(Calls());
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.Equal(Loose, File.GetUnixFileMode(target));
        var error = Assert.Throws<SqlBranchException>(() => CredentialsProtection.RequireRepaired(new ContainerResult(exit, output, string.Empty), Pool));
        Assert.Equal(ErrorCodes.OperationFailed, error.Code);
        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    /// <summary>A <c>stat</c> that answers for the protected layout, except for the one path a test changes.</summary>
    private void StatShim(string? changed = null, string answer = "")
    {
        var cases = new[] { (_root, "0:4242 1775"), (_engine, "0:4242 1775"), (_file, "0:0 600") }
            .Select(c => $"'{c.Item1}') echo '{(c.Item1 == changed ? answer : c.Item2)}';;");
        Shim("stat", "for last; do :; done; case \"$last\" in " + string.Join(' ', cases) + " esac");
    }

    [UnixFact]
    public void The_check_says_protected_for_the_layout_and_a_file_that_cannot_be_opened_for_appending()
    {
        StatShim();
        File.WriteAllText(_file, Content);
        File.SetUnixFileMode(_file, UnixFileMode.UserRead);

        Assert.Equal((0, "SQLBRANCH_PROTECTED=yes\n"), Shell(CredentialsProtection.CheckScript(_root)));
        Assert.Equal(Content, File.ReadAllText(_file));
    }

    [UnixFact]
    public void The_check_does_not_say_protected_for_a_writable_or_missing_file_and_creates_nothing()
    {
        StatShim();
        var missing = Shell(CredentialsProtection.CheckScript(_root));
        Assert.NotEqual(0, missing.Exit);
        Assert.Empty(missing.Out);
        Assert.False(File.Exists(_file));

        File.WriteAllText(_file, Content);
        var writable = Shell(CredentialsProtection.CheckScript(_root));
        Assert.NotEqual(0, writable.Exit);
        Assert.Empty(writable.Out);
        Assert.Equal(Content, File.ReadAllText(_file));
    }

    [UnixTheory]
    [InlineData("root", "10001:0 1775")]
    [InlineData("engine", "0:4242 755")]
    [InlineData("file", "10001:0 600")]
    public void The_check_does_not_say_protected_when_an_owner_or_mode_differs(string which, string answer)
    {
        StatShim(which switch { "root" => _root, "engine" => _engine, _ => _file }, answer);
        File.WriteAllText(_file, Content);
        File.SetUnixFileMode(_file, UnixFileMode.UserRead);

        Assert.Empty(Shell(CredentialsProtection.CheckScript(_root)).Out);
    }

    [Theory]
    [InlineData(0, "SQLBRANCH_PROTECTED=yes\n", false)]
    [InlineData(0, "", true)]
    [InlineData(1, "SQLBRANCH_PROTECTED=yes\n", true)]
    public async Task The_check_runs_as_the_engines_user_and_any_other_answer_is_a_warning(int exit, string output, bool warns)
    {
        var runtime = new FakeContainerRuntime();
        runtime.Containers["sqlbranch-engine"] = new ContainerInfo("sqlbranch-engine", "img", true,
            new Dictionary<string, string> { [ContainerLabels.Managed] = "true" }, []);
        runtime.ExecHandler = (_, _) => new ContainerResult(exit, output, string.Empty);

        var warning = await CredentialsProtection.CheckAsync(runtime, "sqlbranch-engine", Pool, CancellationToken.None);

        Assert.Equal(warns ? CredentialsProtection.Warning(Pool) : null, warning);
        Assert.Empty(runtime.RootExecs);
        Assert.Equal(["exec sqlbranch-engine"], runtime.Calls);
    }

    [Fact]
    public async Task A_check_that_cannot_run_is_a_warning_too()
    {
        var warning = await CredentialsProtection.CheckAsync(new FakeContainerRuntime(), "sqlbranch-engine", Pool, CancellationToken.None);

        Assert.NotNull(warning);
        Assert.DoesNotContain("warning:", warning, StringComparison.Ordinal);
    }
}
