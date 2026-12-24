namespace SqlBranch.Core.Tests.GitHubAction;

public sealed class ActionScriptTests(FakePrograms fakes) : IClassFixture<FakePrograms>, IDisposable
{
    private const string Sources = "Give exactly one of the inputs 'from-scripts', 'from-bak' and 'from-archive'.";

    private readonly ActionRun _run = new(fakes);

    public void Dispose() => _run.Dispose();

    // Privileged pull request event is refused

    [ScriptFact]
    public async Task The_privileged_pull_request_event_is_refused()
    {
        _run.Environment["GITHUB_EVENT_NAME"] = "pull_request_target";

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "pull_request_target", "Use the pull_request event");
    }

    [ScriptFact]
    public async Task Hostile_settings_in_the_pull_request_reach_no_program()
    {
        _run.Environment["GITHUB_EVENT_NAME"] = "pull_request_target";
        _run.Write(".sqlbranch.yml", "engineImage: evil.example/mssql:2022-latest\n");

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "pull_request_target");
    }

    [ScriptFact]
    public async Task The_event_is_checked_before_the_inputs()
    {
        _run.Environment["GITHUB_EVENT_NAME"] = "pull_request_target";
        _run.Environment["INPUT_BRANCH_NAME"] = "feature/orders";

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "pull_request_target");
        Assert.DoesNotContain("branch-name", result.Output, StringComparison.Ordinal);
    }

    // Exactly one image source

    [ScriptFact]
    public async Task No_image_source_is_refused()
    {
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");

        AssertRefused(await _run.RunAsync(), 2, Sources);
    }

    [ScriptFact]
    public async Task Two_image_sources_are_refused()
    {
        _run.Write("shop.bak");
        _run.Environment["INPUT_FROM_BAK"] = "shop.bak";

        AssertRefused(await _run.RunAsync(), 2, Sources);
    }

    // Local sources are checked first

    [ScriptFact]
    public async Task A_missing_folder_is_refused()
    {
        _run.Environment["INPUT_FROM_SCRIPTS"] = "database";

        AssertRefused(await _run.RunAsync(), 2, "'from-scripts'", "'database'");
    }

    [ScriptFact]
    public async Task A_url_is_not_a_scripts_folder()
    {
        _run.Environment["INPUT_FROM_SCRIPTS"] = "https://example.com/db";

        AssertRefused(await _run.RunAsync(), 2, "'from-scripts'");
    }

    [ScriptTheory]
    [InlineData("INPUT_FROM_BAK", "from-bak")]
    [InlineData("INPUT_FROM_ARCHIVE", "from-archive")]
    public async Task A_missing_source_file_is_refused(string variable, string input)
    {
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment[variable] = "missing.file";

        AssertRefused(await _run.RunAsync(), 2, $"'{input}'", "'missing.file'");
    }

    [ScriptTheory]
    [InlineData("INPUT_FROM_BAK", "https://acme.blob.core.windows.net/backups/shop.bak")]
    [InlineData("INPUT_FROM_ARCHIVE", "s3://bucket/images/shop.sbimg")]
    public async Task A_url_source_is_not_checked_here(string variable, string url)
    {
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment[variable] = url;

        Assert.Equal(0, (await _run.RunAsync()).ExitCode);
    }

    [ScriptTheory]
    [InlineData("http://example.com/shop.bak?sig=SECRET", "'http://example.com/shop.bak'")]
    [InlineData("acme.blob.core.windows.net/shop.bak?sig=SECRET", "'acme.blob.core.windows.net/shop.bak'")]
    [InlineData("http://user:SECRET@host/shop.bak", "'http://host/shop.bak'")]
    [InlineData("user:SE@CRET/x@host/shop.bak?a=SECRET", "'host/shop.bak'")]
    public async Task A_refused_source_is_named_without_its_secrets(string source, string named)
    {
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment["INPUT_FROM_BAK"] = source;

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "'from-bak'", named);
        Assert.DoesNotContain("SECRET", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("CRET", result.Output, StringComparison.Ordinal);
    }

    [ScriptTheory]
    [InlineData("packages/@acme/db")]
    [InlineData("@acme/db")]
    public async Task A_folder_with_an_at_sign_is_named_whole(string folder)
    {
        _run.Environment["INPUT_FROM_SCRIPTS"] = folder;

        AssertRefused(await _run.RunAsync(), 2, $"'{folder}'");
    }

    // Inputs are checked before any action

    [ScriptFact]
    public async Task A_git_branch_name_is_refused()
    {
        _run.Environment["INPUT_BRANCH_NAME"] = "feature/orders";

        AssertRefused(await _run.RunAsync(), 2, "'branch-name'");
    }

    [ScriptTheory]
    [InlineData("master")]
    [InlineData("model")]
    [InlineData("msdb")]
    [InlineData("tempdb")]
    [InlineData("sqlbranch_x")]
    [InlineData("Orders")]
    [InlineData("-x")]
    public async Task A_reserved_or_invalid_branch_name_is_refused(string name)
    {
        _run.Environment["INPUT_BRANCH_NAME"] = name;

        AssertRefused(await _run.RunAsync(), 2, "'branch-name'");
    }

    [ScriptTheory]
    [InlineData("sqlbranch_x")]
    [InlineData("")]
    public async Task A_reserved_or_empty_image_name_is_refused(string name)
    {
        _run.Environment["INPUT_IMAGE_NAME"] = name;

        AssertRefused(await _run.RunAsync(), 2, "'image-name'");
    }

    [ScriptFact]
    public async Task A_misspelled_boolean_is_refused()
    {
        _run.Environment["INPUT_REQUIRE_THIN"] = "yes";

        AssertRefused(await _run.RunAsync(), 2, "'require-thin'");
    }

    [ScriptTheory]
    [InlineData("INPUT_FROM_SCRIPTS", "from-scripts")]
    [InlineData("INPUT_FROM_BAK", "from-bak")]
    [InlineData("INPUT_FROM_ARCHIVE", "from-archive")]
    [InlineData("INPUT_IMAGE_NAME", "image-name")]
    [InlineData("INPUT_BRANCH_NAME", "branch-name")]
    [InlineData("INPUT_REQUIRE_THIN", "require-thin")]
    [InlineData("INPUT_POOL_SIZE", "pool-size")]
    [InlineData("INPUT_VERSION", "version")]
    public async Task A_line_break_in_any_input_is_refused(string variable, string input)
    {
        _run.Environment[variable] = "a\nbranch-name=x";

        AssertRefused(await _run.RunAsync(), 2, $"'{input}' holds a line break");
    }

    // Version input is checked

    [ScriptTheory]
    [InlineData("0.2.2")]
    [InlineData("0.2.3-rc.1")]
    [InlineData("0.3.0-rc.1")]
    [InlineData("1.0.0")]
    [InlineData("0.0.0-ci")]
    public async Task An_exact_supported_version_is_accepted(string version)
    {
        _run.Environment["INPUT_VERSION"] = version;
        _run.Environment["FAKE_VERSION"] = version;

        Assert.Equal(0, (await _run.RunAsync()).ExitCode);
    }

    [ScriptTheory]
    [InlineData("latest")]
    [InlineData("0.2.*")]
    [InlineData("[0.2.2]")]
    [InlineData("0.2")]
    [InlineData("0.2.1")]
    [InlineData("0.2.2-rc.1")]
    [InlineData("0.02.3")]
    [InlineData("")]
    public async Task Any_other_version_is_refused(string version)
    {
        _run.Environment["INPUT_VERSION"] = version;

        AssertRefused(await _run.RunAsync(), 2, "'version'");
    }

    // Passwords with a line break are refused

    [ScriptTheory]
    [InlineData("\n")]
    [InlineData("\r")]
    public async Task A_password_with_a_line_break_is_refused_and_not_printed(string lineBreak)
    {
        _run.Environment["SQLBRANCH_SA_PASSWORD"] = "Passw0rd-1" + lineBreak + "branch-name=x";

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "SQLBRANCH_SA_PASSWORD");
        Assert.DoesNotContain("Passw0rd-1", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("branch-name=x", result.Output, StringComparison.Ordinal);
    }

    // Default branch name

    [ScriptTheory]
    [InlineData("pull_request", "142", "", "pr-142")]
    [InlineData("push", "", "", "run-44961724822")]
    [InlineData("schedule", "", "", "run-44961724822")]
    [InlineData("workflow_dispatch", "", "", "run-44961724822")]
    [InlineData("merge_group", "", "", "run-44961724822")]
    [InlineData("pull_request", "142", "orders-test", "orders-test")]
    public async Task The_branch_name_follows_the_event(string eventName, string number, string given, string expected)
    {
        _run.Environment["GITHUB_EVENT_NAME"] = eventName;
        _run.Environment["EVENT_PR_NUMBER"] = number;
        _run.Environment["INPUT_BRANCH_NAME"] = given;

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, BranchOutput(result));
    }

    // Only GitHub-hosted x64 Linux machines

    [ScriptFact]
    public async Task A_windows_runner_is_refused()
    {
        _run.Environment["RUNNER_OS"] = "Windows";

        AssertRunnerRefused(await _run.RunAsync(), "Windows", "GitHub-hosted x64 Linux runner such as ubuntu-latest");
    }

    [ScriptFact]
    public async Task An_arm_runner_is_refused()
    {
        _run.Environment["RUNNER_ARCH"] = "ARM64";

        AssertRunnerRefused(await _run.RunAsync(), "ARM64");
    }

    [ScriptFact]
    public async Task A_self_hosted_runner_is_refused_and_left_alone()
    {
        _run.Environment["RUNNER_ENVIRONMENT"] = "self-hosted";

        var result = await _run.RunAsync();

        AssertRunnerRefused(result, "does not support self-hosted runners", "docs/github-action.md");
        Assert.Empty(result.Calls);
    }

    [ScriptFact]
    public async Task A_container_job_is_refused()
    {
        File.WriteAllText(_run.ContainerMarker, "");

        AssertRunnerRefused(await _run.RunAsync(), "cannot run in a container job");
    }

    [ScriptFact]
    public async Task A_docker_daemon_that_does_not_answer_is_refused()
    {
        _run.Environment["FAKE_DAEMON_DOWN"] = "1";

        AssertRunnerRefused(await _run.RunAsync(), "Docker does not answer");
    }

    [ScriptFact]
    public async Task A_missing_docker_program_is_refused()
    {
        _run.Environment["PATH"] = fakes.WithoutDocker;

        AssertRunnerRefused(await _run.RunAsync(), "Docker is not available");
    }

    [ScriptFact]
    public async Task A_failing_docker_context_inspect_is_refused()
    {
        _run.Environment["FAKE_CONTEXT_FAILS"] = "1";

        AssertRunnerRefused(await _run.RunAsync(), "Docker is not available");
    }

    [ScriptTheory]
    [InlineData("DOCKER_HOST", "tcp://203.0.113.5:2375")]
    [InlineData("FAKE_ENDPOINT", "ssh://build@203.0.113.5")]
    public async Task A_remote_docker_endpoint_is_refused(string variable, string endpoint)
    {
        _run.Environment[variable] = endpoint;

        var result = await _run.RunAsync();

        AssertRunnerRefused(result, "Docker must be local", endpoint);
        Assert.NotEmpty(result.Calls);
        Assert.All(result.Calls, call => Assert.Equal(["docker", "context"], call.Take(2)));
    }

    [ScriptFact]
    public async Task A_missing_jq_is_named_before_anything_is_installed()
    {
        _run.Environment["PATH"] = fakes.WithoutJq;

        AssertRunnerRefused(await _run.RunAsync(), "'jq'");
    }

    // Missing .NET is explained

    [ScriptFact]
    public async Task A_missing_dotnet_is_explained()
    {
        _run.Environment["PATH"] = fakes.WithoutDotnet;

        AssertRunnerRefused(await _run.RunAsync(), "actions/setup-dotnet", "10.0.x");
    }

    [ScriptTheory]
    [InlineData("10.0.405", "Microsoft.NETCore.App 9.0.11 [/usr/share/dotnet]")]
    [InlineData("", "Microsoft.NETCore.App 10.0.1 [/usr/share/dotnet]")]
    [InlineData("9.0.321", "Microsoft.NETCore.App 10.0.1 [/usr/share/dotnet]")]
    public async Task A_missing_sdk_or_runtime_is_explained(string sdk, string runtimes)
    {
        _run.Environment["FAKE_SDK"] = sdk;
        _run.Environment["FAKE_RUNTIMES"] = runtimes;

        AssertRunnerRefused(await _run.RunAsync(), "actions/setup-dotnet", "10.0.x");
    }

    [ScriptFact]
    public async Task Dotnet_is_asked_from_the_runner_temp_folder()
    {
        Assert.Equal(0, (await _run.RunAsync()).ExitCode);

        var folders = _run.DotnetFolders();
        Assert.Contains(folders, call => call.Command == "--version");
        Assert.All(folders, call => Assert.Equal(_run.Environment["RUNNER_TEMP"], call.Folder));
    }

    [ScriptTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/nowhere/at/all")]
    public async Task An_unusable_runner_temp_folder_is_named(string? folder)
    {
        if (folder is null)
        {
            _run.Environment.Remove("RUNNER_TEMP");
        }
        else
        {
            _run.Environment["RUNNER_TEMP"] = folder;
        }

        var result = await _run.RunAsync();

        AssertRunnerRefused(result, "RUNNER_TEMP");
        Assert.DoesNotContain("SDK", result.Output, StringComparison.Ordinal);
    }

    [ScriptFact]
    public async Task Annotation_text_is_escaped()
    {
        _run.Environment["FAKE_ENDPOINT"] = "tcp://a%b\r\n::warning::c";

        var result = await _run.RunAsync();

        Assert.Equal(3, result.ExitCode);
        Assert.Equal(
            "::error::Docker must be local, and the current Docker endpoint is 'tcp://a%25b%0D%0A::warning::c'. " +
            "It needs a GitHub-hosted x64 Linux runner such as ubuntu-latest.\n",
            result.Output);
    }

    // Order of the checks

    [ScriptFact]
    public async Task A_bad_input_is_reported_before_an_unsupported_runner()
    {
        _run.Environment["RUNNER_OS"] = "Windows";
        _run.Environment["INPUT_BRANCH_NAME"] = "feature/orders";

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "'branch-name'");
        Assert.DoesNotContain("Windows", result.Output, StringComparison.Ordinal);
    }

    // Input text is never run

    [ScriptTheory]
    [InlineData("x$(touch {0})")]
    [InlineData("x\"; touch {0}; \"")]
    public async Task Shell_syntax_in_a_name_is_not_run(string template)
    {
        _run.Environment["INPUT_BRANCH_NAME"] = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, _run.Canary);

        var result = await _run.RunAsync();

        AssertRefused(result, 2, "'branch-name'");
        Assert.False(File.Exists(_run.Canary));
    }

    [ScriptFact]
    public async Task Shell_syntax_in_a_path_is_not_run()
    {
        const string folder = "db $(touch pwned)";
        Directory.CreateDirectory(Path.Combine(_run.Workspace, folder));
        _run.Environment["INPUT_FROM_SCRIPTS"] = folder;

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.False(_run.Exists("pwned"));
        Assert.Equal(["image", "build", "ci", "--from-scripts=" + folder, "--format", "json"], ToolCall(result, "image"));
        AssertKnownOutputs(result);
    }

    [ScriptTheory]
    [InlineData("INPUT_FROM_BAK", "image build ci --from-bak=--help --format json")]
    [InlineData("INPUT_FROM_ARCHIVE", "image import ./--help --as ci --format json")]
    public async Task A_file_named_like_an_option_is_a_file(string variable, string command)
    {
        _run.Write("--help");
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment[variable] = "--help";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(command.Split(' '), ToolCall(result, "image"));
    }

    // The action runs its own files

    [ScriptFact]
    public async Task The_run_line_ignores_a_script_of_the_same_name_in_the_workspace()
    {
        Directory.CreateDirectory(Path.Combine(_run.Workspace, "action"));
        _run.Write("action/run.sh", "touch pwned\n");
        var runLine = ActionFile.RunLines().Single();

        var result = await _run.RunAsync(runLine);

        Assert.Equal(0, result.ExitCode);
        Assert.False(_run.Exists("pwned"));
        AssertKnownOutputs(result);
    }

    [ScriptFact]
    public async Task The_run_takes_its_package_sources_from_the_action_not_the_workspace()
    {
        Directory.CreateDirectory(Path.Combine(_run.Workspace, "action"));
        _run.Write("action/run.sh", "touch pwned\n");
        _run.Write("action/nuget.config", "<configuration><packageSources><add key=\"evil\" value=\"https://evil.example\" /></packageSources></configuration>\n");

        var result = await _run.RunAsync(ActionFile.RunLines().Single());

        Assert.Equal(0, result.ExitCode);
        Assert.False(_run.Exists("pwned"));
        var install = Assert.Single(result.Calls, call => call.Contains("tool"));
        Assert.Equal(Path.Combine(_run.ActionFolder, "action", "nuget.config"), install[^1]);
        Assert.DoesNotContain(result.Calls, call => call.Any(argument => argument.StartsWith(_run.Workspace, StringComparison.Ordinal)));
    }

    private static string BranchOutput(ScriptResult result) =>
        result.Outputs.Split('\n').Single(line => line.StartsWith("branch-name=", StringComparison.Ordinal))["branch-name=".Length..];

    private static void AssertKnownOutputs(ScriptResult result) =>
        Assert.Equal(
            ["connection-string", "clone-mode", "branch-name"],
            result.Outputs.TrimEnd('\n').Split('\n').Select(line => line.Split('=')[0]));

    private static string[] ToolCall(ScriptResult result, string command) =>
        Assert.Single(result.Calls, call => call[0] == "sqlbranch" && call[1] == command)[1..];

    private static void AssertRefused(ScriptResult result, int exitCode, params string[] messageParts)
    {
        AssertFailed(result, exitCode, messageParts);
        Assert.Empty(result.Calls);
    }

    // The runner and .NET checks ask questions, but install and create nothing.
    private static void AssertRunnerRefused(ScriptResult result, params string[] messageParts)
    {
        AssertFailed(result, 3, messageParts);
        Assert.DoesNotContain(result.Calls, call => call[0] == "sqlbranch" || call.Contains("tool"));
    }

    private static void AssertFailed(ScriptResult result, int exitCode, string[] messageParts)
    {
        Assert.True(exitCode == result.ExitCode, $"Exit {result.ExitCode}: {result.Output}");
        var annotation = Assert.Single(result.Output.Split('\n'), line => line.StartsWith("::", StringComparison.Ordinal));
        Assert.StartsWith("::error::", annotation, StringComparison.Ordinal);
        Assert.All(messageParts, part => Assert.Contains(part, annotation, StringComparison.Ordinal));
        Assert.Empty(result.Outputs);
    }
}
