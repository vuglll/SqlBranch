# Facts for add-mcp-server (checked 2026-12-24)

Everything below was looked up or run on 2026-12-24. The login spike ran in a
throwaway SQL Server container, not on a SqlBranch pool; what still needs a
real branch is listed at the end.

## The official .NET SDK

| Fact | Source |
|---|---|
| The packages are `ModelContextProtocol.Core` (the core SDK) and `ModelContextProtocol` (hosting and dependency injection on top). The newest version of both is 2.5.0, a stable release. The first stable 1.x was 1.0.0 and the first stable 2.x was 2.0.0 | https://api.nuget.org/v3-flatcontainer/modelcontextprotocol/index.json, https://api.nuget.org/v3-flatcontainer/modelcontextprotocol.core/2.5.0/modelcontextprotocol.core.nuspec |
| 2.5.0 was published 2026-12-18. The releases before it: 2.4.1 on 2026-12-04, 2.4.0 on 2026-11-07, 2.3.1 on 2026-11-03, 2.3.0 on 2026-10-20 | https://github.com/modelcontextprotocol/csharp-sdk/releases |
| Both packages declare the licence `Apache-2.0`. The repository's LICENSE says the project is moving from MIT to Apache-2.0 and that some older contributions stay under MIT | nuspec above, https://github.com/modelcontextprotocol/csharp-sdk/blob/main/LICENSE |
| Both have a `net10.0` target. On it, Core depends on `Microsoft.Extensions.AI.Abstractions` 11.1.0 and `Microsoft.Extensions.Logging.Abstractions` 11.0.1. `ModelContextProtocol` adds `Microsoft.Extensions.Hosting.Abstractions` and `Microsoft.Extensions.Caching.Abstractions` 11.0.1 | nuspecs above |

The SDK's written versioning policy was not found: the documentation page
that should hold it only redirects.

### What it adds to the tool

Measured with a scratch `net10.0` console project holding the package
references of `SqlBranch.Cli` and `SqlBranch.Core` on `dev`, published before
and after `dotnet add package ModelContextProtocol.Core --version 2.5.0`
(.NET SDK 10.0.400, macOS):

- New assemblies: `ModelContextProtocol.Core`,
  `Microsoft.Extensions.AI.Abstractions` 11.1.0 and
  `System.Diagnostics.DiagnosticSource` 11.0.1.
- Raised: `Microsoft.Extensions.Logging.Abstractions` and
  `Microsoft.Extensions.DependencyInjection.Abstractions`, 10.0.15 to 11.0.1.
- Publish folder: 16,444 KiB to 18,680 KiB.
- Build with warnings as errors: 0 warnings.

## The protocol

| Fact | Source |
|---|---|
| The current revision is 2026-07-28. It removed the `initialize` handshake: every request carries its protocol version in `_meta`, and servers must implement `server/discover`. The revision before it is 2025-11-25 | https://modelcontextprotocol.io/specification/2026-07-28/changelog |
| stdio: one JSON-RPC message per line, no embedded newlines. The server must not write anything to stdout that is not a valid MCP message. It may write UTF-8 text to stderr for any logging, and clients should not read stderr output as an error | https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio |
| Shutdown: the client closes the server's stdin; the server should exit promptly on end of file | same page |
| Cancellation on stdio is `notifications/cancelled` with the request ID. The server should stop, free resources and send no response for that request | https://modelcontextprotocol.io/specification/2026-07-28/basic/patterns/cancellation |
| The protocol is stateless. A server that needs state across calls uses explicit handles it mints and the client passes back as ordinary tool arguments | changelog above, major change 1 |
| The protocol's own logging feature is deprecated; stdio servers log to stderr | changelog above, Deprecated 1 |
| Tool annotations are `readOnlyHint` (default false), `destructiveHint` (default true), `idempotentHint` (default false) and `openWorldHint` (default true). They are hints; clients must not trust them from untrusted servers | https://modelcontextprotocol.io/specification/2026-07-28/schema |
| A result can carry `structuredContent`; with an `outputSchema` it must conform. A tool that returns it should also return the same JSON as a text block | https://modelcontextprotocol.io/specification/2026-07-28/server/tools |
| An unknown tool is a JSON-RPC error (`-32602`). A failure of the operation is a normal result with `isError` true, so the model can read it and correct itself | same page |

