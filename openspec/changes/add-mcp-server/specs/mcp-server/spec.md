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
The server SHALL offer exactly these tools, in this order: `list_images`, `create_branch`, `get_connection_string`, `remove_branch`. No tool SHALL start, stop or change the engine, or build, change or remove an image, or upgrade the pool.

#### Scenario: Tool list
- **WHEN** a client sends `tools/list` twice
- **THEN** both answers hold the four names in that order

#### Scenario: Unknown tool
- **WHEN** a client calls tool `remove_image`
- **THEN** the answer is a JSON-RPC error with code -32602 and no Docker command runs

### Requirement: Tool hints
Each tool SHALL declare an input schema, an output schema and hints. `list_images` SHALL be read-only. `remove_branch` SHALL be destructive and idempotent. `create_branch` SHALL be neither. `get_connection_string` SHALL be destructive and not idempotent, because it ends the validity of the earlier password. No tool SHALL be marked as open-world.

#### Scenario: Hints in the tool list
- **WHEN** a client sends `tools/list`
- **THEN** `list_images` has `readOnlyHint` true, `remove_branch` and `get_connection_string` have `destructiveHint` true, `create_branch` has `destructiveHint` false, and all four have `openWorldHint` false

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
- **WHEN** a client calls `remove_branch` with no arguments
- **THEN** the result has `error.code` "usage_error" and the message names `handle`

### Requirement: List images
`list_images` SHALL return `images`, one entry for each image whose record can be read and that has a version if the pool needs one, with `name`, `imageVersion`, `sizeBytes`, `builtAt` and `isDefault`. `imageVersion` SHALL be null on a pool that uses format 1. It SHALL NOT return backup paths, URLs or branch names. Any other image SHALL be left out and named in `warnings`. `create_branch` MAY still refuse a listed image for what its database holds.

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
On a pool that uses format 2, an image that an older client wrote after the upgrade and that has no version yet MUST NOT be given one by a tool. `list_images` SHALL leave it out, with a warning that names it and the hint below. `create_branch` MUST fail with `error.code` "operation_failed" and an `error.hint` to ask the user to create a branch from it once with `sqlbranch branch create`.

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

### Requirement: Tools do not clean up
No tool SHALL remove a branch other than the one whose handle it was given, and the server SHALL remove nothing when it starts or exits. An expired agent branch SHALL keep working until `sqlbranch branch prune` or `remove_branch` removes it. The description of `create_branch` SHALL tell the agent to call `remove_branch` when it is done.

#### Scenario: Create leaves expired branches alone
- **WHEN** expired agent branch `agent-0000000a` exists and a client calls `create_branch` with `image` "shop"
- **THEN** the call succeeds and `agent-0000000a` still exists

#### Scenario: Expired but not pruned
- **WHEN** an agent branch has expired, no prune has run, and a client calls `get_connection_string` with its handle
- **THEN** the call succeeds and the string works

### Requirement: Only the handle gives access
`get_connection_string` and `remove_branch` SHALL take one argument, `handle`, and SHALL act only when it belongs to an agent branch that exists. Otherwise they MUST change nothing and fail with "branch_not_found" and the same message, whether the branch is absent, was not made by this server command, or the handle is wrong. The check MUST hold until the action ends.

#### Scenario: Branch made with the CLI
- **WHEN** branch `pr-142` was created with `sqlbranch branch create` and a client calls `remove_branch` with `handle` "pr-142"
- **THEN** the result has `error.code` "branch_not_found" and `pr-142` is online with its data unchanged

#### Scenario: Right name, wrong secret
- **WHEN** a client calls `remove_branch` with the handle of agent branch `agent-0000000b` after its last character was changed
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
When another command holds the branch, `get_connection_string` and `remove_branch` SHALL retry for up to 10 seconds. If it is still held they MUST change nothing and fail with "operation_failed". That failure, a busy image and "catalog_busy" SHALL carry an `error.hint` to try again. A busy branch MAY be reported before the handle is checked.

#### Scenario: Short hold
- **WHEN** another command holds branch `agent-0000000b` for 3 seconds (tested with a fake clock) and a client calls `remove_branch` with its handle
- **THEN** the call succeeds

