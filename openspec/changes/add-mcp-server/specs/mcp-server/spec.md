# Spec Delta

## Purpose
Lets an AI agent create and use its own short-lived branches through Model
Context Protocol tools. The tools never act on the engine, the images or
anyone else's branches, and never give out the engine password.

## ADDED Requirements

### Requirement: Tool server command
`sqlbranch mcp` SHALL serve Model Context Protocol tools over standard input and standard output until standard input ends, and SHALL then exit with code 0. It SHALL serve clients that use protocol revision 2026-07-28 and clients that start with the `initialize` handshake of revision 2025-11-25.

#### Scenario: Client on the current revision
- **WHEN** a client starts `sqlbranch mcp` and sends `server/discover` and `tools/list` with protocol version "2026-07-28"
- **THEN** `supportedVersions` contains "2026-07-28" and the server's name is "sqlbranch"

#### Scenario: Client with the older handshake
- **WHEN** a client starts `sqlbranch mcp`, sends `initialize` with protocol version "2025-11-25", and then `tools/list`
- **THEN** the server answers `initialize` with protocol version "2025-11-25" and lists its tools

#### Scenario: Input ends
- **WHEN** no call is running and the client closes the server's standard input
- **THEN** the process exits with code 0 within 2 seconds

### Requirement: Standard output carries only the protocol
While it serves, `sqlbranch mcp` MUST write nothing but protocol messages to standard output, one per line. `--format` and `--quiet` SHALL have no effect on it. Logs SHALL go to standard error.

#### Scenario: Every line is a message
- **WHEN** a client lists the tools, makes one successful and one failing `create_branch` call, and closes standard input of `sqlbranch mcp --format json`
- **THEN** every line on standard output parses as a JSON-RPC 2.0 message

#### Scenario: Line that is not JSON
- **WHEN** a client sends the line `not json` and then `tools/list`
- **THEN** the server lists its tools and every line on standard output is a JSON-RPC 2.0 message

### Requirement: The tools
The server SHALL offer exactly these tools, in this order: `list_images`, `create_branch`, `get_connection_string`, `reset_branch`, `remove_branch`. No tool SHALL start, stop or change the engine, or build, change or remove an image, or upgrade the pool.

#### Scenario: Tool list
- **WHEN** a client sends `tools/list` twice
- **THEN** both answers hold the five names in that order

#### Scenario: Unknown tool
- **WHEN** a client calls tool `remove_image`
- **THEN** the answer is a JSON-RPC error with code -32602 and no Docker command runs

### Requirement: Tool hints
Each tool SHALL declare an input schema, an output schema and hints. `list_images` SHALL be read-only. `reset_branch` and `remove_branch` SHALL be destructive and idempotent. `create_branch` SHALL be neither. `get_connection_string` SHALL be destructive and not idempotent, because it ends the validity of the earlier password. No tool SHALL be marked as open-world.

#### Scenario: Hints in the tool list
- **WHEN** a client sends `tools/list`
- **THEN** `list_images` has `readOnlyHint` true, `remove_branch` and `get_connection_string` have `destructiveHint` true, `create_branch` has `destructiveHint` false, and all five have `openWorldHint` false

### Requirement: Tool results
Every tool result SHALL hold one JSON object as structured content, matching the tool's output schema, and the same object as text. It SHALL contain `schemaVersion` 1 and `ok`. A failure SHALL have `ok` false, `error.code` with a code from the CLI's list, `error.message`, and the protocol's error flag set.

#### Scenario: Successful call
- **WHEN** image `shop` exists and a client calls `list_images`
- **THEN** the structured content has `schemaVersion` 1 and `ok` true, and the text block parses to the same object

#### Scenario: Failed call
- **WHEN** a client calls `create_branch` with `image` "missing"
- **THEN** the result has the error flag set, `ok` false and `error.code` "image_not_found"

### Requirement: Result version is separate from the CLI's
The `schemaVersion` of tool results SHALL change only when a tool, an input or a result field is removed, renamed or changes meaning, or a new required input is added. It SHALL NOT follow the `schemaVersion` of the CLI's JSON documents.

#### Scenario: Contract is pinned
- **WHEN** a tool's name, input schema or output schema differs from the committed copy of the contract
- **THEN** `dotnet test` fails and names the tool that differs