## SDK behavior seen in a scratch server

A 40-line server on `ModelContextProtocol.Core` 2.5.0 with hand-written list
and call handlers, driven over pipes:

- It answered both a 2025-11-25 client (`initialize`) and a 2026-07-28 client
  (`server/discover`, per-request `_meta`) with no extra code.
- stdout held only protocol messages, and stayed clean after a line that was
  not JSON; the next request was answered.
- Calls ran at the same time. A cancelled call got a cancelled token and no
  response was written for it.
- **At end of file it did not cancel a running call.** It waited for the call
  to finish (4.1 s for the rest of a 5 s call), then exited 0.
- **SIGINT killed the process at once**, with no cleanup.

So the server has to turn end of file and signals into cancellation itself.

## Clients

| Fact | Source |
|---|---|
| Claude Code adds a stdio server with `claude mcp add --transport stdio <name> -- <command> [args]`, or an `mcpServers` entry with `command`, `args` and `env` in the project's `.mcp.json`. `${VAR}` and `${VAR:-default}` expand in all three | https://code.claude.com/docs/en/mcp |
| It sets `CLAUDE_PROJECT_DIR` in the server's environment | same page |
| It stops a stdio server on macOS and Linux with SIGINT, SIGTERM 100 ms later and SIGKILL 400 ms after that | same page |
| It cuts server instructions, and descriptions of tools that load upfront, at 4,096 characters | same page |
| Its tool names are `mcp__<server>__<tool>`, which is what permission rules match | same page |
| From v2.1.323 it speaks revision 2026-07-28 to servers that support it and the older handshake to the rest | same page |
| VS Code's `.vscode/mcp.json` uses a top-level `servers` object with `type: "stdio"`, `command` and `args`. The page calls this format deprecated and recommends `mcpServers` in `.mcp.json` | https://code.visualstudio.com/docs/copilot/reference/mcp-configuration |

The working directory Claude Code gives a stdio server was not found in its
documentation.

## SQL Server: logins and permissions

