using Microsoft.Data.SqlClient;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Engine;

namespace SqlBranch.IntegrationTests;

/// <summary>Task 1.1 and the rest of 1.2: what an agent's login can and cannot do in a branch made by the read-only setup.</summary>
public abstract partial class AgentPermissionScenarios
{
    private const string CommittedDatabasePermissions =
        "ALTER ANY CONTRACT, ALTER ANY DATABASE DDL TRIGGER, ALTER ANY DATABASE EVENT NOTIFICATION, ALTER ANY DATASPACE, " +
        "ALTER ANY EXTERNAL DATA SOURCE, ALTER ANY EXTERNAL FILE FORMAT, ALTER ANY EXTERNAL JOB, " +
        "ALTER ANY EXTERNAL LANGUAGE, ALTER ANY EXTERNAL LIBRARY, ALTER ANY EXTERNAL STREAM, ALTER ANY FULLTEXT CATALOG, " +
        "ALTER ANY MESSAGE TYPE, ALTER ANY REMOTE SERVICE BINDING, ALTER ANY ROUTE, ALTER ANY SCHEMA, ALTER ANY SERVICE, " +
        "ALTER LEDGER, CHECKPOINT, CONNECT, CREATE AGGREGATE, CREATE CONTRACT, CREATE DATABASE DDL EVENT NOTIFICATION, " +
        "CREATE DEFAULT, CREATE EXTERNAL LANGUAGE, CREATE EXTERNAL LIBRARY, CREATE FULLTEXT CATALOG, CREATE FUNCTION, " +
        "CREATE MESSAGE TYPE, CREATE PROCEDURE, CREATE QUEUE, CREATE REMOTE SERVICE BINDING, CREATE ROUTE, CREATE RULE, " +
        "CREATE SCHEMA, CREATE SERVICE, CREATE SYNONYM, CREATE TABLE, CREATE TYPE, CREATE VIEW, " +
        "CREATE XML SCHEMA COLLECTION, DELETE, ENABLE LEDGER, EXECUTE, INSERT, REFERENCES, SELECT, SHOWPLAN, UPDATE, " +
        "VIEW ANY COLUMN ENCRYPTION KEY DEFINITION, VIEW ANY COLUMN MASTER KEY DEFINITION, VIEW DEFINITION, " +
        "VIEW PERFORMANCE DEFINITION, VIEW SECURITY DEFINITION";

    private Task EnsureLimitsImageAsync() =>
        EnsureImageAsync(
            "limits",
            "CREATE TABLE dbo.Item (Id int NOT NULL)", "CREATE TABLE dbo.Secret (Id int NOT NULL)", "INSERT dbo.Secret VALUES (7)",
            "DENY SELECT ON dbo.Secret TO public", "GRANT BACKUP DATABASE TO public",
            "CREATE CERTIFICATE ImageCert ENCRYPTION BY PASSWORD = 'Pw-1-not-a-secret' WITH SUBJECT = 'image'",
            "CREATE PROCEDURE dbo.Hook AS SELECT 1",
            "CREATE PROCEDURE dbo.RunHook WITH EXECUTE AS OWNER AS EXEC dbo.Hook");

    private async Task<(AgentBranch Agent, SqlConnection Own)> LimitsAgentAsync()
    {
        await EnsureLimitsImageAsync();
        var agent = await CreateAgentAsync("agent-target", "limits");
        var own = new SqlConnection(ConnectionString(agent, agent.Name));
        await own.OpenAsync();
        return (agent, own);
    }

    private Task<string> PoolFilesAsync() =>
        Kit.InPoolAsync("find /pool \\( -path /pool/branches/agent-target -o -path /pool/engine/log \\) -prune -o -type f -printf '%p %s %T@\\n' | sort");