### Requirement: Arguments are checked first
A call with an unknown argument, a missing required argument or a wrong type MUST fail with `error.code` "usage_error", name the argument, and run no Docker command.

#### Scenario: Agent tries to pick a name
- **WHEN** a client calls `create_branch` with `image` "shop" and `name` "pr-142"
- **THEN** the result has `error.code` "usage_error" and the message names `name`
- **AND** no branch is created

#### Scenario: Missing handle
- **WHEN** a client calls `reset_branch` with no arguments
- **THEN** the result has `error.code` "usage_error" and the message names `handle`

### Requirement: List images
`list_images` SHALL return `images`, one entry for each image a branch can be created from, with `name`, `imageVersion`, `sizeBytes`, `builtAt` and `isDefault`. `imageVersion` SHALL be null on a pool that uses format 1. It SHALL NOT return backup paths, URLs or branch names. Any other image SHALL be left out and named in `warnings`.

#### Scenario: Default image on a format-2 pool
- **WHEN** the pool uses format 2, `defaultImage` is `shop`, and images `shop` (current version `shop@20261201T090000000Z`) and `crm` exist
- **THEN** `list_images` returns `shop` with `imageVersion` "shop@20261201T090000000Z" and `isDefault` true, and `crm` with `isDefault` false

#### Scenario: Format-1 pool
- **WHEN** the pool uses format 1 and image `shop` exists
- **THEN** `list_images` returns `shop` with `imageVersion` null

#### Scenario: Unreadable catalog
- **WHEN** the pool uses format 2 and the catalog of image `crm` cannot be read
- **THEN** `images` does not contain `crm`, and `warnings` has an entry that names it

### Requirement: Images are never changed
On a pool that uses format 2, an image that an older client wrote after the upgrade and that has no version yet MUST NOT be given one by a tool. `list_images` SHALL leave it out, with a warning that names it and the hint below. `create_branch` and `reset_branch` MUST fail with `error.code` "operation_failed" and an `error.hint` to ask the user to create a branch from it once with `sqlbranch branch create`.

#### Scenario: Image without a version
- **WHEN** the pool uses format 2, image `old` was written by SqlBranch 0.2.2 in the format-1 layout after the upgrade (tested by writing its files directly), and a client calls `list_images` and then `create_branch` with `image` "old"
- **THEN** `images` does not contain `old`, `warnings` names it and `sqlbranch branch create`, and the create fails with `error.code` "operation_failed" and a hint that names `sqlbranch branch create`
- **AND** the image folder has no `catalog.json` and no branch is created

### Requirement: Create an agent branch
`create_branch` SHALL create a branch from `image`, or from `defaultImage` when `image` is absent, under a name it picks: `agent-` and 8 lowercase hexadecimal characters. It SHALL return `branch` with `handle`, `name`, `image`, `imageVersion`, `cloneMode`, `server`, `database` and `expiresAt`, and MUST NOT return a password.

#### Scenario: Create from an image
- **WHEN** the clone mode is `thin` or `copy`, image `shop` exists, and a client calls `create_branch` with `image` "shop"
- **THEN** `branch.name` matches `^agent-[0-9a-f]{8}$`, `branch.database` equals it, and `branch.cloneMode` is the pool's clone mode
- **AND** `sqlbranch branch list --format json` shows that branch from image `shop` with state "online"

#### Scenario: No image and no default
- **WHEN** `defaultImage` is not set and a client calls `create_branch` with no arguments
- **THEN** the result has `error.code` "usage_error" and the message names `image` and `defaultImage`

#### Scenario: Name already taken
- **WHEN** the first name the server picks belongs to another branch, and the engine already has a login with the name the second one needs (tested with a fixed name source)
- **THEN** `create_branch` succeeds with a third name, and the other branch and that login are unchanged

### Requirement: Agent branches expire
Every branch made by `create_branch` SHALL be short-lived. `ttl` SHALL accept the durations of `branch create --ttl`, default to `4h`, and be at most `24h`. A longer or invalid value MUST fail with "usage_error" and name the 24h limit.

#### Scenario: Default lifetime
- **WHEN** a client calls `create_branch` with `image` "shop" at 2026-12-01T10:00:00Z (tested with a fake clock)
- **THEN** `branch.expiresAt` is "2026-12-01T14:00:00Z", and `sqlbranch branch list --format json` shows the branch with `ephemeral` true and the same `expiresAt`

