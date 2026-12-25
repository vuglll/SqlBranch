using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;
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
/// Tasks 1.1 and 1.2 of add-mcp-server: the limits of an agent's login on real branches, with the statements of
/// <see cref="AgentAccess"/> that the product will run. Every branch and login a scenario makes is removed again.
/// </summary>
public abstract partial class AgentPermissionScenarios(ImageEngineFixture fixture, ITestOutputHelper output)
{
    /// <summary>An agent branch: its database, its login and that login's password, and the user in the database.</summary>
    private sealed record AgentBranch(string Name, string Login, string Password)
    {
        public string User { get; set; } = string.Empty;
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

    /// <summary>
    /// A real branch, detached and attached again closed, with a new login for it. The database stays restricted: the
    /// caller runs the access setup and opens it.
    /// </summary>
    /// <summary>A real branch made by <c>branch create</c> and detached again: the list of its files, and a login to be.</summary>
    private async Task<(AgentBranch Agent, string Files)> DetachedBranchAsync(string name, string image)
    {
        await Kit.CreateAsync(name, image);
        await using var sa = await SaAsync();
        var files = await sa.QueryAsync($"SELECT physical_name FROM sys.master_files WHERE database_id = DB_ID(N'{name}') ORDER BY file_id", CancellationToken.None);
        await fixture.SqlAsync($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE", $"EXEC sys.sp_detach_db N'{name}'");
        return (new AgentBranch(name, AgentAccess.LoginName(name), PasswordGenerator.Generate()),
            string.Join(", ", files.Select(f => $"(FILENAME = N'{(string)f[0]!}')")));
    }

    private async Task<AgentBranch> AttachClosedAsync(string name, string image, Action? beforeAttach = null)
    {
        var (agent, files) = await DetachedBranchAsync(name, image);
        beforeAttach?.Invoke();
        await using var sa = await SaAsync();
        await sa.ExecuteAsync(AgentAccess.AttachStatement(name, files), CancellationToken.None);
        return agent;
    }

    private async Task SetUpAccessAsync(AgentBranch agent)
    {
        await using var sa = await SaAsync();
        await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(agent.Login, agent.Password, AgentAccess.NewSid(), agent.Name), CancellationToken.None);
        agent.User = await AgentAccess.GrantAsync(sa, agent.Name, agent.Login, CancellationToken.None);
    }

    private async Task<AgentBranch> CreateAgentAsync(string name, string image)
    {
        var (agent, files) = await DetachedBranchAsync(name, image);
        await using var sa = await SaAsync();
        var setup = await LockedSetup.AttachAsync(sa, agent, files);
        Assert.Empty(await setup.UnexpectedOwnersAsync());
        await setup.GrantAsync();
        await setup.OpenAsync();
        Assert.True(await AgentAccess.HasAccessAsync(sa, name, agent.Login, CancellationToken.None));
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

    /// <summary>The control for the next test: without the membership the same attempt is refused until the database is opened.</summary>
    [IntegrationFact]
    public async Task Another_agent_cannot_enter_a_closed_database_that_grants_connect_to_guest_until_it_is_opened()
    {
        await EnsureImageAsync("openguest", "GRANT CONNECT TO guest", "GRANT ALTER TO guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var opening = false;
            var stop = false;
            var refused = new List<int>();
            var early = 0;
            var tries = Task.CompletedTask;
            async Task KeepTryingAsync()
            {
                while (!Volatile.Read(ref stop))
                {
                    var number = await TryEnterAsync(other, "agent-target");
                    if (number is { } error)
                    {
                        refused.Add(error);
                    }
                    else if (!Volatile.Read(ref opening))
                    {
                        early++;
                    }
                }
            }
            try
            {
                // The tries start when the branch of 'branch create' is detached, so every success is against the closed attach.
                var target = await AttachClosedAsync("agent-target", "openguest", () => tries = Task.Run(KeepTryingAsync));
                await Task.Delay(1000);
                await SetUpAccessAsync(target);
                await Task.Delay(1000);
                Volatile.Write(ref opening, true);
                await using var sa = await SaAsync();
                await sa.ExecuteAsync(AgentAccess.OpenStatement(target.Name), CancellationToken.None);
            }
            finally
            {
                Volatile.Write(ref stop, true);
                await tries;
            }

            output.WriteLine("refusals: " + string.Join(", ", refused.GroupBy(n => n).Select(g => $"{g.Key} x {g.Count()}")));
            Assert.Equal(0, early);
            // 923 is "restricted mode": the attempts did happen while the database was attached and closed.
            Assert.Contains(923, refused);
            Assert.Null(await TryEnterAsync(other, "agent-target"));
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }

    [IntegrationFact]
    public async Task Another_agent_cannot_enter_a_closed_database_of_an_image_that_has_guest_in_db_owner()
    {
        await EnsureImageAsync("guestowner", "ALTER ROLE db_owner ADD MEMBER guest");
        await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
        try
        {
            var other = await CreateAgentAsync("agent-other", "plain");
            var target = await AttachClosedAsync("agent-target", "guestowner");
            await using var sa = await SaAsync();
            output.WriteLine("user_access: " + await sa.ScalarAsync($"SELECT user_access_desc FROM sys.databases WHERE name = N'{target.Name}'", CancellationToken.None));

            var number = await TryEnterAsync(other, target.Name);
            output.WriteLine(number is null ? "the other agent entered the closed database" : $"refused with {number}");
            if (number is null)
            {
                await using var intruder = new SqlConnection(ConnectionString(other, "master"));
                await intruder.OpenAsync();
                await BranchKit.ExecuteAsync(intruder, $"USE [{target.Name}]");
                output.WriteLine("member of db_owner there: " + await BranchKit.CountAsync(intruder, "SELECT IS_MEMBER('db_owner')"));
                await BranchKit.ExecuteAsync(intruder, "CREATE TRIGGER planted ON DATABASE FOR CREATE_USER AS PRINT IS_SRVROLEMEMBER('sysadmin')");
                output.WriteLine("and it created a database trigger that the access setup would fire as sa");
            }

            Assert.True(number is not null, "Another agent's login entered the new database before its access setup (guest is a member of db_owner).");
        }
        finally
        {
            await RemoveAsync("agent-target");
            await RemoveAsync("agent-other");
        }
    }
}