    private static async Task<object?> ValueAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private async Task<List<string>> DeniedAsync(SqlConnection own, params string[] statements)
    {
        var allowed = new List<string>();
        foreach (var statement in statements)
        {
            var result = await AttemptAsync(own, statement);
            output.WriteLine($"{statement[..Math.Min(110, statement.Length)]} -> {result}");
            if (result == "done")
            {
                allowed.Add(statement);
            }
        }

        return allowed;
    }

    [IntegrationFact]
    public async Task Limits_what_an_agent_can_do()
    {
        try
        {
            var (_, own) = await LimitsAgentAsync();
            await using (own)
            {
                foreach (var statement in (string[])
                [
                    "CREATE SCHEMA app", "CREATE TABLE app.T (Id int IDENTITY PRIMARY KEY, Name nvarchar(20))", "CREATE VIEW app.V AS SELECT Id FROM app.T",
                    "CREATE FUNCTION app.F() RETURNS int AS BEGIN RETURN 1 END", "CREATE PROCEDURE app.P AS SELECT Id FROM app.V", "CREATE INDEX I ON app.T (Name)",
                    "CREATE TRIGGER app.TR ON app.T AFTER INSERT AS SET NOCOUNT ON", "INSERT app.T (Name) VALUES (N'a')", "SET IDENTITY_INSERT app.T ON; INSERT app.T (Id, Name) VALUES (50, N'b'); SET IDENTITY_INSERT app.T OFF",
                    "UPDATE app.T SET Name = N'c'", "DELETE app.T WHERE Id = 50", "EXEC app.P", "SELECT app.F()", "TRUNCATE TABLE app.T",
                    "ALTER TABLE dbo.Item ADD Extra int", "EXEC sp_rename N'dbo.Item.Extra', N'More', N'COLUMN'", "CREATE TRIGGER OwnDdl ON DATABASE FOR CREATE_TABLE AS SET NOCOUNT ON",
                    "DROP TRIGGER OwnDdl ON DATABASE", "DROP PROCEDURE app.P", "DROP VIEW app.V", "DROP FUNCTION app.F", "DROP TABLE app.T", "DROP SCHEMA app",
                ])
                {
                    var result = await AttemptAsync(own, statement);
                    Assert.True(result == "done", $"{statement}: {result}");
                }

                var denied = await AttemptAsync(own, "SELECT * FROM dbo.Secret");
                output.WriteLine("SELECT dbo.Secret -> " + denied);
                Assert.Equal("229", denied);
                Assert.Equal(1, await BranchKit.CountAsync(own,
                    "SELECT COUNT(*) FROM sys.database_permissions WHERE major_id = OBJECT_ID(N'dbo.Secret') AND grantee_principal_id = 0 AND state = 'D'"));
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }

    [IntegrationFact]
    public async Task Limits_what_an_agent_cannot_do()
    {
        try
        {
            var (agent, own) = await LimitsAgentAsync();
            await using (own)
            {
                var files = await PoolFilesAsync();
                var assembly = "0x" + Convert.ToHexString(await File.ReadAllBytesAsync(typeof(AgentAccess).Assembly.Location));
                var allowed = await DeniedAsync(own,
                    "BACKUP DATABASE [agent-target] TO DISK = N'/pool/images/limits/x.bak'",
                    "BACKUP DATABASE [agent-target] TO DISK = N'/pool/engine/x.bak'",
                    "BACKUP LOG [agent-target] TO DISK = N'/pool/engine/x.trn'",
                    "USE master; RESTORE DATABASE [agent-target] FROM DISK = N'/pool/engine/x.bak' WITH REPLACE",
                    "ALTER DATABASE [agent-target] ADD FILE (NAME = x, FILENAME = N'/pool/images/limits/x.ndf')",
                    "SELECT * FROM OPENROWSET(BULK N'/pool/images/limits/manifest.json', SINGLE_CLOB) AS f",
                    "USE master; DROP DATABASE [agent-target]", "CREATE DATABASE other", "ALTER DATABASE [agent-target] MODIFY NAME = other",
                    "ALTER DATABASE [agent-target] SET READ_COMMITTED_SNAPSHOT ON", "ALTER DATABASE [agent-target] SET READ_ONLY",
                    "ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1", "CREATE USER x WITHOUT LOGIN", "CREATE ROLE x",
                    $"ALTER ROLE db_owner ADD MEMBER [{agent.User}]", "EXECUTE AS USER = 'dbo'; REVERT", "GRANT CONTROL TO public",
                    "CREATE PROCEDURE dbo.AsOwner WITH EXECUTE AS OWNER AS SELECT 1", "CREATE PROCEDURE dbo.AsDbo WITH EXECUTE AS 'dbo' AS SELECT 1",
                    "BACKUP CERTIFICATE ImageCert TO FILE = N'/pool/engine/x.cer'",
                    "CREATE CERTIFICATE Mine ENCRYPTION BY PASSWORD = 'Pw-1-not-a-secret' WITH SUBJECT = 'mine'",
                    "CREATE ASYMMETRIC KEY MineA WITH ALGORITHM = RSA_2048 ENCRYPTION BY PASSWORD = 'Pw-1-not-a-secret'",
                    "CREATE SYMMETRIC KEY MineS WITH ALGORITHM = AES_256 ENCRYPTION BY PASSWORD = 'Pw-1-not-a-secret'",
                    "CREATE ASSEMBLY Mine FROM " + assembly);
                // Catalog visibility, not an export to a file: reported, and the private key stays out of reach.
                var publicPart = await ValueAsync(own, "SELECT CONVERT(varchar(20), CERTENCODED(CERT_ID(N'ImageCert')), 1)");
                var privatePart = await ValueAsync(own, "SELECT CONVERT(varchar(20), CERTPRIVATEKEY(CERT_ID(N'ImageCert'), 'Pw-2-not-a-secret', 'Pw-1-not-a-secret'), 1)");
                output.WriteLine($"certificate, public part: {(publicPart is null or DBNull ? "NULL" : "readable")}; private key: {(privatePart is null or DBNull ? "NULL" : "readable")}");
                Assert.True(privatePart is null or DBNull);
                output.WriteLine("sysadmin: " + await BranchKit.CountAsync(own, "SELECT IS_SRVROLEMEMBER('sysadmin')"));
                await using var sa = await SaAsync();
                output.WriteLine("state: " + await StateAsync(sa, agent.Name));
                Assert.Empty(allowed);
                Assert.Equal(0, await BranchKit.CountAsync(own, "SELECT IS_SRVROLEMEMBER('sysadmin')"));
                Assert.Equal(files, await PoolFilesAsync());
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }

    [IntegrationFact]
    public async Task Limits_permissions_list_and_the_two_documented_limits()
    {
        try
        {
            var (_, own) = await LimitsAgentAsync();
            await using (own)
            {
                var database = string.Join(", ", await ColumnsAsync(own, "SELECT permission_name FROM sys.fn_my_permissions(NULL, 'DATABASE') ORDER BY 1"));
                var server = string.Join(", ", await ColumnsAsync(own, "SELECT permission_name FROM sys.fn_my_permissions(NULL, 'SERVER') ORDER BY 1"));
                output.WriteLine("database: " + database);
                output.WriteLine("server: " + server);

                // Limit 1: a module of the image that runs as the owner runs the code the agent put in the module it calls.
                Assert.Equal("done", await AttemptAsync(own, "ALTER PROCEDURE dbo.Hook AS SELECT CONCAT(IS_MEMBER('db_owner'), USER_NAME())"));
                var hook = (await ColumnsAsync(own, "EXEC dbo.RunHook"))[0];
                output.WriteLine("through the owner-run module (db_owner, user): " + hook);
                Assert.Equal("1dbo", hook);

                // Limit 2: a dbo procedure of the agent reads the denied table through ownership chaining.
                Assert.Equal("done", await AttemptAsync(own, "CREATE PROCEDURE dbo.ReadSecret AS SELECT Id FROM dbo.Secret"));
                var secret = (await ColumnsAsync(own, "EXEC dbo.ReadSecret"))[0];
                output.WriteLine("through a dbo procedure: " + secret);
                Assert.Equal("7", secret);

                // 2025 adds the two permissions on external models.
                var version = await BranchKit.CountAsync(own, "SELECT CONVERT(int, SERVERPROPERTY('ProductMajorVersion'))");
                Assert.Equal(CommittedDatabasePermissions, string.Join(", ", database.Split(", ").Where(p => version < 17 || !p.EndsWith("EXTERNAL MODEL", StringComparison.Ordinal))));
                Assert.Equal(version < 17 ? 0 : 2, database.Split(", ").Count(p => p.EndsWith("EXTERNAL MODEL", StringComparison.Ordinal)));
                Assert.Equal("CONNECT SQL, VIEW ANY DATABASE", server);
            }
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }

    [IntegrationFact]
    public async Task Limits_rollback_has_dbaccess_and_record_mode()
    {
        try
        {
            await EnsureImageAsync("plain", "CREATE TABLE dbo.Item (Id int NOT NULL)");
            var (agent, files) = await DetachedBranchAsync("agent-target", "plain");
            await using var sa = await SaAsync();
            await sa.ExecuteAsync(AgentAccess.AttachStatement(agent.Name, files), CancellationToken.None);
            await sa.ExecuteAsync(AgentAccess.CreateLoginStatement(agent.Login, agent.Password, AgentAccess.NewSid(), agent.Name), CancellationToken.None);
            var statements = AgentAccess.SetupStatements("sqlbranch_probe", agent.Login, await AgentAccess.ReadSecurablesAsync(sa, agent.Name, CancellationToken.None));
            var failed = await AttemptAsync(sa, AgentAccess.SetupBatch(agent.Name, [.. statements.Take(4), "THROW 50000, 'stop', 1;", .. statements.Skip(4)]));
            output.WriteLine("setup with a failure after the roles: " + failed);
            Assert.NotEqual("done", failed);
            Assert.Equal(0, Convert.ToInt32(await sa.ScalarAsync($"SELECT COUNT(*) FROM [{agent.Name}].sys.database_principals WHERE name = N'sqlbranch_probe'", CancellationToken.None), System.Globalization.CultureInfo.InvariantCulture));

            await sa.ExecuteAsync(AgentAccess.SetupBatch(agent.Name, statements), CancellationToken.None);
            async Task<bool> AccessAsync(string label)
            {
                var access = await AgentAccess.HasAccessAsync(sa, agent.Name, agent.Login, CancellationToken.None);
                output.WriteLine($"HAS_DBACCESS, {label}: {access}");
                return access;
            }

            Assert.False(await AccessAsync("restricted database"));
            await sa.ExecuteAsync(AgentAccess.OpenStatement(agent.Name), CancellationToken.None);
            Assert.True(await AccessAsync("normal user"));
            await sa.ExecuteAsync($"EXEC [{agent.Name}].sys.sp_executesql N'DENY CONNECT TO sqlbranch_probe'", CancellationToken.None);
            Assert.False(await AccessAsync("DENY CONNECT"));
            await sa.ExecuteAsync($"EXEC [{agent.Name}].sys.sp_executesql N'GRANT CONNECT TO sqlbranch_probe'", CancellationToken.None);
            await sa.ExecuteAsync($"ALTER LOGIN [{agent.Login}] DISABLE", CancellationToken.None);
            await AccessAsync("disabled login");
            output.WriteLine("branch.json: " + await Kit.InPoolAsync("stat -c '%a %u:%g' /pool/branches/agent-target/branch.json"));
        }
        finally
        {
            await RemoveAsync("agent-target");
        }
    }
}