| Fact | Source |
|---|---|
| Every login is in `public`, which has `VIEW ANY DATABASE` by default, so it can see the names of all databases | https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-databases-transact-sql |
| A login with no user in a database can still enter it when `guest` has `CONNECT` there | https://learn.microsoft.com/en-us/sql/relational-databases/security/authentication-access/principals-database-engine |
| `BACKUP DATABASE` is allowed to `db_owner`, and writes with the file rights of the SQL Server service account | https://learn.microsoft.com/en-us/sql/t-sql/statements/backup-transact-sql |
| `RESTORE` over an existing database is allowed to its owner; a new one needs `CREATE DATABASE` | https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-transact-sql |
| `TRUSTWORTHY` is `OFF` after an attach, and turning it on needs `CONTROL SERVER`. `db_owner` can become `sysadmin` only when it is on and the owner is a `sysadmin` | https://learn.microsoft.com/en-us/sql/relational-databases/security/trustworthy-database-property |
| Triggers run with the rights of whoever fires them, so a trigger planted in a database runs as `sa` when `sa` fires it | https://learn.microsoft.com/en-us/sql/relational-databases/triggers/manage-trigger-security |
| A login that is logged in, or that owns a database, cannot be dropped | https://learn.microsoft.com/en-us/sql/t-sql/statements/drop-login-transact-sql |
| `db_ddladmin` can create certificates, keys and assemblies. Its members "can potentially elevate their privileges by manipulating code that might get executed under high privileges" | https://learn.microsoft.com/en-us/sql/relational-databases/security/authentication-access/database-level-roles |
| `BACKUP CERTIFICATE` writes a file on the server. For the public part, some permission on the certificate is enough, if `VIEW` is not denied | https://learn.microsoft.com/en-us/sql/t-sql/statements/backup-certificate-transact-sql |
| `CREATE_USER`, `ADD_ROLE_MEMBER`, `GRANT_DATABASE` and `DENY_DATABASE` can fire triggers of the database. The events for creating, altering and dropping databases and logins have server scope only | https://learn.microsoft.com/en-us/sql/relational-databases/triggers/ddl-events |
| `VIEW DEFINITION` and `REFERENCES` on a certificate are implied by the same permission on the database, and `CONTROL` on the certificate covers all of them (checked 2026-12-25) | https://learn.microsoft.com/en-us/sql/t-sql/statements/deny-certificate-permissions-transact-sql |
| `CREATE DATABASE ... FOR ATTACH` accepts `WITH RESTRICTED_USER`. Then only members of `db_owner`, `dbcreator` and `sysadmin` can connect; others are refused (checked 2026-12-25) | https://learn.microsoft.com/en-us/sql/t-sql/statements/create-database-transact-sql |
| `CREATE LOGIN` takes part in a transaction and is rolled back with it. The page for `DROP LOGIN` does not say (checked 2026-12-25) | https://learn.microsoft.com/en-us/sql/t-sql/statements/create-login-transact-sql |
| `HAS_DBACCESS` returns 1 when the caller has access to a database and 0 when not, also for an offline one. The page does not mention `DENY CONNECT` or restricted access (checked 2026-12-25) | https://learn.microsoft.com/en-us/sql/t-sql/functions/has-dbaccess-transact-sql |
| `IS_SRVROLEMEMBER` returns 1 for a member, 0 for another login, and `NULL` when the login is not valid or cannot be read (checked 2026-12-25) | https://learn.microsoft.com/en-us/sql/t-sql/functions/is-srvrolemember-transact-sql |
| Logins made from a certificate or an asymmetric key cannot connect. Without a chosen `SID`, SQL Server assigns one based on a GUID (checked 2026-12-25) | https://learn.microsoft.com/en-us/sql/t-sql/statements/create-login-transact-sql |
| With `contained database authentication` off, contained databases cannot be attached. With it on, users can connect without a login (checked 2026-12-25; the page does not state the default) | https://learn.microsoft.com/en-us/sql/database-engine/configure-windows/contained-database-authentication-server-configuration-option |
| `CREATE LOGIN` accepts a chosen `SID`, 16 bytes for a SQL login | https://learn.microsoft.com/en-us/sql/t-sql/statements/create-login-transact-sql |
| A new password does not disturb connections that are already open | https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-login-transact-sql |

An earlier check also found that `ALTER DATABASE` and `DROP DATABASE` do not
fire database triggers ([2026-11-17 note](2026-11-17-test-fixtures-facts.md)).

## Spike: what a branch login can do

Run by the maintainer's session on 2026-12-24 in its own container, removed
afterwards. SQL Server 2022 CU28 (16.0.4325.4), amd64 emulated on Apple
Silicon. Three databases with files under `/pool/branches/`, and stand-ins for
the pool's files under `/pool`, owned by 10001. In short:

```sql
-- login 1 owns database a
ALTER AUTHORIZATION ON DATABASE::a TO owner_l;
-- login 2 is a user in database c, owned by sa
CREATE USER ddl_l FOR LOGIN ddl_l;
ALTER ROLE db_ddladmin ADD MEMBER ddl_l;   -- and db_datareader, db_datawriter
GRANT EXECUTE TO ddl_l;   -- and VIEW DEFINITION, REFERENCES, SHOWPLAN
-- then, as each login
BACKUP DATABASE a TO DISK = '/pool/engine/credentials.json' WITH FORMAT, INIT;
```