#### Scenario: Long hold
- **WHEN** another command holds branch `agent-0000000b` for 11 seconds (tested with a fake clock) and a client calls `remove_branch` with its handle
- **THEN** the call fails at the 10-second mark with `error.code` "operation_failed", `error.hint` says to try again, and the branch is unchanged

### Requirement: Handles outlive the server and are not stored
A handle SHALL work from any `sqlbranch mcp` process that uses the same pool, for as long as the branch exists. It SHALL contain at least 128 random bits. SqlBranch MUST NOT store the handle or print it in a log or in any CLI output; it SHALL store only a hash. Agent branches SHALL carry the label `sqlbranch.owner` with value `mcp`.

#### Scenario: Server restart
- **WHEN** a client creates a branch, the server exits, and a new `sqlbranch mcp` process gets `get_connection_string` with the same handle
- **THEN** the call succeeds and the string works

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
`get_connection_string` SHALL check that the login can really connect to the branch, and when the branch cannot be used it MUST fail without changing the password. The code SHALL be "pool_upgrade_required" during an unfinished pool upgrade and "operation_failed" otherwise. `error.hint` SHALL name the user when the database is offline or a foreign login has the name, and otherwise `remove_branch` and `create_branch`.

#### Scenario: Database is gone
- **WHEN** the branch's database was dropped by a user and a client calls `get_connection_string`
- **THEN** the result has `error.code` "operation_failed" and `error.hint` names `remove_branch` and `create_branch`

