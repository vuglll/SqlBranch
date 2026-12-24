# Facts for add-mcp-server (checked 2026-12-24)

Everything below was looked up or run on 2026-12-24. Nothing here ran against
Docker or a SQL Server engine; what still needs one is listed at the end.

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

## SQL Server: a login that owns one database

| Fact | Source |
|---|---|
| Every login is in `public`, which has `VIEW ANY DATABASE` by default, so it can see the names of all databases | https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-databases-transact-sql |
| A login with no user in a database can still enter it when `guest` has `CONNECT` there | https://learn.microsoft.com/en-us/sql/relational-databases/security/authentication-access/principals-database-engine |
| `BACKUP DATABASE` is allowed to `db_owner`, and writes with the file rights of the SQL Server service account | https://learn.microsoft.com/en-us/sql/t-sql/statements/backup-transact-sql |
| `RESTORE` over an existing database is allowed to its owner; a new one needs `CREATE DATABASE` | https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-transact-sql |
| `TRUSTWORTHY` is `OFF` after an attach, and turning it on needs `CONTROL SERVER`. `db_owner` can become `sysadmin` only when it is on and the owner is a `sysadmin` | https://learn.microsoft.com/en-us/sql/relational-databases/security/trustworthy-database-property |
| Triggers run with the rights of whoever fires them, so a trigger planted in a database runs as `sa` when `sa` fires it | https://learn.microsoft.com/en-us/sql/relational-databases/triggers/manage-trigger-security |
| A login that is logged in, or that owns a database, cannot be dropped | https://learn.microsoft.com/en-us/sql/t-sql/statements/drop-login-transact-sql |
| A new password does not disturb connections that are already open | https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-login-transact-sql |

`ALTER AUTHORIZATION ON DATABASE` fires database triggers, while
`ALTER DATABASE` and `DROP DATABASE` do not
([2026-11-17 note](2026-11-17-test-fixtures-facts.md)).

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
- A branch file has mode 640. Image files and manifests have mode 444. The
  credentials file has mode 600 and the same owner as the SQL Server process.

## Not verified, and what settles it

| Question | Settled by |
|---|---|
| The owner login on a real branch: works after create and reset, cannot enter or drop another branch, on SQL Server 2022 and 2025 | Task 1.1 |
| Whether `BACKUP DATABASE ... TO DISK` by that login can overwrite `/pool/engine/credentials.json` or a file of an image. By the permissions above, the credentials file looks reachable | Task 1.1, on a throwaway pool |
| The tools inside a real Claude Code session, and the working directory it uses | Task 5.2 |
| Docker Desktop for Windows | Not planned here |
