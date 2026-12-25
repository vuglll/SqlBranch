using System.Globalization;
using System.Security.Cryptography;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;

namespace SqlBranch.Core.Branches;

/// <summary>What a branch's database holds that the setup of an agent's access has to take into account.</summary>
/// <param name="Principals">The names of the users and roles, so the new user does not collide with one.</param>
/// <param name="Certificates">The certificates of the image.</param>
/// <param name="AsymmetricKeys">The asymmetric keys of the image.</param>
/// <param name="SymmetricKeys">The symmetric keys of the image, the database master key included.</param>
internal sealed record AgentSecurables(
    IReadOnlyList<string> Principals,
    IReadOnlyList<string> Certificates,
    IReadOnlyList<string> AsymmetricKeys,
    IReadOnlyList<string> SymmetricKeys);

/// <summary>
/// The statements that give an agent its limited access to one branch (design D3 of add-mcp-server). The login does not
/// own the database. Its user has the roles <c>db_ddladmin</c>, <c>db_datareader</c> and <c>db_datawriter</c> and a few
/// grants, and is denied what those roles would otherwise let it do with files and code. Everything inside the database
/// runs in one transaction, so a refusal leaves no part of it behind.
/// </summary>
internal static class AgentAccess
{
    public const string LoginPrefix = "sqlbranch_mcp_";

    public const string UserPrefix = "sqlbranch_";

    private static readonly string[] Roles = ["db_ddladmin", "db_datareader", "db_datawriter"];

    public static string LoginName(string branch) => LoginPrefix + branch;

    public static string NewUserName() => UserPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    /// <summary>A SID for a new SQL login: 16 random bytes, so it matches no owner or user in any image.</summary>
    public static byte[] NewSid() => RandomNumberGenerator.GetBytes(16);

    /// <summary>
    /// The attach that leaves the new database closed to everyone but members of <c>db_owner</c>, <c>dbcreator</c> and
    /// <c>sysadmin</c> until <see cref="OpenStatement"/> runs. <paramref name="files"/> is the list of <c>(FILENAME = ...)</c>.
    /// </summary>
    public static string AttachStatement(string database, string files) =>
        $"CREATE DATABASE {Quoting.Identifier(database)} ON {files} FOR ATTACH WITH RESTRICTED_USER;";

    public static string CreateLoginStatement(string login, string password, byte[] sid, string database) =>
        $"CREATE LOGIN {Quoting.Identifier(login)} WITH PASSWORD = {Quoting.Literal(password)}, SID = 0x{Convert.ToHexString(sid)}, " +
        $"DEFAULT_DATABASE = {Quoting.Identifier(database)}, CHECK_POLICY = ON;";

    /// <summary>The statements that run inside the branch's database, in order: the user, its roles, its grants, its denials.</summary>
    public static IReadOnlyList<string> SetupStatements(string user, string login, AgentSecurables securables)
    {
        var quoted = Quoting.Identifier(user);
        List<string> statements = [$"CREATE USER {quoted} FOR LOGIN {Quoting.Identifier(login)};"];
        statements.AddRange(Roles.Select(role => $"ALTER ROLE {role} ADD MEMBER {quoted};"));
        statements.Add($"GRANT EXECUTE, VIEW DEFINITION, REFERENCES, SHOWPLAN TO {quoted};");

        // In case the image grants them to public.
        statements.Add($"DENY BACKUP DATABASE, BACKUP LOG TO {quoted};");

        // db_ddladmin allows these: BACKUP CERTIFICATE writes a file, and an assembly is code in the engine.
        statements.Add(
            "DENY CREATE CERTIFICATE, CREATE ASYMMETRIC KEY, CREATE SYMMETRIC KEY, CREATE ASSEMBLY, ALTER ANY CERTIFICATE, " +
            $"ALTER ANY ASYMMETRIC KEY, ALTER ANY SYMMETRIC KEY, ALTER ANY ASSEMBLY TO {quoted};");

        // Without these, VIEW DEFINITION on the database would be enough to export one of the image's to a file.
        statements.AddRange(securables.Certificates.Select(n => $"DENY CONTROL ON CERTIFICATE::{Quoting.Identifier(n)} TO {quoted};"));
        statements.AddRange(securables.AsymmetricKeys.Select(n => $"DENY CONTROL ON ASYMMETRIC KEY::{Quoting.Identifier(n)} TO {quoted};"));
        statements.AddRange(securables.SymmetricKeys.Select(n => $"DENY CONTROL ON SYMMETRIC KEY::{Quoting.Identifier(n)} TO {quoted};"));
        return statements;
    }

