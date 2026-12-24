using System.Diagnostics;

namespace SqlBranch.Core.Tests.GitHubAction;

/// <summary>A test of action/run.sh. The action runs only on Linux, and these tests need a POSIX shell.</summary>
public sealed class ScriptFactAttribute : FactAttribute
{
    public ScriptFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "action/run.sh needs a POSIX shell.";
        }
    }
}

public sealed class ScriptTheoryAttribute : TheoryAttribute
{
    public ScriptTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "action/run.sh needs a POSIX shell.";
        }
    }
}

/// <summary>
/// Fake <c>dotnet</c>, <c>docker</c> and <c>sqlbranch</c> programs, written once. The script gets
/// only these folders as PATH, so it can never reach a real program on the machine.
/// </summary>
public sealed class FakePrograms : IDisposable
{
    // Every fake appends one line: its name and arguments, separated by the unit separator.
    private const string Record = """
        #!/bin/sh
        { printf '%s' "${0##*/}"; for a in "$@"; do printf '\037%s' "$a"; done; echo; } >>"$FAKE_LOG"

        """;

    private const string Dotnet = """
        printf '%s\t%s\n' "$1" "$PWD" >>"$FAKE_FOLDERS"
        case $1 in
          --version)
            [ -n "${FAKE_SDK-10.0.405}" ] || { echo "No .NET SDKs were found." >&2; exit 145; }
            echo "${FAKE_SDK-10.0.405}" ;;
          --list-runtimes)
            printf '%s\n' "${FAKE_RUNTIMES-Microsoft.NETCore.App 10.0.1 [/usr/share/dotnet/shared/Microsoft.NETCore.App]}" ;;
        esac
        """;

    // Like the real one, context inspect prints DOCKER_HOST when it is set.
    private const string Docker = """
        case $1 in
          context)
            [ -z "$FAKE_CONTEXT_FAILS" ] || exit 1
            echo "${DOCKER_HOST:-${FAKE_ENDPOINT:-unix:///var/run/docker.sock}}" ;;
          version)
            [ -z "$FAKE_DAEMON_DOWN" ] || exit 1
            echo 29.4.2 ;;
        esac
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("sqlbranch-fakes-").FullName;

    public FakePrograms()
    {
        All = Folder("all", ("dotnet", Dotnet), ("docker", Docker), ("sqlbranch", ""));
        WithoutDotnet = Folder("no-dotnet", ("docker", Docker), ("sqlbranch", ""));
        WithoutDocker = Folder("no-docker", ("dotnet", Dotnet), ("sqlbranch", ""));
    }

    public string All { get; }

    public string WithoutDotnet { get; }

    public string WithoutDocker { get; }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name, params (string Name, string Body)[] programs)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        if (OperatingSystem.IsWindows())
        {
            return folder;
        }

        // action.yml's run line starts "bash", which is found through PATH.
        File.CreateSymbolicLink(Path.Combine(folder, "bash"), "/bin/bash");
        foreach (var program in programs)
        {
            var path = Path.Combine(folder, program.Name);
            File.WriteAllText(path, (Record + program.Body + "\n").ReplaceLineEndings("\n"));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return folder;
    }
}

public sealed record ScriptResult(int ExitCode, string Output, IReadOnlyList<string[]> Calls, string Outputs);

/// <summary>
/// One run of the script: its own workspace, action folder and runner temp folder, and the
/// environment of a pull request on a hosted x64 Linux runner unless a test changes it.
/// </summary>
public sealed class ActionRun : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sqlbranch-action-").FullName;
    private readonly string _log;
    private readonly string _outputs;

    public ActionRun(FakePrograms fakes)
    {
        Workspace = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
        ActionFolder = Path.Combine(_root, "action-repo");
        Directory.CreateDirectory(Path.Combine(ActionFolder, "action"));
        File.Copy(Path.Combine(RepositoryRoot, "action", "run.sh"), Path.Combine(ActionFolder, "action", "run.sh"));
        var runnerTemp = Directory.CreateDirectory(Path.Combine(_root, "temp")).FullName;
        _log = Path.Combine(_root, "calls.log");
        _outputs = Path.Combine(_root, "outputs");
        ContainerMarker = Path.Combine(_root, "dockerenv");
        Directory.CreateDirectory(Path.Combine(Workspace, "db"));

        Environment = new(StringComparer.Ordinal)
        {
            ["PATH"] = fakes.All,
            ["FAKE_LOG"] = _log,
            ["FAKE_FOLDERS"] = Path.Combine(_root, "folders.log"),
            ["GITHUB_ACTION_PATH"] = ActionFolder,
            ["GITHUB_WORKSPACE"] = Workspace,
            ["GITHUB_OUTPUT"] = _outputs,
            ["GITHUB_EVENT_NAME"] = "pull_request",
            ["GITHUB_RUN_ID"] = "44961724822",
            ["EVENT_PR_NUMBER"] = "142",
            ["RUNNER_ENVIRONMENT"] = "github-hosted",
            ["RUNNER_OS"] = "Linux",
            ["RUNNER_ARCH"] = "X64",
            ["RUNNER_TEMP"] = runnerTemp,
            ["ACTION_CONTAINER_MARKER"] = ContainerMarker,
            ["INPUT_FROM_SCRIPTS"] = "db",
            ["INPUT_IMAGE_NAME"] = "ci",
            ["INPUT_REQUIRE_THIN"] = "false",
            ["INPUT_VERSION"] = "0.2.2",
        };
    }

    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public string Workspace { get; }

    public string ActionFolder { get; }

    public string ContainerMarker { get; }

    public Dictionary<string, string> Environment { get; }

    /// <summary>A path outside the workspace for a command that must never run.</summary>
    public string Canary => Path.Combine(_root, "pwned");

    /// <summary>The first argument and the working folder of each <c>dotnet</c> call.</summary>
    public IReadOnlyList<(string Command, string Folder)> DotnetFolders() =>
        [.. File.ReadAllLines(Environment["FAKE_FOLDERS"]).Select(line => line.Split('\t')).Select(parts => (parts[0], parts[1]))];

    public bool Exists(string name) => File.Exists(Path.Combine(Workspace, name));

    public void Write(string name, string text = "") => File.WriteAllText(Path.Combine(Workspace, name), text);

    /// <summary>Runs the script, or <paramref name="command"/> in its place, from the workspace.</summary>
    public async Task<ScriptResult> RunAsync(string? command = null)
    {
        var start = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = Workspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (command is null)
        {
            start.ArgumentList.Add(Path.Combine(ActionFolder, "action", "run.sh"));
        }
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
        }

        start.Environment.Clear();
        foreach (var (name, value) in Environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);

        var calls = File.Exists(_log)
            ? File.ReadAllLines(_log).Select(line => line.Split('\u001f')).ToArray()
            : [];
        var outputs = File.Exists(_outputs) ? File.ReadAllText(_outputs) : "";
        return new ScriptResult(process.ExitCode, await output + await error, calls, outputs);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string FindRepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "SqlBranch.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
