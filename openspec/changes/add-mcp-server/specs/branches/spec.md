# Spec Delta

## ADDED Requirements

### Requirement: Agent branches cannot be reset
`branch reset`, with or without `--latest`, MUST refuse a branch created by `sqlbranch mcp` before it changes anything, exit with code 1 and `error.code` "operation_failed", and say to create a new branch instead. On a pool that uses format 1, `--latest` SHALL still exit with code 3 and "pool_upgrade_required".

#### Scenario: Person resets an agent's branch
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, a session with the agent's string is open, and the user runs `sqlbranch branch reset agent-0000000b`, and then the same with `--latest`
- **THEN** both exit with code 1 and `error.code` "operation_failed", the message says to create a new branch, the branch keeps its data, and the open session still answers a query

#### Scenario: Latest on a format-1 pool
- **WHEN** the pool uses format 1 and the user runs `sqlbranch branch reset agent-0000000b --latest`
- **THEN** the command exits with code 3, `error.code` is "pool_upgrade_required", and the branch keeps its data

### Requirement: Names of unfinished agent creates are taken
`branch create` SHALL fail at once with `error.code` "branch_exists" and create nothing when files of an agent branch with that name are still being written, or when a killed `create_branch` left the name claimed. In the second case the message SHALL name `sqlbranch branch prune`, which frees the name.

#### Scenario: Copy of a killed create still runs
- **WHEN** a script that writes files for `agent-0000000e` is still running after its server was killed (tested with a real script that is paused) and the user runs `sqlbranch branch create agent-0000000e --from shop`
- **THEN** the command exits with code 1 without waiting, and `error.code` is "branch_exists"

#### Scenario: Name left claimed
- **WHEN** `create_branch` was killed after it claimed `agent-0000000e` and before the branch appeared, and the user runs `sqlbranch branch create agent-0000000e --from shop`, then `sqlbranch branch prune`, then the create again
- **THEN** the first create exits with code 1 and `error.code` "branch_exists", and the second exits with code 0

### Requirement: Removing an agent branch removes its login
`branch rm` and `branch prune` SHALL remove the database and login of an agent branch before its record. When the login cannot be removed, the command MUST exit with code 1, name the login and keep the record, so that running it again finishes the removal. SqlBranch MUST NOT change or remove a login unless its own management record, kept outside the branch's folder, holds the same name and the same full SID.

#### Scenario: Prune an expired agent branch
- **WHEN** the clone mode is `thin` or `copy`, agent branch `agent-0000000a` has expired, a connection with the agent's string is open, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0, reports `agent-0000000a` as removed, and a new connection with the agent's string fails to log in
- **AND** no login for `agent-0000000a` exists on the engine

#### Scenario: Login cannot be dropped
- **WHEN** dropping the login of `agent-0000000b` fails once (tested with a fake connector) and the user runs `sqlbranch branch rm agent-0000000b` twice
- **THEN** the first run exits with code 1, names the login, and `sqlbranch branch list` still shows the branch
- **AND** the second run exits with code 0 and leaves no login, record or folder

#### Scenario: Another login has the name
- **WHEN** an administrator replaced the login of `agent-0000000b` with one of the same name, and the user runs `sqlbranch branch rm agent-0000000b`
- **THEN** the command exits with code 0, warns that it left the login alone, and that login still exists and is enabled

#### Scenario: Ordinary branch
- **WHEN** the user runs `sqlbranch branch rm dev1` for a branch created with `branch create`
- **THEN** no login is changed or removed

### Requirement: Agent branches can be removed while someone holds them
`branch rm`, `branch prune` and `remove_branch` SHALL remove an agent branch also when another login holds its database in single-user mode or keeps trying to enter it, and when its database is offline or was renamed. They SHALL end only sessions that use that database.

#### Scenario: Another login holds the database
- **WHEN** a `create_branch` was killed while its database was in single-user mode, another agent's login entered that database and stays in it, and the user runs `sqlbranch branch rm` with that branch's name
- **THEN** the command exits with code 0, and the database, folder and login of the branch are gone
- **AND** a session of the other login in its own branch still answers a query

