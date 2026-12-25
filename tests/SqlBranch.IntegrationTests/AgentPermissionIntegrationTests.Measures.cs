using System.Diagnostics;
using System.Globalization;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The engine of the copy-mode run of the agent scenarios: <c>auto</c> gives up on a managed pool of 16 MB, which is too
/// small for XFS, and on Docker Desktop falls back to a Docker volume.
/// </summary>
public sealed class VolumeImageEngineFixture : ImageEngineFixture
{
    protected override EngineWorld NewWorld()
    {
        var world = new EngineWorld("16MB", plain: false);
        world.Environment["SQLBRANCH_POOL_BACKEND"] = "auto";
        return world;
    }
}

[Trait("Category", "Integration")]
public sealed class AgentPermissionVolumeIntegrationTests(VolumeImageEngineFixture fixture, ITestOutputHelper output)
    : AgentPermissionScenarios(fixture, output), IClassFixture<VolumeImageEngineFixture>;

/// <summary>Task 1.2 of add-mcp-server: what the gates did not run.</summary>
public abstract partial class AgentPermissionScenarios
{
    [IntegrationTheory]
    [InlineData("attach", true)]
    [InlineData("take", true)]
    [InlineData("check", false)]
    [InlineData("writable", true)]
    [InlineData("options", false)]
    [InlineData("access", false)]
    [InlineData("open", false)]
    public async Task A_process_killed_after_a_step_leaves_nothing_after_the_cleanup(string step, bool restart)
    {
        Assert.Contains(step, AgentBranchSetup.StepNames);
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var scratch = Directory.CreateTempSubdirectory("sqlbranch-it-agent-setup-");
        try
        {
            var (agent, _) = await DetachedBranchAsync(Target, "plain");
            var manifest = Path.Combine(scratch.FullName, "manifest.json");
            var ready = Path.Combine(scratch.FullName, "ready");
            await File.WriteAllTextAsync(manifest, agent.Manifest.ToJson());
            using var client = World.StartCli("agent-setup", Target, manifest, step, ready);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            while (!File.Exists(ready))
            {
                if (client.HasExited)
                {
                    var early = await client.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Fail($"The setup exited before step '{step}'. " + World.Redactor.Redact(early.Out + early.Err));
                }

                await Task.Delay(50, deadline.Token);
            }

            client.KillClientOnly();
            var killed = await client.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotEqual(0, killed.Exit);
            if (restart)
            {
                var stopped = World.RunCli("engine", "stop");
                Assert.True(stopped.Exit == 0, stopped.Out + stopped.Err);
                var started = World.RunCli("engine", "start");
                Assert.True(started.Exit == 0, started.Out + started.Err);
            }

            await using (var sa = await SaAsync())
            {
                output.WriteLine($"{step}: {await StateAsync(sa, Target)}");
            }

            await RemoveDatabaseAsync(agent);
            await RemoveAsync(Target);

            Assert.Equal(0, await DatabasesAsync(Target));
            Assert.Equal(string.Empty, await Kit.InPoolAsync($"ls -d /pool/branches/{Target} 2>/dev/null"));
            await using var after = await SaAsync();
            Assert.Null(await after.ScalarAsync($"SELECT SUSER_ID(N'{agent.Login}')", CancellationToken.None) as int?);
        }
        finally
        {
            scratch.Delete(recursive: true);
            await RemoveAsync(Target);
        }
    }

    [IntegrationFact]
    public async Task An_image_without_a_log_is_refused_before_the_attach()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var (agent, _) = await DetachedBranchAsync(Target, "plain");
            agent.Manifest = agent.Manifest with { Files = [.. agent.Manifest.Files.Where(f => f.Type != "log")] };

