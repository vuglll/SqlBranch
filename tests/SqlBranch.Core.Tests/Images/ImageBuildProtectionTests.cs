using System.Text.Json;
using SqlBranch.Cli;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Tests.Configuration;

namespace SqlBranch.Core.Tests.Images;

/// <summary>The repair and check of the password file before a build runs SQL from the repository (design D3).</summary>
public sealed partial class ImageBuildTests
{
    private const string UserSql = "CREATE TABLE dbo.FromRepository";

    private sealed class TimelineWriter(List<string> timeline) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            timeline.Add("stderr: " + value);
            base.WriteLine(value);
        }
    }

    private (int Exit, string Out, string Err) BuildWithScript(TempTree tree, bool postScript)
    {
        var script = tree.File("db/001.sql", UserSql + " (Id int);\n");
        _world.Connector.QueryHandler = sql => sql.Contains("user_access_desc FROM", StringComparison.Ordinal)
            ? [["ONLINE", false, "MULTI_USER"]] : [];
        string[] source = postScript ? ["--from-bak", "shop.bak", "--post-script", script] : ["--from-scripts", Path.GetDirectoryName(script)!];
        using var stdout = new StringWriter();
        using var stderr = new TimelineWriter(_timeline);
        var exit = CliApp.CreateDefault(_world.Redactor, _world.Services()).Run(["image", "build", "shop", .. source, "--format", "json"], stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private int Repairs() => _world.Runtime.RootExecs.Count(e => e.Command[^1] == CredentialsProtection.HardenScript());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_build_with_scripts_repairs_after_the_reread_and_before_the_first_user_sql(bool postScript)
    {
        using var tree = new TempTree();
        var rootExecsBeforeUserSql = new List<string>();
        var inner = _world.Connector.ParameterizedExecuteHandler!;
        _world.Connector.ParameterizedExecuteHandler = (sql, parameters) =>
        {
            if (sql.Contains(UserSql, StringComparison.Ordinal))
            {
                rootExecsBeforeUserSql.AddRange(_world.Runtime.RootExecs.Select(e => e.Command[^1]));
            }

            inner(sql, parameters);
        };

        var run = BuildWithScript(tree, postScript);

        Assert.True(run.Exit == 0, run.Out + run.Err);
        // Every build lists the staging folder and the head files as root. A backup build also makes the folder and deletes its
        // copy as root. All of it happens before the first user SQL.
        Assert.Equal([EngineCredentials.RereadScript, CredentialsProtection.HardenScript()], rootExecsBeforeUserSql.Take(2));
        Assert.Equal(postScript ? 4 : 2, rootExecsBeforeUserSql.Count - 2);
        Assert.Equal(1, Repairs());
        Assert.InRange(IndexOf(CredentialsProtection.CheckScript()), IndexOf(CredentialsProtection.HardenScript()) + 1, IndexOf(UserSql) - 1);
        Assert.DoesNotContain("password file", run.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void A_backup_build_without_scripts_neither_repairs_nor_checks()
    {
        var (exit, _, err) = Build();

        Assert.Equal(0, exit);
        Assert.Equal(0, Repairs());
        Assert.False(Ran(CredentialsProtection.CheckScript()));
        Assert.DoesNotContain("password file", err, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_that_stays_writable_warns_before_the_first_script_and_the_build_succeeds()
    {
        using var tree = new TempTree();
        _world.Host.CredentialsProtected = false;

        var run = BuildWithScript(tree, postScript: false);

        Assert.True(run.Exit == 0, run.Out + run.Err);
        Assert.InRange(IndexOf("stderr: warning: SQL Server can still write to the engine password file in "), 0, IndexOf(UserSql) - 1);
        using var json = JsonDocument.Parse(run.Out);
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void A_symbolic_link_fails_the_build_before_any_database_or_build_folder()
    {
        using var tree = new TempTree();
        _world.Host.LinkedPath = EngineCredentials.Path;

        var run = BuildWithScript(tree, postScript: false);

        Assert.Equal(1, run.Exit);
        using var json = JsonDocument.Parse(run.Out);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("operation_failed", error.GetProperty("code").GetString());
        Assert.Contains(EngineCredentials.Path, error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.False(Ran("CREATE DATABASE"));
        Assert.False(Ran("mkdir"));
        Assert.False(Ran(UserSql));
        Assert.Equal(_world.Connector.SessionsOpened, _world.Connector.SessionsDisposed);
    }
}