### Requirement: Prune removes leftover agent logins
`branch prune` SHALL also drop the login of an agent branch that is gone, and list it in `removedLogins` in the JSON document. It SHALL do so only when the management record holds the same name and the same full SID, and, while it holds the branch's lock, there is no branch record, folder or database of that name. A record it cannot read counts as present.

#### Scenario: Branch removed by an old client
- **WHEN** SqlBranch 0.2.2 removed agent branch `agent-0000000c` and left its login (tested by deleting the branch without its login), and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 0, `removed` is empty, and `removedLogins` lists the login

#### Scenario: Record lost, database still attached
- **WHEN** `branch.json` of agent branch `agent-0000000c` was deleted and its database is attached, and the user runs `sqlbranch branch prune`
- **THEN** the login is not changed, a warning names it, and a connection with the agent's string still works

#### Scenario: Record cannot be read
- **WHEN** `branch.json` of agent branch `agent-0000000c` holds text that is not JSON, or reading it fails (tested with a fake runtime), and the user runs `sqlbranch branch prune`
- **THEN** the login is not changed

#### Scenario: No agent branch yet
- **WHEN** no agent branch was ever created on the engine and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0 and `removedLogins` is empty

#### Scenario: Create in progress
- **WHEN** `create_branch` is running for `agent-0000000e` and the user runs `sqlbranch branch prune`
- **THEN** the login of `agent-0000000e` is not removed and the create succeeds

#### Scenario: Branch removed with an unreadable record
- **WHEN** `branch.json` of agent branch `agent-0000000c` is not JSON, and the user runs `sqlbranch branch rm agent-0000000c`
- **THEN** the command exits with code 0, and the database, folder and login are gone

### Requirement: Prune reports logins it does not drop
A login whose name starts with `sqlbranch_mcp_` and that belongs to no agent branch, but fails a check above, MUST NOT be changed by `branch prune`; a warning SHALL name it. When a login that passes the checks cannot be dropped, `branch prune` SHALL go on, list it in `failed` and exit with code 1.

#### Scenario: Someone else's login
- **WHEN** an administrator created login `sqlbranch_mcp_agent-0000000d`, and neither such a branch nor a management record exists
- **THEN** `sqlbranch branch prune` exits with code 0, a warning names the login, and it still exists

#### Scenario: Replaced login
- **WHEN** agent branch `agent-0000000c` is gone, its management record is there, and an administrator replaced the login with one whose SID differs only in the last byte
- **THEN** `sqlbranch branch prune` exits with code 0, a warning names the login, and it still exists
- **AND** the management record is gone, so `sqlbranch status` then only warns about the login

#### Scenario: Login cannot be dropped
- **WHEN** dropping the leftover login of `agent-0000000c` fails (tested with a fake connector) and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 1, `failed` has an entry whose `name` is the login, and the next prune tries again

## MODIFIED Requirements

### Requirement: Reset a branch
`sqlbranch branch reset <name>` SHALL close open connections to a branch that `sqlbranch mcp` did not create, and return it to the exact state of its base, keeping its name and connection string. On a pool that uses format 2 the base is the image version the branch was created from or last reset to, never a newer one; on a pool that uses format 1 it is the image.

#### Scenario: Reset after changes
- **WHEN** the clone mode is `thin` or `copy`, a table is dropped in branch `pr-142`, and the user runs `sqlbranch branch reset pr-142`
- **THEN** the command exits with code 0
- **AND** the table exists again with the image's rows
- **AND** the connection string from before the reset still works

#### Scenario: Reset on a format-2 pool keeps the base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T090000000Z` and has local edits, and the user runs `sqlbranch branch reset dev1 --format json`
- **THEN** the command exits with code 0, `dev1` holds the rows of `shop@20261201T090000000Z`, and `branch.imageVersion` is "shop@20261201T090000000Z"

#### Scenario: Plain reset after a refresh keeps its base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z` and has local edits, and shop's current version is now `shop@20261202T020000000Z`
- **THEN** `sqlbranch branch reset dev1 --format json` exits 0, `branch.imageVersion` is "shop@20261201T020000000Z", `dev1` holds that version's rows, and `sqlbranch branch list --format json` shows `dev1` with `outdated` true