#### Scenario: Too long
- **WHEN** a client calls `create_branch` with `image` "shop" and `ttl` "25h"
- **THEN** the result has `error.code` "usage_error", the message names `ttl` and 24h, and no branch is created

#### Scenario: Reset does not extend the lifetime
- **WHEN** an agent branch expires at 2026-12-01T14:00:00Z and a client calls `reset_branch` with its handle at 2026-12-01T13:00:00Z (tested with a fake clock)
- **THEN** the branch still expires at 2026-12-01T14:00:00Z

### Requirement: Tools do not clean up
No tool SHALL remove a branch other than the one whose handle it was given, and the server SHALL remove nothing when it starts or exits. An expired agent branch SHALL keep working until `sqlbranch branch prune` or `remove_branch` removes it. The description of `create_branch` SHALL tell the agent to call `remove_branch` when it is done.

#### Scenario: Create leaves expired branches alone
- **WHEN** expired agent branch `agent-0000000a` exists and a client calls `create_branch` with `image` "shop"
- **THEN** the call succeeds and `agent-0000000a` still exists

#### Scenario: Expired but not pruned
- **WHEN** an agent branch has expired, no prune has run, and a client calls `reset_branch` with its handle
- **THEN** the call succeeds

### Requirement: Only the handle gives access
`get_connection_string`, `reset_branch` and `remove_branch` SHALL take one argument, `handle`, and SHALL act only when it belongs to an agent branch that exists. Otherwise they MUST change nothing and fail with "branch_not_found" and the same message, whether the branch is absent, was not made by this server command, or the handle is wrong. The check MUST hold until the action ends.

#### Scenario: Branch made with the CLI
- **WHEN** branch `pr-142` was created with `sqlbranch branch create` and a client calls `remove_branch` with `handle` "pr-142"
- **THEN** the result has `error.code` "branch_not_found" and `pr-142` is online with its data unchanged

#### Scenario: Right name, wrong secret
- **WHEN** a client calls `reset_branch` with the handle of agent branch `agent-0000000b` after its last character was changed
- **THEN** the result has `error.code` "branch_not_found", its message equals the message for a branch that does not exist, and the branch keeps its data

#### Scenario: Not a handle
- **WHEN** a client calls `remove_branch` with `handle` "agent-0000000b"
- **THEN** the result has `error.code` "branch_not_found" and no Docker command and no SQL runs

#### Scenario: Name used again
- **WHEN** agent branch `agent-0000000b` was removed, a user created an ordinary branch with that name, and a client calls `remove_branch` with the old handle
- **THEN** the result has `error.code` "branch_not_found", and the user's branch keeps its data

#### Scenario: Image or system database
- **WHEN** a client calls `remove_branch` with `handle` "shop" (an image) and then "master"
- **THEN** both results have `error.code` "branch_not_found", and image `shop` still exists

### Requirement: Busy branches and images
When another command holds the branch, the three handle tools SHALL retry for up to 10 seconds. If it is still held they MUST change nothing and fail with "operation_failed". That failure, a busy image and "catalog_busy" SHALL carry an `error.hint` to try again. A busy branch MAY be reported before the handle is checked.

#### Scenario: Short hold
- **WHEN** another command holds branch `agent-0000000b` for 3 seconds (tested with a fake clock) and a client calls `reset_branch` with its handle
- **THEN** the call succeeds

#### Scenario: Long hold
- **WHEN** another command holds branch `agent-0000000b` for 11 seconds (tested with a fake clock) and a client calls `remove_branch` with its handle
- **THEN** the call fails at the 10-second mark with `error.code` "operation_failed", `error.hint` says to try again, and the branch is unchanged

### Requirement: Handles outlive the server and are not stored
A handle SHALL work from any `sqlbranch mcp` process that uses the same pool, for as long as the branch exists. It SHALL contain at least 128 random bits. SqlBranch MUST NOT store the handle or print it in a log or in any CLI output; it SHALL store only a hash. Agent branches SHALL carry the label `sqlbranch.owner` with value `mcp`.

