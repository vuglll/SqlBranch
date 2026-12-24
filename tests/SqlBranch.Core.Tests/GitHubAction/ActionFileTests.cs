using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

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

    [Theory]
    [InlineData("docs/github-action.md")]
    [InlineData("README.md")]
    public void Workflow_examples_parse_and_use_only_declared_inputs(string file)
    {
        var doc = File.ReadAllText(Path.Combine(ActionRun.RepositoryRoot, file)).ReplaceLineEndings("\n");
        var declared = ActionFile.Entries("inputs").Select(input => input.Name).ToHashSet(StringComparer.Ordinal);
        var deserializer = new DeserializerBuilder().Build();
        var calls = 0;

        foreach (var block in YamlBlock().Matches(doc).Select(match => match.Groups[1].Value))
        {
            foreach (var step in Steps(deserializer.Deserialize<object>(block)))
            {
                if (step.TryGetValue("uses", out var uses) && uses.ToString()!.StartsWith("vuglll/SqlBranch@", StringComparison.Ordinal))
                {
                    calls++;
                    var inputs = Assert.IsAssignableFrom<IDictionary<object, object>>(step["with"]);
                    Assert.All(inputs.Keys, key => Assert.Contains((string)key, declared));
                }
            }
        }

        // The README gets its example with the release.
        Assert.True(calls > 0 || file == "README.md", $"{file} shows no call of the action.");
    }

    // A step is any mapping with 'uses', in a whole workflow or in a list of steps.
    private static IEnumerable<IDictionary<object, object>> Steps(object? node)
    {
        if (node is IDictionary<object, object> map)
        {
            var steps = map.Keys.Any(key => (string)key == "uses") ? [map] : Array.Empty<IDictionary<object, object>>();
            return steps.Concat(map.Values.SelectMany(Steps));
        }

        return node is IList<object> list ? list.SelectMany(Steps) : [];
    }

    [GeneratedRegex("^```ya?ml\n(.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex YamlBlock();

    [GeneratedRegex(@"^        [A-Z_]+: \$\{\{ (\S+) \}\}$")]
    private static partial Regex Mapping();
}
