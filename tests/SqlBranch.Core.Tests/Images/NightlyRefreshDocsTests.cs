using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace SqlBranch.Core.Tests.Images;

public sealed class NightlyRefreshDocsTests
{
    private const string Sentinel = "nightly-refresh-sentinel-secret";

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Nightly_job_stops_on_masking_failure_and_exports_only_after_a_successful_build()
    {
        var body = ReadJobBody();
        var directory = Directory.CreateTempSubdirectory("sqlbranch-nightly-");
        try
        {
            var stub = Path.Combine(directory.FullName, "sqlbranch");
            await File.WriteAllTextAsync(stub, """
                #!/bin/sh
                set -eu
                {
                    printf '%s\t' "$@"
                    printf '\n'
                } >> "$ARGV_LOG"
                if [ "${1-}" = image ] && [ "${2-}" = build ]; then
                    exit "$BUILD_EXIT_CODE"
                fi
                exit 0
                """.ReplaceLineEndings("\n"));
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "nightly-refresh.sh"), body);

            var (failedExit, failedCalls) = await RunJobAsync(directory.FullName, 1);
            Assert.NotEqual(0, failedExit);
            Assert.Equal(["image build"], failedCalls);

            var (successfulExit, successfulCalls) = await RunJobAsync(directory.FullName, 0);
            Assert.Equal(0, successfulExit);
            Assert.Equal(["image build", "image export"], successfulCalls);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string ReadJobBody()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SqlBranch.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var lines = File.ReadAllLines(Path.Combine(root.FullName, "docs", "images.md"));
        var heading = Array.FindIndex(lines, line => line.TrimEnd() == "## Nightly image refresh");
        Assert.True(heading >= 0, "docs/images.md is missing the 'Nightly image refresh' section.");
        var section = lines.Skip(heading + 1)
            .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))
            .ToArray();
        var producer = Array.FindIndex(section, line => line.TrimEnd() == "### Producer setup and job");
        Assert.True(producer >= 0, "The 'Nightly image refresh' section is missing 'Producer setup and job'.");
        var producerLines = section.Skip(producer + 1)
            .TakeWhile(line => !line.StartsWith("### ", StringComparison.Ordinal))
            .ToArray();
        var opening = Array.FindIndex(producerLines, line => line.TrimEnd() == "```bash");
        Assert.True(opening >= 0, "The 'Producer setup and job' section is missing its bash job body.");
        var closing = Array.FindIndex(producerLines, opening + 1, line => line.TrimEnd() == "```");
        Assert.True(closing > opening, "The nightly job's bash fence is missing its closing fence.");
        return string.Join('\n', producerLines[(opening + 1)..closing]) + '\n';
    }

    private static async Task<(int ExitCode, string[] Commands)> RunJobAsync(string directory, int buildExitCode)
    {
        var code = buildExitCode.ToString(CultureInfo.InvariantCulture);
        var log = Path.Combine(directory, $"argv-{code}.log");
        await File.WriteAllTextAsync(log, string.Empty);
        var start = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            ArgumentList = { "./nightly-refresh.sh" },
        };
        start.Environment.Clear();
        start.Environment["PATH"] = directory;
        start.Environment["SQLBRANCH_AZURE_SAS_TOKEN"] = Sentinel;
        start.Environment["ARGV_LOG"] = log;
        start.Environment["BUILD_EXIT_CODE"] = code;
        using var process = Process.Start(start);
        Assert.NotNull(process);
        await process.WaitForExitAsync();

        var argv = await File.ReadAllLinesAsync(log);
        Assert.False(argv.Any(line => line.Contains(Sentinel, StringComparison.Ordinal)),
            "The nightly job passed the credential sentinel in an argument.");
        var commands = argv.Select(line => string.Join(' ', line.Split('\t', 3).Take(2))).ToArray();
        return (process.ExitCode, commands);
    }
}
