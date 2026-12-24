using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace SqlBranch.Core.Tests.GitHubAction;

public sealed class ActionMaskingTests(FakePrograms fakes) : IClassFixture<FakePrograms>, IDisposable
{
    private const string Generated = "AbCdEfGhIjKlMnOpQrStUvWxYz012345";

    private const string GeneratedConnection =
        "Data Source=127.0.0.1,14330;Initial Catalog=pr-142;User ID=sa;Password=" + Generated + ";Encrypt=True";

    private const string Mask = "::add-mask::";

    private readonly ActionRun _run = new(fakes);

    public void Dispose() => _run.Dispose();

    [ScriptFact]
    public async Task The_masks_are_registered_before_the_outputs_are_written()
    {
        // The outputs file and the log become one stream, which keeps their order.
        _run.Environment["GITHUB_OUTPUT"] = "/dev/stdout";

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split('\n').ToList();
        var written = lines.IndexOf("connection-string=" + GeneratedConnection);
        Assert.True(written > 0);
        Assert.InRange(lines.IndexOf(Mask + GeneratedConnection), 0, written - 1);
        Assert.InRange(lines.IndexOf(Mask + Generated), 0, written - 1);
    }

    [ScriptFact]
    public async Task The_password_and_the_string_appear_only_in_mask_commands()
    {
        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        AssertOnlyMasked(result, Generated, GeneratedConnection);
    }

    // What SqlClient writes for a password with one kind of quote, and with both.
    [ScriptTheory]
    [InlineData("Aa1;\"%x-long", "Aa1;\"%x-long")]
    [InlineData("Aa1;'%x-long", "Aa1;'%x-long")]
    [InlineData("Aa1;\"'%x-long", "Aa1;\"\"'%x-long")]
    public async Task A_given_password_is_masked_from_the_variable_and_escaped(string password, string written)
    {
        var connection = new SqlConnectionStringBuilder
        {
            DataSource = "127.0.0.1,14330",
            InitialCatalog = "pr-142",
            UserID = "sa",
            Password = password,
            TrustServerCertificate = true,
        }.ConnectionString;
        Assert.Contains(written, connection, StringComparison.Ordinal);
        _run.Environment["SQLBRANCH_SA_PASSWORD"] = password;
        _run.Environment["FAKE_OUT_conn"] = Connection(connection);

        var result = await _run.RunAsync();

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split('\n').ToList();
        // First before any program is installed or run.
        Assert.InRange(lines.IndexOf(Mask + Escaped(password)), 0, lines.FindIndex(line => line.StartsWith("install:", StringComparison.Ordinal)) - 1);
        Assert.Contains(Mask + Escaped(written), lines);
        Assert.Contains(Mask + Escaped(connection), lines);
        AssertOnlyMasked(result, "%x-long", "%25x-long");
        Assert.Contains($"connection-string={connection}\n", result.Outputs, StringComparison.Ordinal);
    }

    [ScriptTheory]
    [InlineData("Data Source=x;Password=short-made-up;Encrypt=True")]
    [InlineData("Data Source=x;Password=\"Aa1;made-up-password\";Encrypt=True")]
    [InlineData("Data Source=x;Password=AbCdEfGhIjKlMnOpQrStUvWxYz0123456789;Encrypt=True")]
    public async Task A_password_that_cannot_be_found_fails_without_output(string connection)
    {
        _run.Environment["FAKE_OUT_conn"] = Connection(connection);

        var result = await _run.RunAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Outputs);
        Assert.Contains("cannot be masked", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Data Source", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("made-up", result.Output, StringComparison.Ordinal);
    }

    [ScriptTheory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public async Task A_connection_string_with_a_line_break_fails_without_output(string lineBreak)
    {
        _run.Environment["FAKE_OUT_conn"] = Connection(GeneratedConnection + lineBreak);

        var result = await _run.RunAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Outputs);
        Assert.Contains("line break", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(Generated, result.Output, StringComparison.Ordinal);
    }

    [ScriptTheory]
    [InlineData("password-on-both-streams", "no readable result")]
    [InlineData("{\"error\":{\"code\":\"operation_failed\",\"message\":\"sa/" + Generated + " refused\"}}", "operation_failed")]
    [InlineData("{\"error\":{\"code\":\"" + Generated + "\"}}", "no readable result")]
    public async Task A_failing_branch_conn_shows_only_the_stage_and_code(string output, string code)
    {
        _run.Environment["FAKE_EXIT_conn"] = "1";
        _run.Environment["FAKE_OUT_conn"] = output == "password-on-both-streams" ? Generated : output;
        _run.Environment["FAKE_ERR_conn"] = "warning: " + Generated;

        var result = await _run.RunAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Outputs);
        Assert.Contains($"::error::The 'branch conn' step failed with exit code 1: {code}.\n", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(Generated, result.Output, StringComparison.Ordinal);
    }

    [ScriptFact]
    public async Task A_shell_that_asks_for_tracing_gets_none()
    {
        _run.Environment["SHELLOPTS"] = "xtrace";

        var result = await _run.RunAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        AssertOnlyMasked(result, Generated, GeneratedConnection);
    }

    private static string Escaped(string value) => value.Replace("%", "%25", StringComparison.Ordinal);

    private static string Connection(string connectionString) => JsonSerializer.Serialize(new { ok = true, connectionString });

    private void AssertOnlyMasked(ScriptResult result, params string[] secrets)
    {
        Assert.All(secrets, secret =>
        {
            Assert.DoesNotContain(secret, result.Errors, StringComparison.Ordinal);
            Assert.All(
                result.Output.Split('\n').Where(line => line.Contains(secret, StringComparison.Ordinal)),
                line => Assert.StartsWith(Mask, line, StringComparison.Ordinal));
        });
        Assert.Equal("", _run.Read("GITHUB_STEP_SUMMARY"));
    }
}
