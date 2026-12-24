# Spec Delta

## Purpose
Lets an AI agent create and use its own short-lived branches through Model
Context Protocol tools, without the engine password and without reach into
the engine, the images or anyone else's branches.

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
Each tool SHALL declare an input schema, an output schema and hints. `list_images` SHALL be read-only. `reset_branch` and `remove_branch` SHALL be destructive and idempotent. `create_branch` and `get_connection_string` SHALL be neither read-only, destructive nor idempotent. No tool SHALL be marked as open-world.

#### Scenario: Hints in the tool list
- **WHEN** a client sends `tools/list`
- **THEN** `list_images` has `readOnlyHint` true, `remove_branch` has `destructiveHint` true, `create_branch` has `destructiveHint` false, and all five have `openWorldHint` false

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
`list_images` SHALL return `images`, one entry for each image a branch can be created from, with `name`, `imageVersion`, `sizeBytes`, `builtAt` and `isDefault`. `imageVersion` SHALL be null on a pool that uses format 1. It SHALL NOT return backup paths, URLs or branch names. An image whose catalog cannot be read SHALL be left out and named in `warnings`.

#### Scenario: Default image on a format-2 pool
- **WHEN** the pool uses format 2, `defaultImage` is `shop`, and images `shop` (current version `shop@20261201T090000000Z`) and `crm` exist
- **THEN** `list_images` returns `shop` with `imageVersion` "shop@20261201T090000000Z" and `isDefault` true, and `crm` with `isDefault` false

#### Scenario: Format-1 pool
- **WHEN** the pool uses format 1 and image `shop` exists
- **THEN** `list_images` returns `shop` with `imageVersion` null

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
- **WHEN** the first name the server picks belongs to another branch (tested with a fixed name source)
- **THEN** `create_branch` succeeds with a different name and the other branch is unchanged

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

### Requirement: Expired agent branches are removed on create
Before it creates a branch, `create_branch` SHALL remove expired agent branches, whichever server created them, and no other branch. A failure to remove one SHALL be logged and MUST NOT fail the create. The server SHALL remove nothing when it starts or exits, and an expired branch SHALL keep working until it is removed.

#### Scenario: Cleanup on create
- **WHEN** expired agent branch `agent-0000000a`, unexpired agent branch `agent-0000000b`, expired testing-library branch `t-old` and ordinary branch `dev1` exist, and a client calls `create_branch` with `image` "shop"
- **THEN** the call succeeds, `agent-0000000a` is gone, and the other three still exist

#### Scenario: Cleanup fails
- **WHEN** deleting the folder of expired agent branch `agent-0000000a` fails and a client calls `create_branch` with `image` "shop"
- **THEN** the call succeeds and standard error names `agent-0000000a`

### Requirement: Only the handle gives access
`get_connection_string`, `reset_branch` and `remove_branch` SHALL take one argument, `handle`, and SHALL act only when it belongs to an agent branch that exists. Otherwise they MUST change nothing and fail with "branch_not_found" and the same message, whether the branch is absent, was not made by this server command, or the handle is wrong. The check MUST hold until the action ends.

#### Scenario: Branch made with the CLI
- **WHEN** branch `pr-142` was created with `sqlbranch branch create` and a client calls `remove_branch` with `handle` "pr-142"
- **THEN** the result has `error.code` "branch_not_found" and `pr-142` is online with its data unchanged

#### Scenario: Right name, wrong secret
- **WHEN** a client calls `reset_branch` with the handle of agent branch `agent-0000000b` after its last character was changed
- **THEN** the result has `error.code` "branch_not_found", its message equals the message for a branch that does not exist, and the branch keeps its data

#### Scenario: Image or system database
- **WHEN** a client calls `remove_branch` with `handle` "shop" (an image) and then "master"
- **THEN** both results have `error.code` "branch_not_found", and image `shop` still exists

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
`get_connection_string` SHALL return `connectionString`, `server`, `database` and `user` for a login that belongs to that branch only, and SHALL set a new password on every call. The string from an earlier call SHALL stop working for new connections; connections already open SHALL stay open.

#### Scenario: Connect
- **WHEN** a client calls `get_connection_string` with the handle of a branch of image `shop`
- **THEN** a connection opened with the string is in the branch's database, reads the image's rows, and can create a table

#### Scenario: Second call
- **WHEN** a client calls `get_connection_string` twice with the same handle and a connection from the first string is open
- **THEN** a new connection with the second string succeeds, one with the first string fails to log in, and the open connection still answers a query

#### Scenario: Branch reset by an old client
- **WHEN** the branch's login does not own its database, as after a reset by SqlBranch 0.2.2
- **THEN** `get_connection_string` fails with `error.code` "operation_failed", its message names `reset_branch`, and it succeeds again after `reset_branch`

### Requirement: Agent logins reach one database
The login of an agent branch SHALL own its branch's database and have no server permission beyond `public`. It MUST NOT be able to read, change or drop another database, except through access that database gives to `guest`, or to create a database.

#### Scenario: Another branch
- **WHEN** branch `pr-142` exists and a connection opened with an agent's string runs `USE [pr-142]`, and then `DROP DATABASE [pr-142]`
- **THEN** both statements fail and `pr-142` is online with its data unchanged