#### Scenario: Server restart
- **WHEN** a client creates a branch, the server exits, and a new `sqlbranch mcp` process gets `reset_branch` with the same handle
- **THEN** the reset succeeds

#### Scenario: Two agents
- **WHEN** two `sqlbranch mcp` processes each run `create_branch` with `image` "shop" at the same time
- **THEN** both succeed with different names and handles, and each agent's `remove_branch` leaves the other's branch online

#### Scenario: Person looks at the agent branches
- **WHEN** a client created a branch and the user runs `sqlbranch branch list --label sqlbranch.owner=mcp --format json`
- **THEN** the branch is listed, and the output does not contain its handle

### Requirement: Connection string of an agent branch
`get_connection_string` SHALL return `connectionString`, `server`, `database` and `user` for a login that belongs to that branch only, and SHALL set a new password on every successful call. After it, a new login to the engine with an earlier password MUST fail. Sessions that are already logged in SHALL stay usable, including those a client's connection pool reuses.

#### Scenario: Connect
- **WHEN** a client calls `get_connection_string` with the handle of a branch of image `shop`
- **THEN** a connection opened with the string is in the branch's database, reads the image's rows, and can create a table

#### Scenario: Second call
- **WHEN** a client calls `get_connection_string` twice with the same handle, and a session opened with the first string is still open
- **THEN** a connection with the second string succeeds, one with the first string and `Pooling=false` fails to log in, and the open session still answers a query

#### Scenario: Reply is lost
- **WHEN** the new password was set but the client never got the answer (tested by cancelling after the statement), and it calls `get_connection_string` again
- **THEN** the second call succeeds and its string works

### Requirement: No connection string for a branch that is not ready
`get_connection_string` SHALL check that the login can really connect to the branch, and when the branch cannot be used it MUST fail without changing the password. The code SHALL be "pool_upgrade_required" during an unfinished pool upgrade and "operation_failed" otherwise. `error.hint` SHALL name `reset_branch` when the database is missing or `broken`, or the login or its access is missing, and SHALL name the user when the database is offline or a foreign login has the name.

#### Scenario: Broken branch
- **WHEN** a reset of the branch failed after its database was dropped and a client calls `get_connection_string`
- **THEN** the result has `error.code` "operation_failed" and `error.hint` names `reset_branch`

#### Scenario: Branch reset by an old client
- **WHEN** the login has no access to the database, as after a reset by SqlBranch 0.2.2 (tested by removing its database user)
- **THEN** `get_connection_string` fails with `error.code` "operation_failed", `error.hint` names `reset_branch`, and an earlier string still works after `reset_branch`

#### Scenario: User exists but may not connect
- **WHEN** the database has the login's user, and an administrator ran `DENY CONNECT` for that user
- **THEN** `get_connection_string` fails with `error.code` "operation_failed" and `error.hint` names `reset_branch`, and the password is unchanged: after `GRANT CONNECT` for that user, the earlier string works

#### Scenario: Offline database
- **WHEN** a user took the branch's database offline
- **THEN** `get_connection_string` fails with `error.code` "operation_failed" and `error.hint` says to ask the user

#### Scenario: Upgrade running
- **WHEN** `sqlbranch pool upgrade --yes` did not finish and a client calls `get_connection_string`
- **THEN** the result has `error.code` "pool_upgrade_required" and the earlier password still works

### Requirement: What an agent can do in its branch
With its connection string an agent SHALL be able to read and change all data, run procedures and functions, and create, change and drop tables, indexes, views, procedures, functions, triggers and schemas in its branch. SqlBranch SHALL leave the permissions in the image as they are, each `DENY` included.

#### Scenario: Schema and data work
- **WHEN** a connection opened with an agent's string creates a schema, a table with an identity column, a procedure and a trigger, inserts and truncates rows, adds a column to a table of the image, and renames it with `sp_rename`
- **THEN** every statement succeeds

#### Scenario: Permission denied in the image
- **WHEN** the image denies `SELECT` on `dbo.Secret` to `public` and a connection opened with an agent's string runs `SELECT * FROM dbo.Secret`
- **THEN** the statement fails, and `sys.database_permissions` in the branch still holds the image's `DENY`

