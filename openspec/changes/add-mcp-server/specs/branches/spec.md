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
A reset of an agent branch that fails or is cancelled MUST leave the login able to connect again. Before the old database is dropped the branch SHALL be recorded as `broken`; when that record cannot be written, the command MUST exit with code 1 and leave the branch and its data unchanged.

#### Scenario: Record cannot be written
- **WHEN** writing the `broken` state of `agent-0000000b` fails (tested with a fake runtime) during `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 1, no database is dropped, and the agent's connection string still works

#### Scenario: Access setup fails after the attach
- **WHEN** the new database is attached and giving the login access to it fails (tested with a fake connector)
- **THEN** the command exits with code 1, `sqlbranch branch list` shows the branch as `broken`, and a second reset exits with code 0

#### Scenario: Foreign login has the name
- **WHEN** an administrator replaced the login of `agent-0000000b` with one of the same name, and the user runs `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 1 with `error.code` "operation_failed", names the login, and the branch and that login are unchanged

### Requirement: Removing an agent branch removes its login
`branch rm` and `branch prune` SHALL remove the database and login of an agent branch before its record. When the login cannot be removed, the command MUST exit with code 1, name the login and keep the record, so that running it again finishes the removal. SqlBranch MUST NOT change or remove a login unless its name and its security ID both match the branch's record.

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
`branch prune` SHALL also remove a login that SqlBranch created for an agent branch whose record no longer exists, unless a command is working on that branch name, and SHALL list its name in `removedLogins` in the JSON document. It MUST leave a login alone when only its name matches.

#### Scenario: Branch removed by an old client
- **WHEN** SqlBranch 0.2.2 removed agent branch `agent-0000000c` and left its login (tested by deleting the branch without its login), and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 0, `removed` is empty, and `removedLogins` lists the login

#### Scenario: Someone else's login
- **WHEN** an administrator created login `sqlbranch_mcp_agent-0000000d` and no such branch exists
- **THEN** `sqlbranch branch prune` exits with code 0 and the login still exists

#### Scenario: Create in progress
- **WHEN** `create_branch` is running for `agent-0000000e` and the user runs `sqlbranch branch prune`
- **THEN** the login of `agent-0000000e` is not removed and the create succeeds