#### Scenario: Branch reset by an old client
- **WHEN** SqlBranch 0.2.2 reset the branch (tested by removing the login's database user) and a client calls `get_connection_string` and then `remove_branch`
- **THEN** the first call fails with `error.code` "operation_failed" and a hint that names `remove_branch` and `create_branch`, and the second removes the branch and its login

#### Scenario: User exists but may not connect
- **WHEN** the database has the login's user, and an administrator ran `DENY CONNECT` for that user
- **THEN** `get_connection_string` fails with `error.code` "operation_failed" and `error.hint` names `remove_branch` and `create_branch`, and the password is unchanged: after `GRANT CONNECT` for that user, the earlier string works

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
`docs/mcp.md` SHALL state next to these guarantees where they end: code that the image runs as the database owner can run code the agent changed, with the owner's rights, `BACKUP` over pool files included; a procedure the agent creates can reach data through ownership chaining that the image denies to `public`; and an event notification in the image can run its code as the database owner, never as `sysadmin`, once the branch is open.

#### Scenario: The limits are named
- **WHEN** a user reads the section on what the login protects against in `docs/mcp.md`
- **THEN** it names owner-run modules with `BACKUP`, ownership chaining past a `DENY`, and event notifications

### Requirement: Other databases are closed to an agent
The login of an agent branch MUST NOT be able to enter another database, except `master`, `tempdb`, `msdb`, a database that grants `CONNECT` to its `guest` user or has `guest` in `db_owner`, and a database that holds this agent's user, such as an ordinary branch of an image made from a backup of the agent's branch. `docs/mcp.md` SHALL state these exceptions.

#### Scenario: Another branch
- **WHEN** branch `pr-142` exists and a connection opened with an agent's string runs `USE [pr-142]`, and then `DROP DATABASE [pr-142]`
- **THEN** both statements fail and `pr-142` is online with its data unchanged

### Requirement: Added logins stop a create
`create_branch` MUST fail with "operation_failed", name the logins, and leave nothing while the engine has, also just before the attach, an added login: one, of any type that can connect, that is not a member of `sysadmin`, not SQL Server's own, and not made by SqlBranch for an agent branch or a running image build. `error.hint` SHALL say to ask the user to remove them. A name that looks like SqlBranch's MUST NOT be enough. `list_images` and `sqlbranch branch create` SHALL still work.

#### Scenario: Added login
- **WHEN** an administrator created login `app1`, and a client calls `list_images` and then `create_branch` with `image` "shop"
- **THEN** the first call succeeds, and the second fails with `error.code` "operation_failed", a message that names `app1` and a hint to ask the user to remove it
- **AND** no database, folder or login was created, and `sqlbranch branch create dev1 --from shop` exits with code 0

#### Scenario: Login added during the copy
- **WHEN** login `app1` is created while `create_branch` clones files (tested with a step hook)
- **THEN** the call fails in the same way before any database is attached, and no database, folder or login of the branch is left

#### Scenario: Windows and external logins
- **WHEN** the engine has a Windows group or an external login that is not in `sysadmin` (tested with a fake connector) and a client calls `create_branch` with `image` "shop"
- **THEN** the call fails in the same way and names it

#### Scenario: Name like SqlBranch's
- **WHEN** an administrator created logins `sqlbranch_build_0123456789ab` and `sqlbranch_mcp_agent-0000000d`, no such build runs and no such agent branch was made
- **THEN** `create_branch` fails in the same way and names both
- **AND** for the build login `error.hint` names `sqlbranch status` and says to remove the leftover database first, then the login

#### Scenario: Added administrator
- **WHEN** an administrator created login `ops1`, added it to `sysadmin`, and a client calls `create_branch` with `image` "shop"
- **THEN** the call succeeds

#### Scenario: Logins of SqlBranch
- **WHEN** another agent branch exists, `sqlbranch image build` is running a SQL script or a BACPAC import, and a client calls `create_branch` with `image` "shop"
- **THEN** the call succeeds

### Requirement: Contained database authentication stops a create
`create_branch` MUST fail with "operation_failed", name the option, and leave nothing while the engine option `contained database authentication` is on, because users inside an image can then connect without a login. `error.hint` SHALL say to ask the user to turn it off.

#### Scenario: Option turned on
- **WHEN** an administrator turned `contained database authentication` on and a client calls `create_branch` with `image` "shop"
- **THEN** the call fails with `error.code` "operation_failed" and a message that contains "contained database authentication", and no database, folder or login was created
- **AND** `sqlbranch branch create dev1 --from shop` exits with code 0

### Requirement: No one else has changed a branch that is handed out
Until SqlBranch opens a branch that `create_branch` returns, no login of another agent or of an image build SHALL have changed its data, schema or permissions. A branch whose setup failed or was interrupted SHALL never be handed out.

#### Scenario: Guest may connect
- **WHEN** image `open` grants `CONNECT` to `guest`, and the login of another agent branch tries in a loop, from before the attach until `create_branch` has finished, to insert a row, create a table, a user and a trigger, and grant a permission in the new database
- **THEN** every attempt fails, the create succeeds, and the branch has the image's rows, objects and permissions, plus the agent's own user

#### Scenario: Program keeps reconnecting during the setup
- **WHEN** image `guestowner` has `guest` in `db_owner`, and another agent's login reconnects to the new database without a pause from the attach on
- **THEN** SqlBranch waits at most 10 seconds to take the database, and the call fails with `error.code` "operation_failed" and returns no handle
- **AND** when that login also blocks the removal, the branch stays listed as `broken` for a later `branch prune`

#### Scenario: Guest owns the database
- **WHEN** image `guestowner` has `guest` in `db_owner`, and the login of another agent branch makes the same attempts while a client calls `create_branch` with `image` "guestowner"
- **THEN** every attempt fails, the call fails with `error.code` "operation_failed", and no database, folder or login of the branch is left
- **AND** `error.hint` names `guest`

#### Scenario: Guest owner takes the database away
- **WHEN** the other login of the scenario above sets the new database to single user, takes it offline or drops it before the check
- **THEN** the call fails with `error.code` "operation_failed" and a hint to try again or ask the user to check the image, and no database, folder or login of the branch is left

#### Scenario: Connection lost during the setup
- **WHEN** image `open` also grants `INSERT` on `dbo.Item` to `public`, and the connection that prepares the database is ended after the attach, after taking the database, after making it writable, and halfway through the access setup (tested with a step hook), while another agent's login keeps trying to enter and insert
- **THEN** each time the call fails and returns no handle, and no database, folder or login of the branch is left

#### Scenario: Answer to the opening is lost
- **WHEN** the database was opened but the engine's answer never arrived (tested with a fake connector)
- **THEN** the call fails and returns no handle, and no database, folder or login of the branch is left

### Requirement: What others can do before that is documented
`docs/mcp.md` SHALL say plainly that, when `guest` is in `db_owner` in the image, another agent may on every attempt read the new branch, change its settings, take it offline or delete it before SqlBranch refuses the image; and that, after a lost connection, another login may write what the image allows `public` or `guest` into an unfinished branch, which is never handed out.

#### Scenario: Both are named
- **WHEN** a user reads the section on what the login protects against in `docs/mcp.md`
- **THEN** it names `guest` in `db_owner` and what another agent may then do, and writes into an unfinished branch

### Requirement: A failed create that cannot be removed stays listed
When the database or login of a failed or cancelled `create_branch` cannot be removed within 30 seconds, the branch SHALL stay listed as `broken` with its expiry, and what is left SHALL stay for a later `branch prune`. A call that is still answered MUST then fail with "operation_failed", name the branch, and say to ask the user to run `sqlbranch branch prune` after the expiry. Wherever a create is said to leave nothing, that holds only when both are removed in time.

#### Scenario: Removal runs out of time
- **WHEN** `create_branch` with `ttl` "1m" fails in the setup, and the database cannot be dropped for 30 seconds (tested with a fake connector and a fake clock)
- **THEN** the call fails with `error.code` "operation_failed", names the branch and returns no handle, and `sqlbranch branch list` shows the branch as `broken`
- **AND** `sqlbranch branch prune` after the expiry, when the database can be dropped again, removes the branch and exits with code 0

### Requirement: Images that give others access are refused
`create_branch` MUST fail with "operation_failed", name what it found, and leave nothing when the image's database has a user with the SID of a login on this engine that is not `sysadmin`, whatever its roles; gives `guest` a role or any permission beyond `CONNECT`; or gives `public` `CONTROL`, `ALTER`, `TAKE OWNERSHIP` or `IMPERSONATE`, or a database-wide `ALTER ANY` or `CREATE`. `error.hint` SHALL say what to change before the image is built again.

#### Scenario: Image from a live agent's branch
- **WHEN** image `fromagent` was built from a backup of agent branch `agent-0000000b`, which still exists, and a client calls `create_branch` with `image` "fromagent"
- **THEN** the call fails with `error.code` "operation_failed", and `error.hint` says to remove the branch `agent-0000000b`, or to drop the user and build the image again
- **AND** after `sqlbranch branch rm agent-0000000b` the same call succeeds

#### Scenario: Guest with a role or a permission
- **WHEN** an image has `guest` in `db_datawriter`, in a role nested in `db_owner`, or with `INSERT` on a table, and a client calls `create_branch` with it
- **THEN** the call fails with `error.code` "operation_failed" and a message that names `guest` and the role or permission, and nothing is left

#### Scenario: Public with control
- **WHEN** an image grants `CONTROL` to `public` and a client calls `create_branch` with it
- **THEN** the call fails in the same way and names `public` and `CONTROL`
- **AND** `sqlbranch branch create dev1 --from` with that image exits with code 0

### Requirement: Pools and images the setup cannot use
`create_branch` MUST fail with "operation_failed" and leave nothing on a pool that ignores file modes, before it attaches a database, and with an image whose files need a version upgrade on this engine or have no log. `error.hint` SHALL say to use the managed pool in the first case and to build the image again on this engine in the second. `sqlbranch branch create` SHALL still work.

#### Scenario: Folder shared from macOS
- **WHEN** the pool is a plain folder shared from macOS, the clone mode is `copy`, and a client calls `create_branch` with `image` "shop"
- **THEN** the call fails with `error.code` "operation_failed" and a hint that names the managed pool, and no database was attached and no folder is left
- **AND** `sqlbranch branch create dev1 --from shop` exits with code 0

#### Scenario: Image from an older SQL Server
- **WHEN** image `old2022` was built on SQL Server 2022, the engine runs SQL Server 2025, and a client calls `create_branch` with `image` "old2022"
- **THEN** the call fails with `error.code` "operation_failed" and a hint to build the image again on this engine, and nothing is left

### Requirement: Images with their own users and triggers
The agent's access SHALL NOT collide with a user or role of the image. The image's database triggers SHALL NOT fire while SqlBranch sets up the branch, and SHALL afterwards be enabled or disabled as in the image. The recovery model, page verify and query store settings SHALL be the image's. When the image does not let the new user connect, `create_branch` MUST leave nothing and fail with "operation_failed" and an `error.hint` that names `CONNECT`.

#### Scenario: Name already in the image
- **WHEN** the image's database already has the user name SqlBranch picks first (tested with a fixed name source)
- **THEN** `create_branch` succeeds with another user name, and the image's user is unchanged in the branch

#### Scenario: Image with triggers
- **WHEN** image `audited` has an enabled database trigger on `CREATE_USER` that writes to `dbo.Audit`, an enabled one named `a]b` that rolls back, and a disabled one, and a client calls `create_branch` with `image` "audited"
- **THEN** the call succeeds, `dbo.Audit` in the branch has no new row, and the first two triggers are enabled and the third is disabled

#### Scenario: Read-only image
- **WHEN** image `frozen` was built from a backup of a `READ_ONLY` database and a client calls `create_branch` with `image` "frozen"
- **THEN** the call succeeds, the agent can create a table in the branch, and the image is unchanged

#### Scenario: Image that denies CONNECT
- **WHEN** image `closed` denies `CONNECT` to `public` and a client calls `create_branch` with `image` "closed"
- **THEN** the call fails with `error.code` "operation_failed" and a hint that names `CONNECT`, and nothing is left

### Requirement: The engine password stays out of the tools
The engine password MUST NOT appear in any tool result, protocol message or log line of `sqlbranch mcp`, in plain or encoded form. An agent login's password SHALL appear only in the result of `get_connection_string`, and SqlBranch MUST NOT store it.

#### Scenario: Whole session
- **WHEN** a client calls all four tools and one call fails with an engine error that echoes the engine password (tested with a fake connector)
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
`error.message`, `error.hint` and `warnings` SHALL be the tool server's own texts, chosen by error code and cause, and hold only values approved for them, such as image names, limits, commands, names of logins and agent branches, and the roles and permissions a check found. They MUST NOT contain text from the engine or Docker, or repeat the `handle` argument. `handle` and `connectionString` of a successful result SHALL be returned unchanged.

#### Scenario: Handle is returned whole
- **WHEN** a client calls `create_branch` and then `get_connection_string` with `branch.handle` from the structured content, and again with the one from the text block
- **THEN** both calls succeed

#### Scenario: Wrong handle is not repeated
- **WHEN** a client calls `remove_branch` with `handle` "agent-0000000b.0123456789abcdef0123456789abcdef", which belongs to no branch
- **THEN** neither the result nor standard error contains "0123456789abcdef"

### Requirement: Remove an agent branch
`remove_branch` SHALL act as `sqlbranch branch rm <name>` and return `branch.name`. Afterwards the database, the files and the login SHALL be gone.

#### Scenario: Remove
- **WHEN** a client calls `remove_branch` while a connection with the agent's string is open
- **THEN** the call succeeds, the branch, its files and its login are gone, and a second `remove_branch` with the same handle has `error.code` "branch_not_found"

#### Scenario: Database is held too long
- **WHEN** the database cannot be dropped for 30 seconds (tested with a fake connector and a fake clock), a client calls `remove_branch`, and calls it again once the database can be dropped
- **THEN** the first call fails with `error.code` "operation_failed" and a hint to try again, and the second succeeds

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
When a client cancels a call, the server SHALL stop it and send no result for it. A cancelled `create_branch` MUST leave no database, folder or login when a running copy ends within 10 seconds and the database can be removed within 30. If not, or if the engine cannot be reached, the branch SHALL stay listed with its expiry, so that a later `branch prune` can remove it. After a cancelled `remove_branch` the branch SHALL be unchanged, removable by calling it again, or gone.

#### Scenario: Cancelled create
- **WHEN** a client cancels `create_branch` while the image's files are being cloned, and the copy ends 3 seconds later (tested with a fake runtime and a fake clock)
- **THEN** no answer is sent for that call, no `agent-` folder, database or login is left, and the next call is answered

#### Scenario: Copy goes on after the cancel
- **WHEN** a client cancels `create_branch` while the image's files are being cloned, and the copy is still running after 10 seconds (tested with a real script that is paused)
- **THEN** the branch stays listed as `broken` with its expiry, and `sqlbranch branch prune` after the expiry exits with code 0 and lists it in `skipped` while the copy runs
- **AND** once the copy has ended, the next `sqlbranch branch prune` removes the branch

#### Scenario: Engine lost during the cleanup
- **WHEN** `create_branch` is cancelled after the database was attached and every later command to the engine fails (tested with a fake runtime)
- **THEN** the branch's record with its expiry is still in the pool, and `sqlbranch branch prune` after the expiry removes the database, login and folder

### Requirement: Shutdown cancels running calls
When standard input ends, or the process gets SIGINT or SIGTERM, while a call is running, the server SHALL cancel the call as a client would, finish its cleanup, and exit with code 0. When the cleanup takes longer than 45 seconds, or a second signal arrives, it SHALL exit with code 1 at once. What is left SHALL then be removable by `branch prune` after the expiry.

#### Scenario: Input ends during a create
- **WHEN** standard input ends while `create_branch` is cloning files, and the copy ends 3 seconds later (tested with a fake runtime and a fake clock)
- **THEN** the process exits with code 0 and no `agent-` folder, database or login is left

#### Scenario: Interrupt during a create
- **WHEN** the clone mode is `thin` and the process gets SIGINT while `create_branch` is cloning files on Linux or macOS
- **THEN** the process exits with code 0 and `sqlbranch status` reports no mismatches

#### Scenario: Cleanup hangs
- **WHEN** standard input ends during `create_branch` and the cleanup does not return (tested with a fake runtime and a fake clock)
- **THEN** the process exits with code 1 after 45 seconds, and earlier when it gets SIGINT

### Requirement: A killed create can be cleaned up
The branch's folder SHALL appear in the pool together with its record and expiry, never without them. A server killed at any step SHALL leave nothing that `sqlbranch branch prune` cannot remove, once the expiry has passed and no copy for that branch is still running in the engine.

#### Scenario: Killed around the first folder
- **WHEN** the process dies before, during and after the step that publishes the branch's folder (tested with a fake runtime that stops the script at each command)
- **THEN** the pool holds no `agent-` folder without a record, and after the expiry `sqlbranch branch prune` leaves no folder, unpublished files, management record or login

#### Scenario: Publishing outlives the session
- **WHEN** the script that publishes the folder is paused, the server is killed and its SQL session ends, `sqlbranch branch prune` runs, and the script goes on (tested with a real script and a pause)
- **THEN** prune lists the name in `skipped`, the branch then appears with its record and expiry, and a prune after the expiry removes it

#### Scenario: Script starts too late
- **WHEN** the script that claims a name, publishes the folder, clones files, deletes files or finishes an attempt starts only after `sqlbranch branch prune` or a new create has claimed the same name (tested with real scripts)
- **THEN** it changes nothing, no command reports it as success, and the new branch keeps its files

#### Scenario: Killed while copying
- **WHEN** the clone mode is `copy`, and the server gets SIGKILL while `create_branch` with `ttl` "1m" copies the image's files
- **THEN** `sqlbranch branch list` shows the branch as `broken` with its expiry
- **AND** `sqlbranch branch prune` after the expiry lists it in `skipped` while the copy runs, removes it once the copy has ended, and then `sqlbranch status` reports no mismatches

#### Scenario: Killed after the login was created
- **WHEN** the process dies right after the login was created and before the call was answered (tested with a fake runtime)
- **THEN** `sqlbranch branch prune` after the expiry removes the database, the login and the folder

#### Scenario: Killed within the last step
- **WHEN** the process dies between any two writes of the step that marks the new branch ready (tested with a fake runtime and a real script that is stopped there)
- **THEN** `sqlbranch branch list` shows the branch as `broken` with its expiry, and `sqlbranch branch prune` after the expiry removes it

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
