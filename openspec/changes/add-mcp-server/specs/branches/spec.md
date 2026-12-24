# Spec Delta

## ADDED Requirements

### Requirement: Reset keeps an agent branch usable
When `branch reset`, with or without `--latest`, resets a branch created by `sqlbranch mcp`, the connection string the agent holds SHALL work again afterwards. If the login cannot be made the owner of the new database, the command MUST exit with code 1 and `branch list` SHALL show the branch as `broken`.

#### Scenario: Person resets an agent's branch
- **WHEN** the clone mode is `thin` or `copy`, an agent holds a connection string for agent branch `agent-0000000b`, and the user runs `sqlbranch branch reset agent-0000000b`
- **THEN** the command exits with code 0 and a new connection with the agent's string reads the image's rows

#### Scenario: Newer version has an ownership trigger
- **WHEN** the pool uses format 2, `agent-0000000b` was created from an older version of `shop`, the current version has the enabled database trigger `trg_audit` on `DDL_DATABASE_LEVEL_EVENTS`, and the user runs `sqlbranch branch reset agent-0000000b --latest`
- **THEN** the command exits with code 1, `error.code` is "ddl_trigger", and `sqlbranch branch list` shows the branch as `broken`

### Requirement: Removing an agent branch removes its login
`branch rm` and `branch prune` SHALL close the connections of an agent branch's login and remove the login together with the branch. When only the login cannot be removed, the command SHALL succeed and name the login in a warning. Branches without such a login SHALL be removed as before.

#### Scenario: Prune an expired agent branch
- **WHEN** the clone mode is `thin` or `copy`, agent branch `agent-0000000a` has expired, a connection with the agent's string is open, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0, reports `agent-0000000a` as removed, and a new connection with the agent's string fails to log in
- **AND** no login for `agent-0000000a` exists on the engine

#### Scenario: Agent locked its database
- **WHEN** a connection with the agent's string set the branch's database to `SINGLE_USER` and is still open, and the user runs `sqlbranch branch rm agent-0000000b`
- **THEN** the command exits with code 0 and the pool has no files for `agent-0000000b`