            await RefusedAsync(Setup(), agent, AgentRefusalCause.ImageFiles);
        }
        finally
        {
            await RemoveAsync(Target);
        }
    }

    /// <summary>
    /// The files carry the option <c>READ_ONLY</c>, as those of an image of a read-only database may. <c>image build</c>
    /// does not keep the option today, so the test sets it on the branch before the setup.
    /// </summary>
    [IntegrationFact]
    public async Task Files_with_the_option_read_only_give_a_writable_agent_branch_and_the_image_is_unchanged()
    {
        const string Checksum = "cd /pool/images/plain && find . -type f | sort | xargs sha256sum";
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var before = await Kit.InPoolAsync(Checksum);
        try
        {
            var (agent, files) = await DetachedBranchAsync(Target, "plain");
            await fixture.SqlAsync(
                $"CREATE DATABASE [{Target}] ON {files} FOR ATTACH",
                $"ALTER DATABASE [{Target}] SET READ_ONLY WITH ROLLBACK IMMEDIATE",
                $"EXEC sys.sp_detach_db N'{Target}'");

            await RunSetupAsync(Setup(), agent);

            await using var connection = await LoginAsync(agent);
            Assert.Equal("done", await AttemptAsync(connection, $"USE [{Target}]; CREATE TABLE dbo.Added (Id int)"));
            Assert.Equal(before, await Kit.InPoolAsync(Checksum));
        }
        finally
        {
            await RemoveAsync(Target);
        }
    }

    [IntegrationFact]
    public async Task An_image_from_a_backup_of_a_read_only_database_gives_a_writable_agent_branch_and_is_unchanged()
    {
        const string Checksum = "cd /pool/images/frozen && find . -type f | sort | xargs sha256sum";
        await EnsureImageAsync("frozen", "CREATE TABLE dbo.Item (Id int NOT NULL)", "ALTER DATABASE CURRENT SET READ_ONLY");
        var before = await Kit.InPoolAsync(Checksum);
        try
        {
            var agent = await CreateAgentAsync(Target, "frozen");

            await using var connection = await LoginAsync(agent);
            Assert.Equal("done", await AttemptAsync(connection, $"USE [{Target}]; CREATE TABLE dbo.Added (Id int)"));
            Assert.Equal(before, await Kit.InPoolAsync(Checksum));
        }
        finally
        {
            await RemoveAsync(Target);
        }
    }

    /// <summary>
    /// The logins of a clean engine that the check for added logins (design D3) would have to allow: none is left over
    /// after the members of <c>sysadmin</c>, the logins that cannot connect and the two disabled policy logins.
    /// </summary>
    [IntegrationFact]
    public async Task No_login_of_a_clean_engine_counts_as_added()
    {
        await using var sa = await SaAsync();

        var left = await RowsAsync(sa,
            "SELECT p.name, p.type_desc, p.is_disabled FROM sys.server_principals AS p " +
            "WHERE p.type IN ('S', 'U', 'G', 'E', 'X', 'C', 'K') AND IS_SRVROLEMEMBER('sysadmin', p.name) = 0 " +
            "AND NOT (p.name IN (N'##MS_PolicyEventProcessingLogin##', N'##MS_PolicyTsqlExecutionLogin##') AND p.type = 'S' AND p.is_disabled = 1) " +
            "AND p.name NOT LIKE N'sqlbranch[_]mcp[_]%'");

        output.WriteLine(string.Join('\n', await RowsAsync(sa,
            "SELECT name, type_desc, is_disabled, IS_SRVROLEMEMBER('sysadmin', name) FROM sys.server_principals WHERE type <> 'R' ORDER BY name")));
        Assert.Empty(left);
    }

    [IntegrationFact]
    public async Task The_time_the_setup_adds_is_recorded()
    {
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        var times = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            try
            {
                var (agent, _) = await DetachedBranchAsync(Target, "plain");
                var watch = Stopwatch.StartNew();
                await RunSetupAsync(Setup(), agent);
                times.Add(watch.ElapsedMilliseconds);
            }
            finally
            {
                await RemoveAsync(Target);
            }
        }

        output.WriteLine($"setup ms: {string.Join(", ", times.Select(t => t.ToString(CultureInfo.InvariantCulture)))}");
    }
}

/// <summary>Task 1.2: the two pools and engines that refuse, each with its own engine, one after the other.</summary>
[Trait("Category", "Integration")]
public sealed class AgentRefusedEngineIntegrationTests(ITestOutputHelper output)
{
    [IntegrationFact]
    public async Task A_folder_shared_from_macOS_fails_the_mode_probe()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        await using var world = new EngineWorld(plain: true);
        var init = world.RunCli("init");
        Assert.True(init.Exit == 0, init.Out + init.Err);

        var probe = await world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", "mkdir -p /pool/branches && " + AgentBranchSetup.ModeProbeScript("/pool/branches")], CancellationToken.None);