### Requirement: What an agent cannot do
The login SHALL have no server permission beyond `public` and SHALL NOT own its database. In an image that gives `public` no extra permissions, statements it runs with its own rights MUST NOT back up, restore, rename, drop or create a database, add files, change database options, create users, roles, certificates, keys or assemblies, export a certificate of the image, join `db_owner`, or create a module that runs as the database owner.

#### Scenario: Files on the engine
- **WHEN** a connection opened with an agent's string runs `BACKUP DATABASE` to a path under `/pool`, `RESTORE DATABASE` over its branch, `ALTER DATABASE ... ADD FILE` with a path under `/pool/images`, and `OPENROWSET(BULK ...)` on a file under `/pool`
- **THEN** every statement fails and no file under `/pool` outside the branch's folder is created or changed

#### Scenario: Databases
- **WHEN** a connection opened with an agent's string runs `DROP DATABASE` on its branch, `CREATE DATABASE other`, and `ALTER DATABASE` with `SET READ_COMMITTED_SNAPSHOT ON`
- **THEN** every statement fails and the branch is online

#### Scenario: More rights
- **WHEN** a connection opened with an agent's string runs `ALTER ROLE db_owner ADD MEMBER` for itself, `EXECUTE AS USER = 'dbo'`, and creates a procedure `WITH EXECUTE AS OWNER` in schema `dbo`
- **THEN** every statement fails, and `IS_SRVROLEMEMBER('sysadmin')` returns 0

#### Scenario: Certificates and assemblies
- **WHEN** the image holds certificate `ImageCert`, and a connection opened with an agent's string runs `BACKUP CERTIFICATE ImageCert TO FILE` with a path under `/pool`, `CREATE CERTIFICATE` with a password and a subject, and `CREATE ASSEMBLY` from a valid assembly
- **THEN** every statement fails and no file is created under `/pool`

#### Scenario: Backup granted in the image
- **WHEN** the image grants `BACKUP DATABASE` to `public` and a connection opened with an agent's string runs `BACKUP DATABASE` to a path under `/pool`
- **THEN** the statement fails and no file is created

### Requirement: Limits are documented
`docs/mcp.md` SHALL state next to these guarantees where they end: code that the image runs as the database owner can run code the agent changed, with the owner's rights, `BACKUP` over pool files included; and a procedure the agent creates in a schema of the image can reach data through ownership chaining that the image denies to `public`.

#### Scenario: Both limits are named
- **WHEN** a user reads the section on what the login protects against in `docs/mcp.md`
- **THEN** it names owner-run modules with `BACKUP`, and ownership chaining past a `DENY`

### Requirement: Other databases are closed to an agent
The login of an agent branch MUST NOT be able to enter another database, except `master`, `tempdb`, `msdb` and a database that grants `CONNECT` to its `guest` user. The documentation SHALL state that exception.

#### Scenario: Another branch
- **WHEN** branch `pr-142` exists and a connection opened with an agent's string runs `USE [pr-142]`, and then `DROP DATABASE [pr-142]`
- **THEN** both statements fail and `pr-142` is online with its data unchanged

### Requirement: A new branch is closed until it is ready
On create and reset, no login except `sysadmin` and `dbcreator` members SHALL be able to enter the branch's new database until the agent's access is complete. Before that, SqlBranch SHALL check the image's owner-level users on a read-only copy. When one is `guest` or has the SID of a login on the engine that is not `sysadmin`, or the check is not possible, the operation MUST fail with "operation_failed", a hint that names the cause, and an existing branch unchanged.

#### Scenario: Second login during a create
- **WHEN** image `open` grants `CONNECT` and `ALTER` to `guest`, `create_branch` with `image` "open" is held after the attach, and again after the access setup (tested with a step hook), and the login of another agent branch runs `USE` on the new database each time
- **THEN** both attempts fail, and after the create has finished the attempt succeeds

#### Scenario: Second login during a reset
- **WHEN** `reset_branch` on a branch of image `open` is held at the same two points and the login of another agent branch tries to enter the database
- **THEN** both attempts fail

#### Scenario: Image with another owner-level login
- **WHEN** login `app1` exists on the engine, image `shared` has a `db_owner` member with the same SID, `app1` keeps trying to enter and change every new database, and a client calls `create_branch` with `image` "shared"
- **THEN** no change by `app1` succeeds, the call fails with `error.code` "operation_failed" and a hint that names the user, and no database, folder or login is left

