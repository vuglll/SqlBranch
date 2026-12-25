# Spec Delta

## ADDED Requirements

### Requirement: Status reports leftover agent logins
For a login named `sqlbranch_mcp_<name>` that belongs to no agent branch, `sqlbranch status` SHALL report a mismatch and exit with code 1 when a management record, branch folder or database of that name exists. It SHALL name `sqlbranch branch prune` only when prune would drop the login, and otherwise what to do by hand. With none of these it SHALL print a warning with the `DROP LOGIN` statement and leave the exit code alone. It SHALL skip a name that another command is working on.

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
- **THEN** `sqlbranch status` exits with code 1, lists the login, and does not name `sqlbranch branch prune` for it

### Requirement: Status reports unpublished agent branches
`sqlbranch status` SHALL list files that a killed `create_branch` left before its branch appeared, and name `sqlbranch branch prune`, which SHALL remove them unless a command is working on that name.

#### Scenario: Killed before the branch appeared
- **WHEN** the engine stopped between writing the record of `agent-0000000f` and publishing its folder, and was started again
- **THEN** `sqlbranch status` exits with code 1 and names `agent-0000000f` and `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0
