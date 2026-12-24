namespace SqlBranch.Core.Tests.GitHubAction;

public sealed class ActionInstallAndRunTests(FakePrograms fakes) : IClassFixture<FakePrograms>, IDisposable
{
    private const string Password = "AbCdEfGhIjKlMnOpQrStUvWxYz012345";

    private readonly ActionRun _run = new(fakes);

    public void Dispose() => _run.Dispose();

    // Fixed tool version

    [ScriptFact]
    public async Task The_given_version_is_installed_from_the_actions_own_source_list()
    {
        _run.Environment["INPUT_VERSION"] = "0.3.0";
        _run.Environment["FAKE_VERSION"] = "0.3.0";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        var install = Assert.Single(result.Calls, call => call[0] == "dotnet" && call[1] == "tool");
        Assert.Equal(
            [
                "dotnet", "tool", "install", "SqlBranch", "--version", "0.3.0",
                "--tool-path", _run.ToolFolder("0.3.0"),
                "--configfile", Path.Combine(_run.ActionFolder, "action", "nuget.config"),
            ],
            install);
        Assert.Contains(_run.DotnetFolders(), call => call.Command == "tool" && call.Folder == _run.Environment["RUNNER_TEMP"]);
        Assert.Equal(_run.ToolFolder("0.3.0") + "\n", _run.Read("GITHUB_PATH"));
    }

