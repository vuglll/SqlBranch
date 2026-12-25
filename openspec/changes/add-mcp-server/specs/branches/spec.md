# Spec Delta

## ADDED Requirements

### Requirement: Agent branches cannot be reset
`branch reset`, with or without `--latest`, MUST refuse a branch created by `sqlbranch mcp` before it changes anything, exit with code 1 and `error.code` "operation_failed", and say to create a new branch instead, also when the image, the base or a current version is gone. On a pool that uses format 1, `--latest` SHALL still exit with code 3 and "pool_upgrade_required".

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
`branch rm`, `branch prune` and `remove_branch` SHALL remove an agent branch also when another login holds it in single-user mode or has a connection or open transaction in it, when it is offline, and when the branch's own login has a session in any database. They MUST end only sessions that use that database or belong to that login. Another login's session MUST be ended by its number only when it still holds the single-user database after the eviction that the database itself does.

#### Scenario: Another login holds the database
- **WHEN** a `create_branch` was killed while its database was in single-user mode, another agent's login entered that database and stays in it, and the user runs `sqlbranch branch rm` with that branch's name
- **THEN** the command exits with code 0, and the database, folder and login of the branch are gone
- **AND** a session of the other login in its own branch still answers a query

#### Scenario: No session number when the eviction works
- **WHEN** an administrator's session is in the multi-user database of `agent-0000000b`, and the user runs `sqlbranch branch rm agent-0000000b`
- **THEN** the command exits with code 0, and no session was ended by its number (tested with a fake connector)

#### Scenario: Idle connection and open transaction
- **WHEN** another login has an open transaction in the database of `agent-0000000b` and is idle, and the user runs `sqlbranch branch rm agent-0000000b`
- **THEN** the command exits with code 0, and the database, folder and login are gone

#### Scenario: Pooled session in master
- **WHEN** a session opened with the string of `agent-0000000b` is idle in `master`, and the user runs `sqlbranch branch rm agent-0000000b`
- **THEN** the command exits with code 0, and the login is gone

#### Scenario: Pooled session of a leftover login
- **WHEN** SqlBranch 0.2.2 removed agent branch `agent-0000000c` (tested by deleting the branch without its login), a session of its login is idle in `master`, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0, and the login is gone

### Requirement: A removal that runs out of time can be repeated
When the sessions, database or login of an agent branch cannot be removed within 30 seconds, `branch rm` SHALL exit with code 1, and `branch prune` SHALL list the branch in `failed`, go on with the others and exit with code 1. Both SHALL name what is left and keep the branch's record and expiry. Running the command again SHALL finish the removal.

#### Scenario: Large transaction rolls back
- **WHEN** another session holds the database of expired branch `agent-0000000a` with a large open transaction whose rollback takes longer than 30 seconds, and the user runs `sqlbranch branch prune`, and again after the rollback
- **THEN** the first run exits with code 1 and `sqlbranch branch list` still shows the branch, and the second exits with code 0 and the branch is gone

#### Scenario: Others are still pruned
- **WHEN** the database of expired branch `agent-0000000a` cannot be dropped for 30 seconds (tested with a fake connector and a fake clock), `agent-0000000b` has expired too, and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 1, `failed` names `agent-0000000a`, and `removed` contains `agent-0000000b`

### Requirement: A login that keeps reconnecting can block a removal
A login that keeps reconnecting to an agent branch that is not single-user MAY block its removal. Removal SHALL then give up within the 30 seconds, name the logins seen in the database, or say that it could not read them, and say to stop that program and run the command again. It MUST drop nothing, delete no file and keep the record and expiry. `remove_branch` SHALL fail with "operation_failed", `rm` exit 1, and `prune` list it in `failed` and go on.

#### Scenario: Program keeps reconnecting
- **WHEN** another login reconnects to the multi-user database of `agent-0000000a` without a pause, and the user runs `sqlbranch branch rm agent-0000000a`
- **THEN** the command exits with code 1 and names that login, and the database, files, record and expiry are still there
- **AND** once the program has stopped, the same command exits with code 0 and removes them all

### Requirement: Removal finds the database by its files
`branch rm`, `branch prune`, `remove_branch` and the cleanup of a failed create SHALL treat a database with a file in the branch's folder as the branch's only when it has the branch's name, or its primary file is the branch's own primary file there. With any other such database they MUST drop and delete nothing, fail and name it. They MUST NOT delete the folder while a database has a file in it. A database with only the branch's name SHALL be left alone.

#### Scenario: Renamed database
- **WHEN** the clone mode is `thin` or `copy`, `sa` renamed the database of branch `dev1` to `dev1-old` (the test asserts that the rename worked) and created an unrelated database `dev1`, and the user runs `sqlbranch branch rm dev1`
- **THEN** the command exits with code 0, warns that it left database `dev1` alone, and `dev1-old` and the branch's folder are gone
- **AND** the unrelated database `dev1` is online

#### Scenario: Database cannot be dropped
- **WHEN** dropping the renamed database fails (tested with a fake connector) and the user runs `sqlbranch branch rm dev1`
- **THEN** the command exits with code 1 and no file of the branch is deleted

#### Scenario: Another database has a file in the folder
- **WHEN** the clone mode is `thin` or `copy`, `sa` added one file in the folder of branch `dev1` to an unrelated database `other` whose primary file is elsewhere, and the user runs `sqlbranch branch rm dev1`
- **THEN** the command exits with code 1 and names `other`, `dev1` and `other` are both online, and no file of the branch is deleted

### Requirement: Reset refuses a renamed database
For a branch that `sqlbranch mcp` did not create, when a database with a file in the branch's folder does not have the branch's name, `branch reset` MUST exit with code 1 and `error.code` "operation_failed" before it changes anything, name it, and say to rename it back or to remove the branch. `--latest` on a format-1 pool SHALL exit with code 3 first. An agent branch SHALL get the agent refusal instead.

#### Scenario: Reset after a rename
- **WHEN** the clone mode is `thin` or `copy`, `sa` renamed the database of branch `dev1` to `dev1-old`, and the user runs `sqlbranch branch reset dev1`
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the message names `dev1-old`, and `dev1-old` is online with its data

#### Scenario: Latest after a rename on a format-1 pool
- **WHEN** the pool uses format 1, `sa` renamed the database of branch `dev1` to `dev1-old`, and the user runs `sqlbranch branch reset dev1 --latest`
- **THEN** the command exits with code 3, `error.code` is "pool_upgrade_required", and `dev1-old` is online with its data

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

### Requirement: Prune output
With nothing expired and no leftover of an agent branch, `branch prune` SHALL exit with code 0 and report that nothing was removed. Its JSON document SHALL contain `removed` (names), `removedLogins` (login names), `skipped` (names) and `failed` (objects with `name`, `path` and `message`), each an empty list when there is nothing to report.

#### Scenario: Nothing to prune
- **WHEN** no expired short-lived branch and no leftover of an agent branch exists, and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 0 and `removed`, `removedLogins`, `skipped` and `failed` are empty lists