| Attempt | Owns the database | Roles only |
|---|---|---|
| `BACKUP` over a file with the credentials file's owner and mode (10001, 600) | **worked**, file overwritten | denied (262) |
| `BACKUP` over a manifest (644 here; real ones are 444) and another branch's `branch.json` | **worked** | denied (262) |
| `BACKUP` to a new file in `/pool/engine` | **worked** | denied (262) |
| `BACKUP` over a root-owned 600 file, and over a 440 image data file | denied (OS error 5) | denied (262) |
| `ADD FILE` in an image's folder | **worked** | denied (5011) |
| `RESTORE` another branch's backup over its own database, files moved to an image's folder | **worked** | denied (3110) |
| Rename the database | not conclusive | denied (5011) |
| Read another database | denied (916) | denied (916) |
| `OPENROWSET(BULK ...)`, `xp_cmdshell`, `TRUSTWORTHY ON`, `CREATE DATABASE` | denied | denied |
| `xp_dirtree` on `/pool` | worked | worked |

The roles-only login could create, change and drop tables, indexes, schemas,
views, procedures, functions and triggers, run procedures, truncate, insert
identity values and use `sp_rename`. It could not drop its database (3701), set
`READ_COMMITTED_SNAPSHOT` (5011), change scoped configuration or create users
and roles (15247).

A second run looked for ways up from the roles-only login, with the database
owned by `sa` and by a disabled login. The results were the same:

- Denied: `EXECUTE AS USER = 'dbo'`; `EXECUTE AS OWNER` or `'dbo'` in new and
  changed procedures, functions, triggers and database triggers; joining
  `db_owner`; a schema owned by `dbo`.
- It could remove the `EXECUTE AS` clause from an existing owner-run procedure.
  The `BACKUP` it put there was still denied.
- `EXECUTE AS OWNER` worked in its own schema, where the owner is the agent.
- A database trigger that runs as the caller was allowed.

Weak or missing evidence: the assembly test used a broken assembly, and the
queue test used an invalid statement, so neither shows anything. An owner-run
procedure of the image that calls a procedure the agent changed was not tried;
by the Microsoft note above the agent's code would run as the owner. SQL Server
2025 was not tested.

## Code facts (`dev` at ee4932f)

- `BranchCreator`, `BranchResetter`, `BranchRemover`, `BranchConnector`,
  `BranchLister` and `BranchPruner` in `SqlBranch.Core` are public and take a
  cancellation token. The CLI commands pass `CancellationToken.None`.
- `BranchPruner` already takes an owner filter on the label
  `sqlbranch.owner`, which the testing library sets to `testing`. The CLI
  refuses `sqlbranch.` keys in `--label`.
- Labels are kept by a reset, including one done by a 0.2.x client. Unknown
  fields in `branch.json` are not.
- Script builds already run as a login that owns only the build database
  (`ImageBuilder.Scripts.cs`), with integration tests that it cannot drop or
  enter another branch. That code also holds the guest check, the check for
  triggers on ownership changes, and closing a login's sessions.
- `docker` child processes get their own redirected stdin, stdout and stderr,
  so they cannot touch the protocol streams.
- A branch's data files have mode 640. Sealed image files and manifests have
  mode 444. The credentials file has mode 600 and the same owner as the SQL
  Server process. The code that writes `branch.json` sets no mode, so it comes
  from the container shell's umask; the value was not checked.
- BACPAC builds record a login's SID before creating it, and drop the login
  only when the SID matches (`BacpacOwnership.cs`).
- `branch list` and `status` read `sys.databases` and `sys.master_files` and
  run nothing inside a branch's database.
- `branch create` gives an image without a version one on a format-2 pool
  (`ImageAdoption.cs`).

## Not verified, and what settles it

