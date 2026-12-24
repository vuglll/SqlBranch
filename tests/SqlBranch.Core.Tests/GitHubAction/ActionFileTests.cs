using System.Text.RegularExpressions;

namespace SqlBranch.Core.Tests.GitHubAction;

/// <summary>What the tests read from action.yml. It is small and plain, so no YAML library is needed.</summary>
internal static partial class ActionFile
{
    public static string[] Lines() => File.ReadAllLines(Path.Combine(ActionRun.RepositoryRoot, "action.yml"));

    public static IEnumerable<string> RunLines() =>
        Lines().Select(line => RunLine().Match(line)).Where(match => match.Success).Select(match => match.Groups[1].Value);

    /// <summary>The names under a top-level key, each with its default, or an empty string.</summary>
    public static List<(string Name, string Default)> Entries(string section)
    {
        var entries = new List<(string Name, string Default)>();
        var inside = false;
        foreach (var line in Lines())
        {
            if (line.Length > 0 && line[0] != ' ')
            {
                inside = line == section + ":";
            }
            else if (inside && Name().Match(line) is { Success: true } name)
            {
                entries.Add((name.Groups[1].Value, ""));
            }
            else if (inside && Default().Match(line) is { Success: true } value)
            {
                entries[^1] = (entries[^1].Name, value.Groups[1].Value.Trim('\''));
            }
        }

        return entries;
    }

    [GeneratedRegex(@"^\s*(?:- )?run:\s*(.*)$")]
    private static partial Regex RunLine();

    [GeneratedRegex("^  ([a-z-]+):$")]
    private static partial Regex Name();

    [GeneratedRegex("^    default: (.*)$")]
    private static partial Regex Default();
}

public sealed partial class ActionFileTests
{
    [Fact]
    public void No_run_line_holds_an_expression()
    {
        var run = Assert.Single(ActionFile.RunLines());

        // A block scalar would hide the script from this check.
        Assert.Equal("bash \"$GITHUB_ACTION_PATH/action/run.sh\"", run);
        Assert.DoesNotContain("${{", run, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_inputs_and_the_pull_request_number_reach_the_script()
    {
        var mapped = ActionFile.Lines()
            .Select(line => Mapping().Match(line))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value);

        Assert.Equal(
            ActionFile.Entries("inputs").Select(input => "inputs." + input.Name).Append("github.event.pull_request.number"),
            mapped);
    }

    [Theory]
    [InlineData("inputs", "Inputs")]
    [InlineData("outputs", "Outputs")]
    public void The_documented_table_matches_action_yml(string section, string heading)
    {
        var doc = File.ReadAllText(Path.Combine(ActionRun.RepositoryRoot, "docs", "github-action.md")).ReplaceLineEndings("\n");
        var table = doc.Split($"\n## {heading}\n")[1].Split("\n## ")[0];
        var rows = table.Split('\n')
            .Where(line => line.StartsWith("| `", StringComparison.Ordinal))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Select(cells => (cells[1].Trim('`'), section == "inputs" ? cells[2].Trim('`') : ""));

        Assert.Equal(ActionFile.Entries(section), rows);
    }

    [GeneratedRegex(@"^        [A-Z_]+: \$\{\{ (\S+) \}\}$")]
    private static partial Regex Mapping();
}
