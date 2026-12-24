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
        set +eux # an exported SHELLOPTS of a test must not reach the fake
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
          tool)
            [ -z "$FAKE_INSTALL_ERROR" ] || { echo "$FAKE_INSTALL_ERROR" >&2; exit 1; }
            while [ "$1" != --tool-path ]; do shift; done
            mkdir -p "$2" && ln -s "$FAKE_SQLBRANCH" "$2/sqlbranch" ;;
        esac
        """;

    // Answers like the real tool. A test replaces the exit code, standard output or standard
    // error of one command with FAKE_EXIT_<key>, FAKE_OUT_<key> and FAKE_ERR_<key>.
    private const string SqlBranch = """
        if [ "$1" = --version ]; then echo "${FAKE_VERSION-0.2.2}"; exit 0; fi
        printf '%s\t%s\t%s\t%s\n' "$1" "$PWD" "${SQLBRANCH_POOL_SIZE-unset}" "${SQLBRANCH_REQUIRE_THIN-unset}" >>"$FAKE_SETTINGS"
        case "$1 $2" in
          "init "*) key=init
            out='{"ok":true,"engine":{"edition":"Developer Edition (64-bit)"},"pool":{"cloneMode":"'${FAKE_MODE-thin}'"},"notice":"Edition: Developer Edition (64-bit). This engine is for development and test use only. Never use it for production."}' ;;
          "image "*) key=image; out='{"ok":true}' ;;
          "branch create") key=create
            echo "$3" >"$FAKE_BRANCH"
            out='{"ok":true,"branch":{"cloneMode":"'${FAKE_MODE-thin}'"}}' ;;
          "branch list") key=list
            read -r name <"$FAKE_BRANCH"
            out='{"ok":true,"branches":[{"name":"other","state":"offline"},{"name":"'$name'","state":"'${FAKE_STATE-online}'"}]}' ;;
          "branch conn") key=conn
            out='{"ok":true,"connectionString":"Data Source=127.0.0.1,14330;Initial Catalog='$3';User ID=sa;Password='${FAKE_PASSWORD-AbCdEfGhIjKlMnOpQrStUvWxYz012345}';Encrypt=True"}' ;;
        esac
        eval "code=\${FAKE_EXIT_$key-0}"
        eval "out=\${FAKE_OUT_$key-\$out}"
        eval "err=\${FAKE_ERR_$key-}"
        printf '%s\n' "$out"
        [ -z "$err" ] || printf '%s\n' "$err" >&2
        exit "$code"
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

    private static readonly string[] ToolFolders = ["/usr/bin", "/bin", "/opt/homebrew/bin", "/usr/local/bin"];

    private static readonly string[] OtherTools = ["jq", "rm", "mkdir", "ln"];

    private readonly string _root = Directory.CreateTempSubdirectory("sqlbranch-fakes-").FullName;

    public FakePrograms()
    {
        All = Folder("all", ("dotnet", Dotnet), ("docker", Docker), ("sqlbranch", SqlBranch));
        WithoutDotnet = Folder("no-dotnet", ("docker", Docker));
        WithoutDocker = Folder("no-docker", ("dotnet", Dotnet));
        WithoutJq = Folder("no-jq", ("dotnet", Dotnet), ("docker", Docker), ("sqlbranch", SqlBranch));
        File.Delete(Path.Combine(WithoutJq, "jq"));
    }

    public string All { get; }

    public string WithoutDotnet { get; }

    public string WithoutDocker { get; }

    public string WithoutJq { get; }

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
        // The programs the script and the fakes use besides the three faked ones.
        foreach (var tool in OtherTools)
        {
            File.CreateSymbolicLink(Path.Combine(folder, tool), Find(tool));
        }
        foreach (var program in programs)
        {
            var path = Path.Combine(folder, program.Name);
            File.WriteAllText(path, (Record + program.Body + "\n").ReplaceLineEndings("\n"));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return folder;
    }

    private static string Find(string tool) =>
        ToolFolders
            .Select(folder => Path.Combine(folder, tool))
            .FirstOrDefault(File.Exists)
        ?? throw new InvalidOperationException($"'{tool}' is needed to test action/run.sh.");
}

/// <summary><c>Output</c> is standard output followed by standard error, which is also in <c>Errors</c>.</summary>
public sealed record ScriptResult(int ExitCode, string Output, IReadOnlyList<string[]> Calls, string Outputs, string Errors);

/// <summary>
/// One run of the script: its own workspace, action folder and runner temp folder, and the
/// environment of a pull request on a hosted x64 Linux runner unless a test changes it.
/// </summary>
public sealed class ActionRun : IDisposable
{
    private static readonly string[] ActionFiles = ["run.sh", "nuget.config"];

    private readonly string _root = Directory.CreateTempSubdirectory("sqlbranch-action-").FullName;
    private readonly string _log;
    private readonly string _outputs;

    public ActionRun(FakePrograms fakes)
    {
        Workspace = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
        ActionFolder = Path.Combine(_root, "action-repo");
        Directory.CreateDirectory(Path.Combine(ActionFolder, "action"));
        foreach (var file in ActionFiles)
        {
            File.Copy(Path.Combine(RepositoryRoot, "action", file), Path.Combine(ActionFolder, "action", file));
        }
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
            ["GITHUB_PATH"] = Path.Combine(_root, "path"),
            ["GITHUB_STEP_SUMMARY"] = Path.Combine(_root, "summary"),
            ["FAKE_SQLBRANCH"] = Path.Combine(fakes.All, "sqlbranch"),
            ["FAKE_SETTINGS"] = Path.Combine(_root, "settings.log"),
            ["FAKE_BRANCH"] = Path.Combine(_root, "branch"),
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

    public string ToolFolder(string version = "0.2.2") => Path.Combine(Environment["RUNNER_TEMP"], "sqlbranch", version);

    public string Read(string variable) => File.Exists(Environment[variable]) ? File.ReadAllText(Environment[variable]) : "";

    /// <summary>Each tool call's first argument, working folder, pool size and require-thin variables.</summary>
    public IReadOnlyList<string[]> ToolSettings() =>
        [.. File.ReadAllLines(Environment["FAKE_SETTINGS"]).Select(line => line.Split('\t'))];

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
        return new ScriptResult(process.ExitCode, await output + await error, calls, outputs, await error);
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