    [ScriptFact]
    public async Task A_version_that_cannot_be_installed_may_not_be_published_yet()
    {
        _run.Environment["INPUT_VERSION"] = "0.9.0";
        _run.Environment["FAKE_INSTALL_ERROR"] = "error NU1102: Unable to find package";

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "SqlBranch 0.9.0", "may not be published yet");
        Assert.Contains("NU1102", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Calls, call => call[0] == "sqlbranch");
    }

    [ScriptFact]
    public async Task A_tool_that_reports_another_version_is_refused()
    {
        _run.Environment["FAKE_VERSION"] = "0.2.3";

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "'0.2.3'", "not 0.2.2");
    }

    [ScriptFact]
    public async Task A_second_call_in_a_job_does_not_install_again()
    {
        Assert.Equal(0, (await _run.RunAsync()).ExitCode);
        _run.Environment["INPUT_IMAGE_NAME"] = "b";
        _run.Environment["INPUT_BRANCH_NAME"] = "b";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Single(result.Calls, call => call[0] == "dotnet" && call[1] == "tool");
    }

    // The number itself changes with each release, which release.yml checks against the tag.
    [ScriptFact]
    public void The_default_version_is_one_exact_version() =>
        Assert.Matches("^[0-9]+\\.[0-9]+\\.[0-9]+$", ActionFile.Entries("inputs").Single(input => input.Name == "version").Default);

    // One step gives a job a branch

    [ScriptFact]
    public async Task A_pull_request_with_a_scripts_folder_gets_a_branch()
    {
        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                "--version",
                "init --format json",
                "image build ci --from-scripts=db --format json",
                "branch create pr-142 --from ci --format json",
                "branch list --format json",
                "branch conn pr-142 --format json",
            ],
            ToolCalls(result));
        Assert.Equal(
            $"connection-string=Data Source=127.0.0.1,14330;Initial Catalog=pr-142;User ID=sa;Password={Password};Encrypt=True\n" +
            "clone-mode=thin\nbranch-name=pr-142\n",
            result.Outputs);
        Assert.All(_run.ToolSettings(), call => Assert.Equal(_run.Workspace, call[1]));
    }

    [ScriptTheory]
    [InlineData("INPUT_FROM_ARCHIVE", "shop.sbimg", "image import ./shop.sbimg --as shop --format json")]
    [InlineData("INPUT_FROM_ARCHIVE", "https://a.example/shop.sbimg", "image import https://a.example/shop.sbimg --as shop --format json")]
    [InlineData("INPUT_FROM_BAK", "shop.bak", "image build shop --from-bak=shop.bak --format json")]
    public async Task A_backup_or_archive_becomes_the_image(string variable, string source, string command)
    {
        _run.Write("shop.sbimg");
        _run.Write("shop.bak");
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment[variable] = source;
        _run.Environment["INPUT_IMAGE_NAME"] = "shop";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(command, ToolCalls(result));
        Assert.Contains("branch create pr-142 --from shop --format json", ToolCalls(result));
    }

    [ScriptFact]
    public async Task An_absolute_archive_path_is_passed_as_it_is()
    {
        var path = Path.Combine(_run.Workspace, "shop.sbimg");
        _run.Write("shop.sbimg");
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment["INPUT_FROM_ARCHIVE"] = path;

        var result = await _run.RunAsync();

        Assert.Contains($"image import {path} --as ci --format json", ToolCalls(result));
    }

    [ScriptTheory]
    [InlineData("offline", "is offline, not online")]
    [InlineData("", "is not listed, not online")]
    public async Task A_branch_that_is_not_online_fails(string state, string message)
    {
        _run.Environment["FAKE_STATE"] = state;

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "Branch 'pr-142'", message);
        Assert.DoesNotContain(ToolCalls(result), call => call.StartsWith("branch conn", StringComparison.Ordinal));
    }

    [ScriptFact]
    public async Task A_warning_from_branch_conn_fails_and_neither_stream_is_printed()
    {
        // The wording of BranchConnector.
        _run.Environment["FAKE_ERR_conn"] =
            "warning: The database of branch 'pr-142' is offline, not online, so this connection string will not work until it is brought back.";

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "'pr-142'", "warning");
        Assert.DoesNotContain("will not work until", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("is offline", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("brought back", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, result.Output, StringComparison.Ordinal);
    }

    // Repository settings apply

    [ScriptFact]
    public async Task The_tool_runs_in_the_workspace_and_only_the_given_inputs_override_the_repository_file()
    {
        _run.Write(".sqlbranch.yml", "port: 15000\nrequireThin: true\n");

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.All(_run.ToolSettings(), call => Assert.Equal([_run.Workspace, "unset", "unset"], call[1..]));
    }

    [ScriptFact]
    public async Task An_invalid_repository_file_is_the_tools_error()
    {
        _run.Environment["FAKE_EXIT_init"] = "2";
        _run.Environment["FAKE_OUT_init"] = Error("config_error", "/w/.sqlbranch.yml: unknown key 'prot'.");

        var result = await _run.RunAsync();

        AssertFailed(result, 2, "config_error", ".sqlbranch.yml", "'prot'");
    }

    // Storage secrets come from the environment

    [ScriptFact]
    public async Task A_missing_storage_secret_is_the_tools_error()
    {
        _run.Environment.Remove("INPUT_FROM_SCRIPTS");
        _run.Environment["INPUT_FROM_ARCHIVE"] = "https://acme.blob.core.windows.net/images/shop.sbimg";
        _run.Environment["FAKE_EXIT_image"] = "2";
        _run.Environment["FAKE_OUT_image"] = Error("config_error", "SQLBRANCH_AZURE_SAS_TOKEN is not set or is empty.");

        var result = await _run.RunAsync();

        AssertFailed(result, 2, "image import", "SQLBRANCH_AZURE_SAS_TOKEN");
    }

    // No token or secret needed; Image name

    [ScriptFact]
    public async Task A_fork_pull_request_without_secrets_succeeds()
    {
        Assert.DoesNotContain(_run.Environment.Keys, name => name.StartsWith("SQLBRANCH_", StringComparison.Ordinal) || name.Contains("TOKEN", StringComparison.Ordinal));

        Assert.Equal(0, (await _run.RunAsync()).ExitCode);
    }

    [ScriptFact]
    public void The_image_is_named_ci_by_default() =>
        Assert.Equal("ci", ActionFile.Entries("inputs").Single(input => input.Name == "image-name").Default);

    // Outputs

    [ScriptFact]
    public async Task A_copy_mode_pool_succeeds_with_a_warning()
    {
        _run.Environment["FAKE_MODE"] = "copy";
        _run.Environment["FAKE_ERR_init"] = "warning: The pool cannot share blocks: no privileged container.";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("clone-mode=copy\n", result.Outputs, StringComparison.Ordinal);
        Assert.Contains(RunnerLines(result.Output), line => line.StartsWith("::warning::", StringComparison.Ordinal) && line.Contains("full copy", StringComparison.Ordinal));
        Assert.Contains("no privileged container", result.Output, StringComparison.Ordinal);
    }

    [ScriptFact]
    public async Task A_failed_image_build_sets_no_output()
    {
        _run.Environment["FAKE_EXIT_image"] = "1";
        _run.Environment["FAKE_OUT_image"] = Error("script_failed", "002_seed.sql: Incorrect syntax near 'x'.");

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "image build", "script_failed", "002_seed.sql");
        Assert.DoesNotContain(ToolCalls(result), call => call.StartsWith("branch", StringComparison.Ordinal));
    }

    // Thin mode can be required in a job

    [ScriptFact]
    public async Task Required_thin_mode_that_is_not_possible_stops_before_the_image()
    {
        _run.Environment["INPUT_REQUIRE_THIN"] = "true";
        _run.Environment["FAKE_MODE"] = "copy";
        _run.Environment["FAKE_ERR_init"] = "warning: The pool cannot share blocks: no privileged container.";

        var result = await _run.RunAsync();

        AssertFailed(result, 3, "'require-thin'");
        Assert.Contains("no privileged container", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(ToolCalls(result), call => call.StartsWith("image", StringComparison.Ordinal));
    }

    [ScriptFact]
    public async Task Required_thin_mode_that_is_possible_succeeds()
    {
        _run.Environment["INPUT_REQUIRE_THIN"] = "true";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("clone-mode=thin\n", result.Outputs, StringComparison.Ordinal);
        Assert.All(_run.ToolSettings(), call => Assert.Equal("true", call[3]));
    }

    // Pool size input

    [ScriptFact]
    public async Task The_pool_size_reaches_every_command()
    {
        _run.Environment["INPUT_POOL_SIZE"] = "10GB";

        Assert.Equal(0, (await _run.RunAsync()).ExitCode);
        Assert.All(_run.ToolSettings(), call => Assert.Equal("10GB", call[2]));
    }

    [ScriptTheory]
    [InlineData("init", "3", "host_disk_full", "The pool needs 60 GB and 12 GB is free.")]
    [InlineData("image", "1", "pool_full", "The pool is full.")]
    public async Task A_lack_of_space_names_the_pool_size_input(string command, string exit, string code, string message)
    {
        _run.Environment["FAKE_EXIT_" + command] = exit;
        _run.Environment["FAKE_OUT_" + command] = Error(code, message);

        var result = await _run.RunAsync();

        AssertFailed(result, int.Parse(exit, System.Globalization.CultureInfo.InvariantCulture), code, message, "'pool-size'");
    }

    // The tool stays available

    [ScriptFact]
    public async Task The_same_image_name_twice_is_the_tools_error()
    {
        _run.Environment["FAKE_EXIT_image"] = "1";
        _run.Environment["FAKE_OUT_image"] = Error("image_exists", "Image 'ci' already exists.");

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "image_exists");
    }

    // Development use notice

    [ScriptFact]
    public async Task The_log_names_the_edition_and_the_development_use_notice()
    {
        var result = await _run.RunAsync();

        Assert.Contains("SqlBranch engine edition: Developer Edition (64-bit)", result.Output, StringComparison.Ordinal);
        Assert.Contains("development and test use only", result.Output, StringComparison.Ordinal);
    }

    // Failures name the stage; Tool output cannot command the runner

    [ScriptTheory]
    [InlineData("init", "init", "3")]
    [InlineData("image", "image build", "1")]
    [InlineData("create", "branch create", "2")]
    [InlineData("list", "branch list", "3")]
    public async Task A_failed_command_gives_its_exit_code_stage_and_error(string command, string stage, string exit)
    {
        _run.Environment["FAKE_EXIT_" + command] = exit;
        _run.Environment["FAKE_OUT_" + command] = Error("operation_failed", "Something broke.");

        var result = await _run.RunAsync();

        AssertFailed(result, int.Parse(exit, System.Globalization.CultureInfo.InvariantCulture), $"The '{stage}' step failed: operation_failed: Something broke.");
    }

    [ScriptFact]
    public async Task A_message_cannot_issue_a_workflow_command()
    {
        _run.Environment["FAKE_EXIT_image"] = "1";
        _run.Environment["FAKE_OUT_image"] = """{"error":{"code":"script_failed","message":"50% done\r\n::warning::from-script"}}""";
        _run.Environment["FAKE_ERR_image"] = "warning: slow\n::warning::not-a-warning-line\nwarning: ::warning::from-warning";

        var result = await _run.RunAsync();

        var command = Assert.Single(RunnerLines(result.Output));
        Assert.Equal("::error::The 'image build' step failed: script_failed: 50%25 done%0D%0A::warning::from-script", command);
        Assert.Contains("warning: ::warning::from-warning", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("not-a-warning-line", result.Output, StringComparison.Ordinal);
    }

    [ScriptTheory]
    [InlineData("SQLBRANCH_AZURE_SAS_TOKEN", "sv=1&sig=Ab*c?12[3]secret", "sv=1&sig=Ab*c?12[3]secret")]
    [InlineData("SQLBRANCH_AZURE_SAS_TOKEN", "?sv=1&sig=Ab*c?12[3]secret", "sv=1&sig=Ab*c?12[3]secret")]
    [InlineData("SQLBRANCH_S3_ACCESS_KEY_ID", "AKIA*?[x]", "AKIA*?[x]")]
    [InlineData("SQLBRANCH_S3_SECRET_ACCESS_KEY", "s3*cr?t[1]", "s3*cr?t[1]")]
    [InlineData("SQLBRANCH_SA_PASSWORD", "Aa1*?[z]-long", "Aa1*?[z]-long")]
    public async Task A_secret_in_a_message_or_warning_is_replaced(string variable, string value, string echoed)
    {
        _run.Environment[variable] = value;
        _run.Environment["FAKE_EXIT_image"] = "1";
        _run.Environment["FAKE_OUT_image"] = Error("operation_failed", $"Request with {echoed} was refused.");
        _run.Environment["FAKE_ERR_image"] = $"warning: sent {echoed}";

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "Request with *** was refused.");
        Assert.Contains("warning: sent ***", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(
            RunnerLines(result.Output),
            line => !line.StartsWith("::add-mask::", StringComparison.Ordinal) && line.Contains(echoed, StringComparison.Ordinal));
    }

    [ScriptFact]
    public async Task A_secret_is_matched_literally_and_an_empty_one_is_skipped()
    {
        _run.Environment["SQLBRANCH_S3_ACCESS_KEY_ID"] = "a*b";
        _run.Environment["SQLBRANCH_AZURE_SAS_TOKEN"] = "";
        _run.Environment["FAKE_EXIT_image"] = "1";
        _run.Environment["FAKE_OUT_image"] = Error("operation_failed", "a thing at the lab.");

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "a thing at the lab.");
    }

    [ScriptTheory]
    [InlineData("SQLBRANCH_S3_ACCESS_KEY_ID", "minio", "SQLBRANCH_S3_SECRET_ACCESS_KEY", "minio-Tail9")]
    [InlineData("SQLBRANCH_SA_PASSWORD", "Aa1-pass", "SQLBRANCH_AZURE_SAS_TOKEN", "sv=1&sig=Aa1-passTail9")]
    public async Task A_secret_that_holds_another_is_replaced_whole(string inner, string innerValue, string outer, string outerValue)
    {
        _run.Environment[inner] = innerValue;
        _run.Environment[outer] = outerValue;
        _run.Environment["FAKE_EXIT_image"] = "1";
        _run.Environment["FAKE_OUT_image"] = Error("operation_failed", $"Refused {outerValue}.");
        _run.Environment["FAKE_ERR_image"] = $"warning: sent {outerValue}";

        var tool = await _run.RunAsync();
        Directory.Delete(_run.ToolFolder(), recursive: true);
        _run.Environment["FAKE_INSTALL_ERROR"] = $"error: proxy said {outerValue}";
        var install = await _run.RunAsync();

        AssertFailed(tool, 1, "Refused ***.");
        Assert.Contains("warning: sent ***\n", tool.Output, StringComparison.Ordinal);
        Assert.Contains("error: proxy said ***\n", install.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Tail9", Unmasked(tool.Output), StringComparison.Ordinal);
        Assert.DoesNotContain("Tail9", Unmasked(install.Output), StringComparison.Ordinal);
    }

    [ScriptFact]
    public async Task Failing_install_output_is_redacted_and_cannot_command_the_runner()
    {
        _run.Environment["SQLBRANCH_S3_SECRET_ACCESS_KEY"] = "made-up-key";
        _run.Environment["FAKE_INSTALL_ERROR"] = "::warning::x made-up-key";

        var result = await _run.RunAsync();

        Assert.Contains("::warning::x ***\n", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("made-up-key", result.Output, StringComparison.Ordinal);
        Assert.StartsWith("::error::", Assert.Single(RunnerLines(result.Output)), StringComparison.Ordinal);
    }

    [ScriptFact]
    public async Task The_edition_notice_is_redacted_and_cannot_command_the_runner()
    {
        _run.Environment["SQLBRANCH_S3_SECRET_ACCESS_KEY"] = "made-up-key";
        _run.Environment["FAKE_OUT_init"] =
            """{"ok":true,"engine":{"edition":"Developer"},"pool":{"cloneMode":"thin"},"notice":"::warning::x made-up-key"}""";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("::warning::x ***\n", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("made-up-key", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(RunnerLines(result.Output), line => line.StartsWith("::warning::", StringComparison.Ordinal));
    }

    [ScriptFact]
    public async Task The_stop_commands_token_differs_between_runs()
    {
        var first = StopTokens((await _run.RunAsync()).Output);
        var second = StopTokens((await _run.RunAsync()).Output);

        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        Assert.Empty(first.Intersect(second));
    }

    [ScriptTheory]
    [InlineData("0")]
    [InlineData("1")]
    public async Task No_captured_error_stream_stays_on_disk(string exit)
    {
        _run.Environment["FAKE_EXIT_conn"] = exit;
        _run.Environment["FAKE_ERR_conn"] = "made-up diagnostics";

        var result = await _run.RunAsync();

        Assert.Equal(int.Parse(exit, System.Globalization.CultureInfo.InvariantCulture), result.ExitCode);
        Assert.Empty(Directory.GetFiles(_run.Environment["RUNNER_TEMP"], "sqlbranch-stderr-*"));
    }

    [ScriptTheory]
    [InlineData("init")]
    [InlineData("image")]
    public async Task Output_that_is_not_json_is_not_printed(string command)
    {
        _run.Environment["FAKE_EXIT_" + command] = "1";
        _run.Environment["FAKE_OUT_" + command] = "raw-output-marker";
        _run.Environment["FAKE_ERR_" + command] = "raw-error-marker";

        var result = await _run.RunAsync();

        AssertFailed(result, 1, "failed with exit code 1 and no readable result");
        Assert.DoesNotContain("raw-", result.Output, StringComparison.Ordinal);
    }

    [ScriptFact]
    public async Task Nothing_is_written_to_the_step_summary()
    {
        Assert.Equal(0, (await _run.RunAsync()).ExitCode);

        Assert.Equal("", _run.Read("GITHUB_STEP_SUMMARY"));
    }

    private static string Unmasked(string output) =>
        string.Join('\n', output.Split('\n').Where(line => !line.StartsWith("::add-mask::", StringComparison.Ordinal)));

    private static string[] StopTokens(string output) =>
        [.. output.Split('\n')
            .Where(line => line.StartsWith("::stop-commands::", StringComparison.Ordinal))
            .Select(line => line["::stop-commands::".Length..])];

    private static string Error(string code, string message) =>
        System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = new { code, message } });

    private static string[] ToolCalls(ScriptResult result) =>
        [.. result.Calls.Where(call => call[0] == "sqlbranch").Select(call => string.Join(' ', call[1..]))];

    /// <summary>The lines the runner would act on: those starting "::" outside a stop-commands block.</summary>
    private static List<string> RunnerLines(string output)
    {
        var lines = new List<string>();
        string? resume = null;
        foreach (var line in output.Split('\n'))
        {
            if (resume is not null)
            {
                resume = line == resume ? null : resume;
            }
            else if (line.StartsWith("::stop-commands::", StringComparison.Ordinal))
            {
                resume = $"::{line["::stop-commands::".Length..]}::";
            }
            else if (line.StartsWith("::", StringComparison.Ordinal))
            {
                lines.Add(line);
            }
        }

        Assert.Null(resume);
        return lines;
    }

    private static void AssertFailed(ScriptResult result, int exitCode, params string[] messageParts)
    {
        Assert.True(exitCode == result.ExitCode, $"Exit {result.ExitCode}: {result.Output}");
        var error = Assert.Single(RunnerLines(result.Output), line => line.StartsWith("::error::", StringComparison.Ordinal));
        Assert.All(messageParts, part => Assert.Contains(part, error, StringComparison.Ordinal));
        Assert.Empty(result.Outputs);
    }
}
