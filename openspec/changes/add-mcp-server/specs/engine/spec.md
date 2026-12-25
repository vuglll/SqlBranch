# Spec Delta

## ADDED Requirements

### Requirement: Status reports leftover agent logins
For a login named `sqlbranch_mcp_<name>`, or a management record of one, that belongs to no agent branch, `sqlbranch status` SHALL list it and exit with code 1 when a management record, branch folder or database of that name exists. It SHALL name `sqlbranch branch prune` only when prune would drop the login or its record, and otherwise what to do by hand. For a login with none of these it SHALL only warn, with the `DROP LOGIN` statement. It SHALL skip a name another command is working on.

#### Scenario: Login without a branch
- **WHEN** the record, folder and database of agent branch `agent-0000000c` are gone, its login and management record are still there, and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 1, lists the login, and names `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0

#### Scenario: Record lost, database still attached
- **WHEN** `branch.json` of agent branch `agent-0000000c` was deleted and its database is attached
- **THEN** `sqlbranch status` exits with code 1, lists the login, and says to drop the database, delete the folder and then run `sqlbranch branch prune`

#### Scenario: Login someone else made
- **WHEN** an administrator created login `sqlbranch_mcp_agent-0000000d`, no such branch, folder, database or management record exists, and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 0, and a warning shows `DROP LOGIN [sqlbranch_mcp_agent-0000000d]`

#### Scenario: Replaced login
- **WHEN** agent branch `agent-0000000c` is gone, its management record is there, and the login has another SID
- **THEN** `sqlbranch status` exits with code 1, lists the login, and names `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0 and warns about the login with the `DROP LOGIN` statement

### Requirement: Status reports leftover agent files
`sqlbranch status` SHALL list files that a killed `create_branch` left before its branch appeared, or that a killed removal of an agent branch left after its branch was gone, and name `sqlbranch branch prune`, which SHALL remove them unless a command is working on that name.

#### Scenario: Killed before the branch appeared
- **WHEN** the engine stopped between writing the record of `agent-0000000f` and publishing its folder, and was started again
- **THEN** `sqlbranch status` exits with code 1 and names `agent-0000000f` and `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0

#### Scenario: Killed after the branch was gone
- **WHEN** the engine stopped while `sqlbranch branch rm agent-0000000f` deleted the files of the removed branch (tested with a real script that is stopped once the name is free), and was started again
- **THEN** `sqlbranch branch list` does not show the branch, and `sqlbranch status` exits with code 1 and names `agent-0000000f` and `sqlbranch branch prune`
- **AND** `sqlbranch branch create agent-0000000f --from shop` exits with code 0, and after `sqlbranch branch prune` that branch is online and `sqlbranch status` exits with code 0