#### Scenario: New database
- **WHEN** a connection opened with an agent's string runs `CREATE DATABASE other`
- **THEN** the statement fails and no database `other` exists

#### Scenario: Not an administrator
- **WHEN** a connection opened with an agent's string runs `SELECT IS_SRVROLEMEMBER('sysadmin')`
- **THEN** the result is 0

### Requirement: Warn about databases open to guest
When another online database on the engine grants `CONNECT` to `guest`, `create_branch` SHALL still succeed and SHALL name that database in `warnings`, because the agent's login can enter it.

#### Scenario: Guest-enabled branch
- **WHEN** branch `pr-142` comes from an image whose source database had `guest` enabled, and a client calls `create_branch` with `image` "crm"
- **THEN** the call succeeds and `warnings` has an entry that names `pr-142` and `guest`

### Requirement: Images with ownership triggers are refused
When the image's database has an enabled database trigger that fires on ownership changes, `create_branch` MUST fail with `error.code` "ddl_trigger", name the trigger, and leave no branch, folder or login behind.

#### Scenario: Audit trigger in the image
- **WHEN** image `audited` holds the enabled database trigger `trg_audit` on `DDL_DATABASE_LEVEL_EVENTS`, and a client calls `create_branch` with `image` "audited"
- **THEN** the result has `error.code` "ddl_trigger" and names `trg_audit`
- **AND** `sqlbranch status` reports no mismatches and no login for the branch exists on the engine

### Requirement: The engine password stays out of the tools
The engine password MUST NOT appear in any tool result, protocol message or log line of `sqlbranch mcp`. The password of an agent's login SHALL appear only in the result of `get_connection_string`, and SqlBranch MUST NOT store it. A failure text that holds either MUST show `***` instead.

#### Scenario: Whole session
- **WHEN** a client calls all five tools and one call fails with an error text that echoes the engine password (tested with a fake connector)
- **THEN** neither standard output nor standard error contains the engine password, and the failure's message contains `***`

#### Scenario: Agent password in the log
- **WHEN** a client calls `get_connection_string`
- **THEN** standard error contains neither the password nor the handle

### Requirement: Reset and remove an agent branch
`reset_branch` SHALL act as `sqlbranch branch reset <name>` and `remove_branch` as `sqlbranch branch rm <name>`, each returning `branch.name`. A connection string SHALL keep working after `reset_branch`. When the image version of a branch is gone, `reset_branch` SHALL fail with "image_not_found" and tell the agent to use `remove_branch` and `create_branch`.

#### Scenario: Reset keeps the connection string
- **WHEN** the clone mode is `thin` or `copy`, an agent dropped a table in its branch, and a client calls `reset_branch`
- **THEN** a new connection with the string from before the reset succeeds and finds the table with the image's rows

#### Scenario: Remove
- **WHEN** a client calls `remove_branch` while a connection with the agent's string is open
- **THEN** the call succeeds, the branch, its files and its login are gone, and a second `remove_branch` with the same handle has `error.code` "branch_not_found"

#### Scenario: Agent dropped its own database
- **WHEN** the agent ran `DROP DATABASE` on its own branch and a client calls `reset_branch`
- **THEN** the call succeeds and a new connection with the earlier string reads the image's rows

#### Scenario: Image removed
- **WHEN** image `shop` was removed with `--force` and a client calls `reset_branch` for a branch of it
- **THEN** the result has `error.code` "image_not_found", `error.hint` names `remove_branch` and `create_branch`, and the branch keeps its data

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

### Requirement: Cancelled calls clean up
When a client cancels a call, the server SHALL stop it and send no result for it. A cancelled `create_branch` MUST leave no database, folder or login. After a cancelled `reset_branch` or `remove_branch` the branch SHALL be either unchanged or fixed by calling the same tool again.

#### Scenario: Cancelled create
- **WHEN** a client cancels `create_branch` while the image's files are being cloned (tested with a fake runtime)
- **THEN** no answer is sent for that call, no `agent-` folder, database or login is left, and the next call is answered

#### Scenario: Cancelled reset
- **WHEN** a client cancels `reset_branch` after the old database was dropped (tested with a fake runtime)
- **THEN** `sqlbranch branch list` shows the branch as `broken`, and calling `reset_branch` again makes it `online`

### Requirement: Shutdown cancels running calls
When standard input ends, or the process gets SIGINT or SIGTERM, while a call is running, the server SHALL cancel the call as a client would, finish its cleanup, and exit with code 0.

#### Scenario: Input ends during a create
- **WHEN** standard input ends while `create_branch` is cloning files (tested with a fake runtime)
- **THEN** the process exits with code 0 and no `agent-` folder, database or login is left

#### Scenario: Interrupt during a create
- **WHEN** the process gets SIGINT while `create_branch` is cloning files on Linux or macOS
- **THEN** the process exits with code 0 and `sqlbranch status` reports no mismatches

### Requirement: One log line per call
For each tool call the server SHALL write one line to standard error with the tool, the branch name when known, the outcome (`ok`, `cancelled` or the error code) and the time taken. It MUST NOT log arguments or results.

#### Scenario: Log of a create
- **WHEN** `create_branch` succeeds with branch `agent-0000000b`
- **THEN** one line on standard error contains `create_branch`, `agent-0000000b` and `ok`, and the handle is not on standard error