    /// <summary>One batch that runs <paramref name="statements"/> in <paramref name="database"/> in one transaction.</summary>
    public static string SetupBatch(string database, IReadOnlyList<string> statements) =>
        $"EXEC {Quoting.Identifier(database)}.sys.sp_executesql " +
        Quoting.Literal($"SET XACT_ABORT ON; BEGIN TRANSACTION; {string.Join(' ', statements)} COMMIT TRANSACTION;") + ";";

    /// <summary>Reads users, roles, certificates and keys by three-part name. Reads fire no trigger.</summary>
    public static async Task<AgentSecurables> ReadSecurablesAsync(IEngineSession session, string database, CancellationToken cancellationToken)
    {
        var db = Quoting.Identifier(database);
        var rows = await session.QueryAsync(
            $"SELECT 'P', name COLLATE DATABASE_DEFAULT FROM {db}.sys.database_principals " +
            $"UNION ALL SELECT 'C', name COLLATE DATABASE_DEFAULT FROM {db}.sys.certificates " +
            $"UNION ALL SELECT 'A', name COLLATE DATABASE_DEFAULT FROM {db}.sys.asymmetric_keys " +
            $"UNION ALL SELECT 'S', name COLLATE DATABASE_DEFAULT FROM {db}.sys.symmetric_keys", cancellationToken).ConfigureAwait(false);

        IReadOnlyList<string> Of(string kind) =>
            [.. rows.Where(r => Convert.ToString(r[0], CultureInfo.InvariantCulture) == kind).Select(r => (string)r[1]!)];

        return new AgentSecurables(Of("P"), Of("C"), Of("A"), Of("S"));
    }

    /// <summary>
    /// Adds the user of <paramref name="login"/> to <paramref name="database"/> with its roles, grants and denials, and returns
    /// the user's name. The name is picked again while the image has it.
    /// </summary>
    public static async Task<string> GrantAsync(
        IEngineSession session, string database, string login, CancellationToken cancellationToken, Func<string>? newUserName = null)
    {
        var securables = await ReadSecurablesAsync(session, database, cancellationToken).ConfigureAwait(false);
        var taken = new HashSet<string>(securables.Principals, StringComparer.OrdinalIgnoreCase);
        string user;
        do
        {
            user = (newUserName ?? NewUserName)();
        }
        while (taken.Contains(user));

        await session.ExecuteAsync(SetupBatch(database, SetupStatements(user, login, securables)), cancellationToken).ConfigureAwait(false);
        return user;
    }

    /// <summary>The last step: opens the database to the logins that have a user in it.</summary>
    public static string OpenStatement(string database) => $"ALTER DATABASE {Quoting.Identifier(database)} SET MULTI_USER;";

    /// <summary>What <c>HAS_DBACCESS</c> says about the database when the login asks it, run from <c>master</c>.</summary>
    public static async Task<bool> HasAccessAsync(IEngineSession session, string database, string login, CancellationToken cancellationToken)
    {
        var result = await session.ScalarAsync(
            $"DECLARE @access int; EXECUTE AS LOGIN = {Quoting.Literal(login)}; SET @access = HAS_DBACCESS({Quoting.Literal(database)}); REVERT; SELECT @access;",
            cancellationToken).ConfigureAwait(false);
        return result is not null && Convert.ToInt32(result, CultureInfo.InvariantCulture) == 1;
    }
}
