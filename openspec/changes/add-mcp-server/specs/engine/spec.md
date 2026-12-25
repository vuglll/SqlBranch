# Spec Delta

## ADDED Requirements

### Requirement: Status reports leftover agent logins
`sqlbranch status` SHALL list as a mismatch every login whose name starts with `sqlbranch_mcp_` and that belongs to no agent branch, and exit with code 1. It SHALL name `sqlbranch branch prune` as the fix only when prune would drop the login, by the same checks. Otherwise it SHALL say that SqlBranch will not remove it, and why. It SHALL NOT list a login whose branch another command is working on.

#### Scenario: Login without a branch
- **WHEN** the record, folder and database of agent branch `agent-0000000c` are gone, its login and management record are still there, and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 1, lists the login, and names `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0

#### Scenario: Record lost, database still attached
- **WHEN** `branch.json` of agent branch `agent-0000000c` was deleted and its database is attached
- **THEN** `sqlbranch status` exits with code 1, lists the login, says the database still exists, and does not name `sqlbranch branch prune` for it

#### Scenario: Login someone else made
- **WHEN** an administrator created login `sqlbranch_mcp_agent-0000000d` and neither such a branch nor a management record exists
- **THEN** `sqlbranch status` exits with code 1, lists the login, and says SqlBranch has no record of creating it

### Requirement: Status reports unpublished agent branches
`sqlbranch status` SHALL list files that a killed `create_branch` left before its branch appeared, and name `sqlbranch branch prune`, which SHALL remove them unless a command is working on that name.

#### Scenario: Killed before the branch appeared
- **WHEN** the engine stopped between writing the record of `agent-0000000f` and publishing its folder, and was started again
- **THEN** `sqlbranch status` exits with code 1 and names `agent-0000000f` and `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0