| Question | Settled by |
|---|---|
| The permission lists on a real SqlBranch branch, on SQL Server 2022 and 2025, on both pool formats | Task 1.1, an integration test that stays |
| That `flock` is in the engine image, and that a script and its `cp` hold the lock until they end, also after the client is killed | Task 2.1 |
| Whether `guest` can be a member of `db_owner`, and who can then enter a restricted database | Settled 2026-12-25, and it breaks the design: see "Gate of task group 1" |
| Which logins a clean 2022 and 2025 engine has, with their SIDs, which are disabled or in `sysadmin`, and what differs between cumulative updates | Task 1.2 |
| That an attach with `RESTRICTED_USER` never lets another login in, with `guest` enabled, on 2022 and 2025 | Task 1.2 |
| That `CREATE USER`, `ALTER ROLE`, `GRANT` and `DENY` roll back together | Task 1.2 |
| What `HAS_DBACCESS` says, asked as the login, for `DENY CONNECT`, a disabled login and a restricted database | Task 1.2 |
| That `DENY CONTROL` on a certificate of the image stops its export despite `VIEW DEFINITION` on the database | Task 1.1 |
| Ownership chaining past a `DENY`, and owner-run modules that run the agent's code. Expected to work; both are documented limits | Task 1.1 |
| Whether denying certificates, keys and assemblies to the user holds against `db_ddladmin`, with a valid assembly | Task 1.1 |
| That reading `sys.database_principals` from `master`, and the server-level statements, fire no trigger the agent made. Documented, not run | Task 2.7 |
| The mode of `branch.json` | Task 1.2 |
| The tools inside a real Claude Code session, and the working directory it uses | Task 4.2 |
| Docker Desktop for Windows | Not planned here |

## Gate of task group 1: not passed (checked 2026-12-25)

**`guest` can be a member of `db_owner`, and then any login enters a database
attached with `RESTRICTED_USER`, as `db_owner`.** Design D3 says to stop and
ask. The spec requirement "A new branch is closed until it is ready" does not
hold for such an image. SQL Server 2022 16.0.4325.4 and 2025 17.0.5065.9,
amd64 emulated on Apple Silicon, give the same answers.

| Fact | 2022 | 2025 | Evidence |
|---|---|---|---|
| `ALTER ROLE db_owner ADD MEMBER guest` and `sp_addrolemember` | accepted | accepted | probe |
| Another agent's login runs `USE` on the new database before its access setup, image with `guest` in `db_owner` | **entered**, `IS_MEMBER('db_owner')` = 1 | **entered**, same | test, pool formats 1 and 2 |
| It creates a database trigger on `CREATE_USER` there, which the access setup would then fire as `sa` | **created** | **created** | test and probe |
| The same without any `GRANT CONNECT TO guest` | entered | entered | probe |
| Image with `GRANT CONNECT` and `ALTER` to `guest`, no membership: attempts from the attach until `MULTI_USER` | refused (923), enters afterwards | same | test, pool formats 1 and 2 |
| `GRANT CONTROL` to `guest` and `public`, with `CONNECT` for `guest`, database restricted | refused (923) | refused (923) | probe |

"test" is `AgentPermissionScenarios` in
`tests/SqlBranch.IntegrationTests/AgentPermissionIntegrationTests.cs`, on real
branches with the statements of `AgentAccess`. Its test
`Another_agent_cannot_enter_a_closed_database_of_an_image_that_has_guest_in_db_owner`
fails, on purpose: it states the promise. "probe" is `sqlcmd` in two throwaway
containers labeled `io.sqlbranch.managed`, removed afterwards, with a plain
login as the second login.

`CheckGuestAsync`, which script builds use, looks for `CONNECT` granted to
`guest`, so it would not see the membership without that grant.

### Also seen, not yet the full measurement of task 1.2

In the two probe containers, which are not SqlBranch engines, and on one build
of each version:

- Logins: `sa`; `##MS_PolicyEventProcessingLogin##` and
  `##MS_PolicyTsqlExecutionLogin##`, SQL logins, disabled, not in `sysadmin`,
  with SIDs that differ between the 2022 and the 2025 container; six logins
  mapped to certificates, for which `IS_SRVROLEMEMBER` returns `NULL`; and
  `BUILTIN\Administrators` (`0x01020000000000052000000020020000`),
  `NT AUTHORITY\NETWORK SERVICE` (`0x010100000000000514000000`) and
  `NT AUTHORITY\SYSTEM` (`0x010100000000000512000000`), all three in
  `sysadmin`.
- `contained database authentication` is 0.
- `DENY CONTROL` on `##MS_DatabaseMasterKey##` is accepted.
- `BACKUP SYMMETRIC KEY` exists in both versions (error 15315 for a key that is
  not open).

