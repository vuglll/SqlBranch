# Spec Delta

## ADDED Requirements

### Requirement: Status reports leftover agent logins
`sqlbranch status` SHALL list as a mismatch a login that SqlBranch created for an agent branch whose record no longer exists, name `sqlbranch branch prune` as the fix, and exit with code 1. It SHALL NOT list a login that only has a matching name, or one whose branch another command is working on.

#### Scenario: Login without a branch
- **WHEN** the record and folder of agent branch `agent-0000000c` are gone, its login is still on the engine, and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 1, lists the login, and names `sqlbranch branch prune`
- **AND** after `sqlbranch branch prune`, `sqlbranch status` exits with code 0

#### Scenario: Login someone else made
- **WHEN** an administrator created login `sqlbranch_mcp_agent-0000000d`, no such branch exists, and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 0
