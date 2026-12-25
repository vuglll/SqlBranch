using System.Text.Json;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using Xunit.Abstractions;

namespace SqlBranch.IntegrationTests;

/// <summary>
/// The scenarios "Owner and rights after init", "Normal work after init" and "Init repairs a pool made by 0.2.2", on a pool
/// that enforces ownership, and the warning on one that does not.
/// </summary>
internal static class CredentialsProtectionScenarios
{
    private const string File = "/pool/engine/credentials.json";

    public static async Task OwnerRightsAndNormalWorkAsync(bool copy, ITestOutputHelper output)
    {
        await using var pool = await OwnershipPool.CreateAsync(copy);
        var world = pool.World;
        var init = Run(world, output, "init");
        Assert.DoesNotContain("engine password file", init.Err, StringComparison.Ordinal);
        Assert.Equal(copy ? "copy" : "thin", Json(world, output, "status").GetProperty("pool").GetProperty("cloneMode").GetString());

        await AssertProtectedAsync(world);

        // As SQL Server's user: nothing can change or move the file, and it can still create its own entries.
        foreach (var refused in new[]
        {
            $"(: >> {File})", $"rm -f {File}", $"mv {File} /pool/engine/moved.json", "mv /pool/engine /pool/moved",
        })
        {
            var result = await ExecAsync(world, refused);
            Assert.False(result.Succeeded, $"SQL Server's user could run: {refused}");
        }

        var own = await ExecAsync(world, "mkdir /pool/it-own && touch /pool/engine/it-own && rmdir /pool/it-own && rm /pool/engine/it-own");
        Assert.True(own.Succeeded, own.StdErr);

        var scripts = Directory.CreateTempSubdirectory("sqlbranch-it-db-");
        try
        {
            System.IO.File.WriteAllText(Path.Combine(scripts.FullName, "001.sql"), "CREATE TABLE dbo.Item (Id int NOT NULL);\nGO\nINSERT dbo.Item VALUES (1);\n");
            Json(world, output, "engine", "stop");
            Json(world, output, "engine", "start");
            Json(world, output, "image", "build", "shopdev", "--from-scripts", scripts.FullName);
            Json(world, output, "branch", "create", "dev1", "--from", "shopdev");
            Json(world, output, "branch", "reset", "dev1");
        }
        finally
        {
            scripts.Delete(recursive: true);
        }

        await AssertProtectedAsync(world);
    }

    public static async Task InitRepairsAsync(bool copy, ITestOutputHelper output)
    {
        await using var pool = await OwnershipPool.CreateAsync(copy, keepFormat1: true);
        var world = pool.World;
        Run(world, output, "init");
        var startedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        foreach (var state in new[] { null, UpgradeRecord.Done, UpgradeRecord.Running })
        {
            if (state is not null)
            {
                await EngineCredentials.WriteFileAsync(world.Runtime, EngineWorld.EngineImage, pool.Location,
                    CredentialsFile.Format2(world.Password, new UpgradeRecord(startedAt, state)), CancellationToken.None);
            }

            // The owners and modes 0.2.2 leaves: everything belongs to the engine's user.
            var old = await world.Runtime.ExecAsRootAsync(world.EngineName,
                ["sh", "-c", $"chown -R 10001:0 /pool && chmod 755 /pool /pool/engine && chmod 600 {File}"], CancellationToken.None);
            Assert.True(old.Succeeded, old.StdErr);
            Assert.True((await ExecAsync(world, $"(: >> {File})")).Succeeded);
            var hash = await HashAsync(world);

            for (var run = 0; run < 2; run++)
            {
                var init = Run(world, output, "init");
                Assert.DoesNotContain("engine password file", init.Err, StringComparison.Ordinal);
                await AssertProtectedAsync(world);
                Assert.Equal(hash, await HashAsync(world));
            }
        }
    }

    private static async Task AssertProtectedAsync(EngineWorld world)
    {
        var stat = await world.Runtime.ExecAsRootAsync(world.EngineName,
            ["sh", "-c", $"stat -c '%a %u:%g' /pool /pool/engine {File}"], CancellationToken.None);
        Assert.Equal("1775 0:10001\n1775 0:10001\n600 0:0", stat.StdOut.Trim());
    }

    private static async Task<string> HashAsync(EngineWorld world)
    {
        var result = await world.Runtime.ExecAsRootAsync(world.EngineName, ["sh", "-c", $"sha256sum {File}"], CancellationToken.None);
        Assert.True(result.Succeeded, result.StdErr);
        return result.StdOut;
    }

    private static Task<ContainerResult> ExecAsync(EngineWorld world, string script) =>
        world.Runtime.ExecAsync(world.EngineName, ["sh", "-c", script], CancellationToken.None);

    internal static (int Exit, string Out, string Err, TimeSpan Elapsed) Run(EngineWorld world, ITestOutputHelper output, params string[] args)
    {
        var run = world.RunCli([.. args, "--format", "json"]);
        output.WriteLine(run.Out + run.Err);
        Assert.True(run.Exit == 0, run.Out + run.Err);
        return run;
    }

    private static JsonElement Json(EngineWorld world, ITestOutputHelper output, params string[] args) =>
        JsonDocument.Parse(Run(world, output, args).Out).RootElement.Clone();
}

[Trait("Category", "Integration")]
public sealed class CredentialsProtectionThinIntegrationTests(ITestOutputHelper output)
{
    [IntegrationThinFact]
    public async Task After_init_only_root_can_change_the_password_file_and_every_command_works_in_a_thin_pool()
    {
        SkipTestException.UnlessManagedRequested();
        await CredentialsProtectionScenarios.OwnerRightsAndNormalWorkAsync(copy: false, output);
    }

    [IntegrationThinFact]
    public async Task Init_repairs_a_thin_pool_with_the_owners_of_0_2_2()
    {
        SkipTestException.UnlessManagedRequested();
        await CredentialsProtectionScenarios.InitRepairsAsync(copy: false, output);
    }
}

[Trait("Category", "Integration")]
public sealed class CredentialsProtectionCopyIntegrationTests(ITestOutputHelper output)
{
    [IntegrationFact]
    public async Task After_init_only_root_can_change_the_password_file_and_every_command_works_in_a_copy_pool() =>
        await CredentialsProtectionScenarios.OwnerRightsAndNormalWorkAsync(copy: true, output);

    [IntegrationFact]
    public async Task Init_repairs_a_copy_pool_with_the_owners_of_0_2_2() =>
        await CredentialsProtectionScenarios.InitRepairsAsync(copy: true, output);

    [IntegrationThinFact] // For its self-skipping only.
    public async Task Init_on_a_folder_shared_into_Docker_Desktop_warns_and_succeeds()
    {
        if (!await OwnershipPool.IsDockerDesktopAsync())
        {
            throw new SkipTestException("Only Docker Desktop shares a folder of the client into its VM; elsewhere the folder enforces ownership.");
        }

        await using var world = new EngineWorld(plain: true);
        for (var i = 0; i < 2; i++)
        {
            var init = CredentialsProtectionScenarios.Run(world, output, "init");
            Assert.Contains("warning: SQL Server can still write to the engine password file in ", init.Err, StringComparison.Ordinal);
            Assert.Contains("poolBackend: loop-xfs", init.Err, StringComparison.Ordinal);
            Assert.True(JsonDocument.Parse(init.Out).RootElement.GetProperty("ok").GetBoolean());
        }
    }
}
