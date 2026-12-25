# Spec Delta

## ADDED Requirements

### Requirement: Reset keeps an agent branch usable
When `branch reset`, with or without `--latest`, resets a branch created by `sqlbranch mcp`, the connection string the agent holds SHALL work again afterwards. If the login was missing, the command SHALL create it again and warn that the agent needs a new connection string. While the reset replaces the database, the login MUST NOT be able to connect.

#### Scenario: Person resets an agent's branch
- **WHEN** the clone mode is `thin` or `copy`, an agent holds a connection string for agent branch `agent-0000000b`, and the user runs `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 0 and a new connection with the agent's string reads the image's rows

#### Scenario: Agent reconnects in a loop
- **WHEN** a client keeps opening connections with the agent's string while the user runs `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 0, and connections succeed again afterwards

### Requirement: A failed reset of an agent branch can be repeated
A reset of an agent branch SHALL record `broken` before it drops the old database, and drop nothing when that fails. It SHALL clear `broken` only when the agent's access is complete and checked. A reset that stops before the drop SHALL restore the state, database access and login it found. The access SHALL be set up completely or not at all, and the login MUST NOT be able to enter a new database whose setup failed.

#### Scenario: Record cannot be written
- **WHEN** writing the `broken` state of `agent-0000000b` fails (tested with a fake runtime) during `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 1, no database is dropped, and the agent's connection string still works

#### Scenario: Stopped before the drop
- **WHEN** closing the old database fails after `broken` was written (tested with a fake connector)
- **THEN** the command exits with code 1, `sqlbranch branch list` shows the branch as `online` with its data, and the agent's connection string still works

#### Scenario: Retry fails too
- **WHEN** a reset was killed while it set up the access, and the next reset fails before its own drop (tested with a fake connector)
- **THEN** the branch is still `broken`, its database still admits only administrators, the login is still disabled, and a third reset exits with code 0

#### Scenario: Killed while copying, reset at once
- **WHEN** the clone mode is `copy`, `sqlbranch branch reset agent-0000000b` gets SIGKILL while it copies files, and the user runs it again at once and until it exits with code 0
- **THEN** each earlier run exits with code 1 and says the branch is busy, and in the end the branch's files are complete and `DBCC CHECKDB` reports no errors

#### Scenario: Setup stops halfway
- **WHEN** the image's new version has a database trigger that rolls back on `DENY_DATABASE`, which comes after the roles were granted, and the user runs `sqlbranch branch reset agent-0000000b --latest`
- **THEN** the command exits with code 1, `sqlbranch branch list` shows the branch as `broken`, the new database has no user for the login, and a connection with the agent's string cannot enter it

#### Scenario: Killed at any step
- **WHEN** the process dies, or loses its SQL session, after each step of the reset in turn (tested with a fake runtime and connector), and the user then runs `sqlbranch branch reset agent-0000000b`
- **THEN** the second reset exits with code 0 and the agent's connection string works

#### Scenario: Killed while the old database is still there
- **WHEN** the process dies after the login was disabled and before `broken` was written, and a client calls `get_connection_string`
- **THEN** the call succeeds, the string works, and the branch keeps its data

#### Scenario: Foreign login has the name
- **WHEN** an administrator replaced the login of `agent-0000000b` with one of the same name, and the user runs `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 1 with `error.code` "operation_failed", names the login, and the branch and that login are unchanged

### Requirement: Removing an agent branch removes its login
`branch rm` and `branch prune` SHALL remove the database and login of an agent branch before its record. When the login cannot be removed, the command MUST exit with code 1, name the login and keep the record, so that running it again finishes the removal. SqlBranch MUST NOT change or remove a login unless its name and its full SID both match the branch's record, or the management record when the branch is gone.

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
- **THEN** no login is read, changed or removed

### Requirement: Prune removes leftover agent logins
`branch prune` SHALL also drop the login of an agent branch that is gone, and list it in `removedLogins` in the JSON document. It SHALL do so only when SqlBranch's own management record of the login, kept outside the branch's folder, holds the same name and the same full SID, and, while it holds the branch's lock, there is no branch record, folder or database of that name. A record it cannot read counts as present.

#### Scenario: Branch removed by an old client
- **WHEN** SqlBranch 0.2.2 removed agent branch `agent-0000000c` and left its login (tested by deleting the branch without its login), and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 0, `removed` is empty, and `removedLogins` lists the login

#### Scenario: Record lost, database still attached
- **WHEN** `branch.json` of agent branch `agent-0000000c` was deleted and its database is attached, and the user runs `sqlbranch branch prune`
- **THEN** the login is not changed, a warning names it, and a connection with the agent's string still works

#### Scenario: Record cannot be read
- **WHEN** `branch.json` of agent branch `agent-0000000c` holds text that is not JSON, or reading it fails (tested with a fake runtime), and the user runs `sqlbranch branch prune`
- **THEN** the login is not changed

#### Scenario: Pool files changed owner
- **WHEN** an `init` of SqlBranch 0.2.2 gave all pool files to SQL Server's user, a file in the pool names login `sqlbranch_mcp_agent-0000000d` that an administrator created, and the user runs `sqlbranch branch prune`
- **THEN** the login still exists

#### Scenario: Create in progress
- **WHEN** `create_branch` is running for `agent-0000000e` and the user runs `sqlbranch branch prune`
- **THEN** the login of `agent-0000000e` is not removed and the create succeeds

#### Scenario: Branch removed with an unreadable record
- **WHEN** `branch.json` of agent branch `agent-0000000c` is not JSON, and the user runs `sqlbranch branch rm agent-0000000c` and then `sqlbranch branch prune`
- **THEN** the first command leaves the login, and the second removes it

### Requirement: Prune reports logins it does not drop
A login whose name starts with `sqlbranch_mcp_` and that belongs to no agent branch, but fails a check above, MUST NOT be changed by `branch prune`; a warning SHALL name it. When a login that passes the checks cannot be dropped, `branch prune` SHALL go on, list it in `failed` and exit with code 1.

#### Scenario: Someone else's login
- **WHEN** an administrator created login `sqlbranch_mcp_agent-0000000d`, and neither such a branch nor a management record exists
- **THEN** `sqlbranch branch prune` exits with code 0, a warning names the login, and it still exists

#### Scenario: Replaced login
- **WHEN** agent branch `agent-0000000c` is gone, its management record is there, and an administrator replaced the login with one whose SID differs only in the last byte
- **THEN** `sqlbranch branch prune` exits with code 0, a warning names the login, and it still exists

#### Scenario: Login cannot be dropped
- **WHEN** dropping the leftover login of `agent-0000000c` fails (tested with a fake connector) and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 1, `failed` has an entry whose `name` is the login, and the next prune tries again