#### Scenario: Owner of the image matches a login
- **WHEN** `dbo` in image `shared2` has the SID of login `app1`, and a client calls `create_branch` with `image` "shared2"
- **THEN** the call fails in the same way

#### Scenario: Owner-level login appears before a reset
- **WHEN** login `app1` with the SID of a `db_owner` member of the image was created after the branch, and the branch is reset, with and without `--latest`
- **THEN** the reset fails before the old database is dropped, and the branch keeps its data and the agent's connection string works

### Requirement: Images with their own users and triggers
The agent's access SHALL NOT collide with a user or role of the image. Setting it up can fire the image's database triggers, on the new files and before the agent can connect. When a trigger refuses, the image is read-only, or it does not let the new user connect, `create_branch` MUST remove what it made and fail with "operation_failed" and an `error.hint` that names that cause.

#### Scenario: Name already in the image
- **WHEN** the image's database already has the user name SqlBranch picks first (tested with a fixed name source)
- **THEN** `create_branch` succeeds with another user name, and the image's user is unchanged in the branch

#### Scenario: Trigger that only records
- **WHEN** image `audited` has an enabled database trigger on `CREATE_USER` that writes a row to `dbo.Audit`, and a client calls `create_branch` with `image` "audited"
- **THEN** the call succeeds and `dbo.Audit` in the branch has the new row

#### Scenario: Trigger that refuses
- **WHEN** image `locked` has an enabled database trigger on `CREATE_USER` that rolls back, and a client calls `create_branch` with `image` "locked"
- **THEN** the call fails with `error.code` "operation_failed" and a hint that names database triggers, and no database, folder or login is left

#### Scenario: Read-only image
- **WHEN** the database of image `frozen` is `READ_ONLY` and a client calls `create_branch` with `image` "frozen"
- **THEN** the call fails with `error.code` "operation_failed" and a hint that says the image's database is read-only, and nothing is left

#### Scenario: Image that denies CONNECT
- **WHEN** image `closed` denies `CONNECT` to `public` and a client calls `create_branch` with `image` "closed"
- **THEN** the call fails with `error.code` "operation_failed" and a hint that names `CONNECT`, and nothing is left

### Requirement: The engine password stays out of the tools
The engine password MUST NOT appear in any tool result, protocol message or log line of `sqlbranch mcp`, in plain or encoded form. An agent login's password SHALL appear only in the result of `get_connection_string`, and SqlBranch MUST NOT store it.

#### Scenario: Whole session
- **WHEN** a client calls all five tools and one call fails with an engine error that echoes the engine password (tested with a fake connector)
- **THEN** neither standard output nor standard error contains the engine password

#### Scenario: Reading the credentials fails
- **WHEN** reading the engine credentials fails and Docker's error output holds the credentials file as base64 (tested with a fake runtime, before any password is known to the process)
- **THEN** neither the structured content, the text block nor standard error contains the base64 text or any part of Docker's error output

#### Scenario: Failure while setting the password
- **WHEN** the statement that sets the agent's password fails with an engine error that echoes the statement (tested with a fake connector)
- **THEN** neither standard output nor standard error contains the password

#### Scenario: Connection string is the agent's
- **WHEN** a client calls `get_connection_string`
- **THEN** the user in the string is not `sa`, and the structured content and the text block hold the same string

### Requirement: Error texts hold no raw diagnostics
`error.message`, `error.hint` and `warnings` SHALL be the tool server's own texts, chosen by error code and cause, and hold only values approved for them, such as image names, limits and commands. They MUST NOT contain text from the engine or Docker, or repeat the `handle` argument. `handle` and `connectionString` of a successful result SHALL be returned unchanged.

#### Scenario: Handle is returned whole
- **WHEN** a client calls `create_branch` and then `reset_branch` with `branch.handle` from the structured content, and again with the one from the text block
- **THEN** both resets succeed

#### Scenario: Wrong handle is not repeated
- **WHEN** a client calls `reset_branch` with `handle` "agent-0000000b.0123456789abcdef0123456789abcdef", which belongs to no branch
- **THEN** neither the result nor standard error contains "0123456789abcdef"