Not run, because the gate stopped the group: every scenario of "What an agent
can do" and "cannot do", the files under `/pool`, `fn_my_permissions`, both
documented limits, two cumulative updates of each version, the rollback of the
setup, `HAS_DBACCESS` beyond "1 for a normal user", and the mode of
`branch.json`.

## Gate of option A, interim (2022 only, checked 2026-12-25)

Option A: `sa` sets `SINGLE_USER` from inside the database and keeps that
connection, reads the owners, and runs the setup with every enabled database
trigger disabled inside the setup transaction. Tried only in
`AgentPermissionIntegrationTests.Lockdown.cs`, on 16.0.4325.4. **2025 has not
been run.** The gate is not passed.

- Disabling and enabling a database trigger, setting `SINGLE_USER` and
  `MULTI_USER`, and the setup statements with triggers disabled fired no
  database trigger (`No_statement_of_the_locked_setup_...`). The disable takes
  effect inside the uncommitted transaction. CLR triggers and signed modules
  were not tried.
- Disabling triggers does not stop event notifications. With the broker turned
  on by an intruder after the attach, the events of the `sa` statements were
  delivered after `MULTI_USER` and activated a stored procedure, without
  `sysadmin` (`An_event_notification_planted_...`). Attach leaves the broker off.
- A running request of an intruder was killed and rolled back.
- When the `sa` connection is lost halfway, the database stays `SINGLE_USER`,
  which has replaced `RESTRICTED_USER`: another agent's login entered through
  `guest` (`Losing_the_sa_connection_...`).
- While another login keeps trying to enter, `SET MULTI_USER` can fail with
  924. In one batch with `USE master`, the failure then gives up the single
  slot of a database that is still `SINGLE_USER`.
- The owner check is defeated by a member of `db_owner` that acts before `sa`
  enters. With two intruder logins the membership of `guest` and of the helper
  user was removed, the check saw no unexpected owner, and the first intruder
  had `CONTROL` in the finished branch, with its planted trigger enabled
  (`An_event_notification_planted_...`). A trigger made after the attach has a
  `create_date` not older than the database's; role members and grants carry no
  usable date. In a restricted database `guest` could not remove itself from
  `db_owner` (15151).
- In ten races against the attach, the intruder never got through.

## Gate of the read-only setup: stopped at question b (checked 2026-12-25)

The setup: attach the clone with files the engine cannot write, let `sa` take
the database and check its owners, then make it writable. Probed with `sqlcmd`
on a throwaway container labeled as SqlBranch's own, same results on
16.0.4325.4 and 17.0.5065.9. `guest` was a member of `db_owner`; the engine
runs as `mssql` (10001).

- With data and log file mode 440, attach succeeds and `is_read_only` is 1.
- `RESTRICTED_USER` does not hold at first: right after the attach
  `sys.databases` shows `MULTI_USER`. It shows `RESTRICTED_USER` after the
  first failed restart of the database. The `db_owner` member could enter.
- `SET READ_WRITE` by that member fails (5120, 5181), and every write tried
  fails (3906). `guest` stayed in `db_owner`, so it cannot hide from the check.
- **The member can still change the database before the check**:
  `ENABLE_BROKER`, `DISABLE_BROKER`, `RECOVERY SIMPLE`, `AUTO_CLOSE ON`,
  `RESTRICTED_USER`, `SINGLE_USER`, `OFFLINE` (which it cannot undo) and
  `DROP DATABASE`, which deleted the files. `NEW_BROKER` and `QUERY_STORE`
  were refused.
- `sa`: `SINGLE_USER` from inside, `chmod 640`, `SET READ_WRITE` works on one
  connection. `sa` stays in the database, another login gets 924.

Not run: the tests in `AgentPermissionIntegrationTests.ReadOnly.cs` (built
only), a clone without a log file, files of an older version, an image set
`READ_ONLY`, a copy-mode pool, pool formats 1 and 2, a lost `sa` connection,
an image's own code, cost, and whether changed settings survive `READ_WRITE`.