        output.WriteLine(probe.StdOut + probe.StdErr);
        Assert.Contains("SQLBRANCH_MODES=ignored", probe.StdOut, StringComparison.Ordinal);
        var failure = Assert.Throws<SqlBranch.Core.SqlBranchException>(() => AgentBranchSetup.RequireModesHonoured(probe));
        Assert.Equal(AgentRefusalCause.PoolIgnoresModes, failure.Refusal!.Cause);
    }

    [IntegrationFact]
    public async Task Files_of_SQL_Server_2022_are_refused_on_2025()
    {
        const string Name = "agent-older";
        var folder = Directory.CreateTempSubdirectory("sqlbranch-it-older-").FullName;
        try
        {
            await using (var older = new EngineWorld())
            {
                await SqlAsync(older, older.RunCli("init"),
                    "CREATE DATABASE Older ON (NAME = Older, FILENAME = N'/var/opt/mssql/data/older.mdf') " +
                    "LOG ON (NAME = Older_log, FILENAME = N'/var/opt/mssql/data/older.ldf')",
                    "EXEC sys.sp_detach_db N'Older'");
                foreach (var file in new[] { "older.mdf", "older.ldf" })
                {
                    await DockerAsync("cp", $"{older.EngineName}:/var/opt/mssql/data/{file}", Path.Combine(folder, file));
                }
            }

            await using var newer = new EngineWorld();
            newer.Environment["SQLBRANCH_ENGINE_IMAGE"] = "mcr.microsoft.com/mssql/server:2025-latest";
            await SqlAsync(newer, newer.RunCli("init"));
            var data = BranchPaths.Data(Name);
            foreach (var file in new[] { "older.mdf", "older.ldf" })
            {
                await DockerAsync("cp", Path.Combine(folder, file), $"{newer.EngineName}:/tmp/{file}");
            }

            // Copied again by the engine's user, which then owns them and may set their mode.
            await DockerAsync("exec", "-u", "0", newer.EngineName, "chmod", "644", "/tmp/older.mdf", "/tmp/older.ldf");
            await DockerAsync("exec", newer.EngineName, "sh", "-c", $"mkdir -p {data} && cp /tmp/older.mdf /tmp/older.ldf {data}/ && chmod 640 {data}/older.*");
            var manifest = new ImageManifest(ImageManifest.CurrentFormat, "older", "Older", string.Empty,
                [new ImageFile("Older", "older.mdf", "data", 0), new ImageFile("Older_log", "older.ldf", "log", 0)],
                string.Empty, string.Empty, 0, false, DateTimeOffset.UnixEpoch, null, null, new Dictionary<string, string>());
            var setup = new AgentBranchSetup(new SqlClientEngineConnector(), newer.Endpoint, newer.Password,
                (script, token) => newer.Runtime.ExecAsync(newer.EngineName, ["sh", "-c", script], token));

            var failure = await Assert.ThrowsAsync<SqlBranch.Core.SqlBranchException>(() => setup.RunAsync(Name, manifest,
                _ => Task.FromResult("unused"), new RemovalDeadline(TimeProvider.System, RemovalDeadline.Default), CancellationToken.None));

            output.WriteLine(failure.Message);
            Assert.Equal(AgentRefusalCause.ImageFiles, failure.Refusal!.Cause);
            await using var sa = await new SqlClientEngineConnector().ConnectAsync(newer.Endpoint, newer.Password, CancellationToken.None);
            Assert.Equal(0, Convert.ToInt32(await sa.ScalarAsync($"SELECT COUNT(*) FROM sys.databases WHERE name = N'{Name}'", CancellationToken.None), CultureInfo.InvariantCulture));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task SqlAsync(EngineWorld world, (int Exit, string Out, string Err, TimeSpan Elapsed) init, params string[] statements)
    {
        Assert.True(init.Exit == 0, init.Out + init.Err);
        await using var sa = await new SqlClientEngineConnector().ConnectAsync(world.Endpoint, world.Password, CancellationToken.None);
        foreach (var statement in statements)
        {
            await sa.ExecuteAsync(statement, CancellationToken.None);
        }
    }

    private static async Task DockerAsync(params string[] args)
    {
        var done = await EngineWorld.DockerAsync(args);
        Assert.True(done.ExitCode == 0, done.StdErr);
    }
}