### Requirement: Reset an agent branch
`reset_branch` SHALL act as `sqlbranch branch reset <name>` and return `branch.name` and `connectionStringValid`. A connection string SHALL keep working after it, and `connectionStringValid` SHALL be true. The exception is a login that was missing: it SHALL be created again, `connectionStringValid` SHALL be false, and `hint` SHALL tell the agent to call `get_connection_string`.

#### Scenario: Reset keeps the connection string
- **WHEN** the clone mode is `thin` or `copy`, an agent dropped a table in its branch, and a client calls `reset_branch`
- **THEN** `connectionStringValid` is true, and a new connection with the string from before the reset finds the table with the image's rows

#### Scenario: Login was missing
- **WHEN** an administrator dropped the login of the branch and a client calls `reset_branch` and then `get_connection_string`
- **THEN** the reset succeeds with `connectionStringValid` false and a `hint` that names `get_connection_string`, and the returned string works

#### Scenario: Image removed
- **WHEN** image `shop` was removed with `--force` and a client calls `reset_branch` for a branch of it
- **THEN** the result has `error.code` "image_not_found", `error.hint` names `remove_branch` and `create_branch`, the branch keeps its data, and the agent's connection string still works

### Requirement: Remove an agent branch
`remove_branch` SHALL act as `sqlbranch branch rm <name>` and return `branch.name`. Afterwards the database, the files and the login SHALL be gone.

#### Scenario: Remove
- **WHEN** a client calls `remove_branch` while a connection with the agent's string is open
- **THEN** the call succeeds, the branch, its files and its login are gone, and a second `remove_branch` with the same handle has `error.code` "branch_not_found"

### Requirement: Environment problems go to the user
The server SHALL start and list its tools when Docker, the pool or the engine is not ready. A call that needs them SHALL then fail with the CLI's code, and for "not_initialized", "engine_stopped" and "pool_upgrade_required" `error.hint` SHALL tell the agent to ask the user to run the command that fixes it. Each call SHALL check again, so a fixed problem needs no restart of the server.

#### Scenario: Engine stopped, then started
- **WHEN** the engine is stopped, a client calls `create_branch` with `image` "shop", the user runs `sqlbranch engine start`, and the client calls it again
- **THEN** the first result has `error.code` "engine_stopped" and `error.hint` names the user and `sqlbranch engine start`, and the second call succeeds

#### Scenario: Not initialized
- **WHEN** `sqlbranch init` never ran and a client calls `list_images`
- **THEN** the result has `error.code` "not_initialized", and no pool or container is created

#### Scenario: Pool upgraded while serving
- **WHEN** a server is running on a format-1 pool, the user runs `sqlbranch pool upgrade --yes`, and a client then calls `create_branch` with `image` "shop"
- **THEN** the call succeeds and `branch.imageVersion` is not null

### Requirement: Configuration problems are reported per call
When the file given with `--config` is missing or a config file is not valid, the server SHALL still start and list its tools. Each call SHALL then fail with "config_error" and a hint to ask the user to fix the file, and SHALL succeed once it is fixed, without a restart.

#### Scenario: Config file missing, then added
- **WHEN** `sqlbranch mcp --config team.yml` runs, `team.yml` does not exist, a client calls `list_images`, the user adds a valid `team.yml`, and the client calls it again
- **THEN** the first result has `error.code` "config_error", its message names `team.yml`, no Docker command ran for it, and the second call succeeds

#### Scenario: Invalid repository config
- **WHEN** `.sqlbranch.yml` in the server's working directory is not valid YAML and a client calls `create_branch` with `image` "shop"
- **THEN** the result has `error.code` "config_error" and no Docker command runs

### Requirement: Cancelled calls clean up
When a client cancels a call, the server SHALL stop it and send no result for it. A cancelled `create_branch` MUST leave no database, folder or login while the engine can be reached. If the engine cannot be reached, the branch SHALL stay listed with its expiry, so that `branch prune` can remove it. After a cancelled `reset_branch` or `remove_branch` the branch SHALL be either unchanged or fixed by calling the same tool again.

#### Scenario: Cancelled create
- **WHEN** a client cancels `create_branch` while the image's files are being cloned (tested with a fake runtime)
- **THEN** no answer is sent for that call, no `agent-` folder, database or login is left, and the next call is answered

