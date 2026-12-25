using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>The engine of the SQL Server 2025 run of the agent scenarios.</summary>
public sealed class Image2025EngineFixture : ImageEngineFixture
{
    protected override EngineWorld NewWorld()
    {
        var world = new EngineWorld("4GB");
        world.Environment["SQLBRANCH_ENGINE_IMAGE"] = "mcr.microsoft.com/mssql/server:2025-latest";
        return world;
    }
}

[Trait("Category", "Integration")]
public sealed class AgentPermissionIntegrationTests(ImageEngineFixture fixture, ITestOutputHelper output)
    : AgentPermissionScenarios(fixture, output), IClassFixture<ImageEngineFixture>;

[Trait("Category", "Integration")]
public sealed class AgentPermission2025IntegrationTests(Image2025EngineFixture fixture, ITestOutputHelper output)
    : AgentPermissionScenarios(fixture, output), IClassFixture<Image2025EngineFixture>;

/// <summary>
/// Task 1.1 of add-mcp-server: the setup of a new agent branch (<see cref="AgentBranchSetup"/>) and the removal of its
/// database (<see cref="AgentDatabaseRemover"/>) on real branches. Every branch and login a scenario makes is removed again.
/// </summary>
public abstract partial class AgentPermissionScenarios(ImageEngineFixture fixture, ITestOutputHelper output)
{
    /// <summary>An agent branch: its database, its login and that login's password, and the user in the database.</summary>
    private sealed record AgentBranch(string Name, string Login, string Password)
    {
        public string User { get; set; } = string.Empty;

        /// <summary>The files of the detached branch, in the order of their file IDs: the primary first.</summary>
        public ImageManifest Manifest { get; set; } = null!;

        public string[] Paths => [.. Manifest.Files.Select(f => $"{BranchPaths.Data(Name)}/{f.FileName}")];
    }

    private BranchKit Kit => new(fixture, output);

    private EngineWorld World => fixture.World!;

    private async Task<IEngineSession> SaAsync() =>
        await new SqlClientEngineConnector().ConnectAsync(World.Endpoint, World.Password, CancellationToken.None);

    private string ConnectionString(AgentBranch agent, string database) => new SqlConnectionStringBuilder
    {
        DataSource = $"127.0.0.1,{World.Port.ToString(CultureInfo.InvariantCulture)}",
        InitialCatalog = database,
        UserID = agent.Login,
        Password = agent.Password,
        TrustServerCertificate = true,
        Pooling = false,
    }.ConnectionString;

    /// <summary>Builds image <paramref name="image"/> from a backup of a database that <paramref name="setup"/> was run in.</summary>
    private async Task EnsureImageAsync(string image, params string[] setup)
    {
        if ((await Kit.InPoolAsync($"ls /pool/images/{image} 2>/dev/null")).Length > 0)
        {
            return;
        }

        var source = "src_" + image;
        await fixture.SqlAsync($"CREATE DATABASE [{source}]");
        foreach (var statement in setup)
        {
            await fixture.SqlAsync($"EXEC [{source}].sys.sp_executesql N'{statement.Replace("'", "''", StringComparison.Ordinal)}'");
        }

        await fixture.SqlAsync($"BACKUP DATABASE [{source}] TO DISK = N'/tmp/{source}.bak' WITH INIT");
        var bak = await fixture.TakeFromEngineAsync(source + ".bak");
        await fixture.SqlAsync($"DROP DATABASE [{source}]");
        var built = World.RunCli("image", "build", image, "--from-bak", bak, "--format", "json");
        Assert.True(built.Exit == 0, built.Out + built.Err);
    }

    /// <summary>A real branch made by <c>branch create</c> and detached again: its files, and a login to be.</summary>
    private async Task<(AgentBranch Agent, string Files)> DetachedBranchAsync(string name, string image)
    {
        await Kit.CreateAsync(name, image);
        await using var sa = await SaAsync();
        var files = await sa.QueryAsync($"SELECT name, physical_name, type_desc FROM sys.master_files WHERE database_id = DB_ID(N'{name}') ORDER BY file_id", CancellationToken.None);
        await fixture.SqlAsync($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE", $"EXEC sys.sp_detach_db N'{name}'");
        var manifest = new ImageManifest(
            ImageManifest.CurrentFormat, image, name, string.Empty,
            [.. files.Select(f => new ImageFile((string)f[0]!, Path.GetFileName((string)f[1]!), (string)f[2]! == "LOG" ? "log" : "data", 0))],
            string.Empty, string.Empty, 0, false, DateTimeOffset.UnixEpoch, null, null, new Dictionary<string, string>());
        return (new AgentBranch(name, AgentAccess.LoginName(name), PasswordGenerator.Generate()) { Manifest = manifest },
            string.Join(", ", files.Select(f => $"(FILENAME = N'{(string)f[1]!}')")));
    }

    private Task<ContainerResult> ScriptAsync(string script, CancellationToken cancellationToken) =>
        World.Runtime.ExecAsync(World.EngineName, ["sh", "-c", script], cancellationToken);

    private AgentBranchSetup Setup(
        Func<string, IEngineSession, CancellationToken, Task>? afterStep = null,
        Func<IReadOnlyList<string>, IReadOnlyList<string>>? rewrite = null,
        Func<string, CancellationToken, Task<ContainerResult>>? script = null) =>
        new(new SqlClientEngineConnector(), World.Endpoint, World.Password, script ?? ScriptAsync) { AfterStep = afterStep, RewriteAccess = rewrite };

    private async Task RunSetupAsync(AgentBranchSetup setup, AgentBranch agent) =>
        agent.User = await setup.RunAsync(agent.Name, agent.Manifest, async cancellationToken =>
        {
            await using var sa = await SaAsync();
            await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(agent.Login, agent.Password, AgentAccess.NewSid(), agent.Name), cancellationToken);
            return agent.Login;
        }, new RemovalDeadline(TimeProvider.System, RemovalDeadline.Default), CancellationToken.None);

    private async Task<AgentBranch> CreateAgentAsync(string name, string image)
    {
        var (agent, _) = await DetachedBranchAsync(name, image);
        await RunSetupAsync(Setup(), agent);
        return agent;
    }

    private async Task RemoveAsync(string name)
    {
        var login = AgentAccess.LoginName(name);
        await fixture.SqlAsync(
            $"DECLARE @kill nvarchar(max) = N''; SELECT @kill += N'KILL ' + CONVERT(nvarchar(10), session_id) + N';' FROM sys.dm_exec_sessions WHERE original_login_name = N'{login}'; EXEC (@kill);");
        await Kit.DropBranchAsync(name);
        await fixture.SqlAsync($"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]");
    }

    /// <summary>One try of <paramref name="agent"/> to enter <paramref name="database"/> with <c>USE</c>: null, or the error number.</summary>
    private async Task<int?> TryEnterAsync(AgentBranch agent, string database)
    {
        await using var connection = new SqlConnection(ConnectionString(agent, "master"));
        await connection.OpenAsync();
        try
        {
            await BranchKit.ExecuteAsync(connection, $"USE [{database}]");
            return null;
        }
        catch (SqlException ex)
        {
            return ex.Number;
        }
    }
}