#### Scenario: Engine lost during the cleanup
- **WHEN** `create_branch` is cancelled after the database was attached and every later command to the engine fails (tested with a fake runtime)
- **THEN** the branch's record with its expiry is still in the pool, and `sqlbranch branch prune` after the expiry removes the database, login and folder

#### Scenario: Cancelled reset before the drop
- **WHEN** a client cancels `reset_branch` while the new files are being cloned (tested with a fake runtime)
- **THEN** the branch keeps its data and the agent's connection string still works

#### Scenario: Cancelled reset
- **WHEN** a client cancels `reset_branch` after the old database was dropped (tested with a fake runtime)
- **THEN** `sqlbranch branch list` shows the branch as `broken`, and calling `reset_branch` again makes it `online`

### Requirement: Shutdown cancels running calls
When standard input ends, or the process gets SIGINT or SIGTERM, while a call is running, the server SHALL cancel the call as a client would, finish its cleanup, and exit with code 0. When the cleanup takes longer than 30 seconds, or a second signal arrives, it SHALL exit with code 1 at once. An interrupted create SHALL then be removable by `branch prune` after the expiry, and an interrupted reset repairable by another reset.

#### Scenario: Input ends during a create
- **WHEN** standard input ends while `create_branch` is cloning files (tested with a fake runtime)
- **THEN** the process exits with code 0 and no `agent-` folder, database or login is left

#### Scenario: Interrupt during a create
- **WHEN** the process gets SIGINT while `create_branch` is cloning files on Linux or macOS
- **THEN** the process exits with code 0 and `sqlbranch status` reports no mismatches

#### Scenario: Cleanup hangs
- **WHEN** standard input ends during `create_branch` and the cleanup does not return (tested with a fake runtime and a fake clock)
- **THEN** the process exits with code 1 after 30 seconds, and earlier when it gets SIGINT

### Requirement: A killed create can be cleaned up
The branch's folder SHALL appear in the pool together with its record and expiry, never without them. A server killed at any step SHALL leave nothing that `sqlbranch branch prune` cannot remove, at the latest after the expiry.

#### Scenario: Killed around the first folder
- **WHEN** the process dies before, during and after the step that publishes the branch's folder (tested with a fake runtime that stops the script at each command)
- **THEN** the pool holds no `agent-` folder without a record, and after the expiry `sqlbranch branch prune` leaves no folder, unpublished files, management record or login

#### Scenario: Publishing outlives the session
- **WHEN** the script that publishes the folder is paused, the server is killed and its SQL session ends, `sqlbranch branch prune` runs, and the script goes on (tested with a real script and a pause)
- **THEN** prune skips the name, the branch then appears with its record and expiry, and a prune after the expiry removes it

#### Scenario: Killed while copying
- **WHEN** the clone mode is `copy`, and the server gets SIGKILL while `create_branch` with `ttl` "1m" copies the image's files
- **THEN** `sqlbranch branch list` shows the branch as `broken` with its expiry
- **AND** `sqlbranch branch prune` after the expiry exits with code 0, `sqlbranch status` reports no mismatches, and 30 seconds later the folder has not come back

#### Scenario: Killed after the login was created
- **WHEN** the process dies right after the login was created and before the call was answered (tested with a fake runtime)
- **THEN** `sqlbranch branch prune` after the expiry removes the database, the login and the folder

#### Scenario: Lost session, name used again
- **WHEN** the SQL session is lost while `create_branch` attaches the database, and another command has replaced the branch of that name before the cleanup gets the lock (tested with a fake connector)
- **THEN** the cleanup changes nothing, and the other branch keeps its data

### Requirement: One log line per call
For each tool call the server SHALL write one line to standard error with the tool, the branch name once the handle was found valid, the outcome (`ok`, `cancelled` or the error code) and the time taken. It MUST NOT log arguments or results.

#### Scenario: Log of a create
- **WHEN** `create_branch` succeeds with branch `agent-0000000b`
- **THEN** one line on standard error contains `create_branch`, `agent-0000000b` and `ok`, and the handle is not on standard error

#### Scenario: Log of a refused handle
- **WHEN** a client calls `remove_branch` with the handle of `agent-0000000b` after its last character was changed
- **THEN** the line on standard error contains `remove_branch` and `branch_not_found`, and not `agent-0000000b`
