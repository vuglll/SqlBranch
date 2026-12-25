# Spec Delta

## ADDED Requirements

### Requirement: Skill prefers the tools
The generated SKILL.md SHALL tell an agent that has the `create_branch` tool of `sqlbranch mcp` to use the tools instead of `sqlbranch branch` commands, to keep the handle for cleanup, to start over with a new branch, and not to run `sqlbranch branch conn` for a branch made with the tools. It SHALL keep the command steps for agents without the tools.

#### Scenario: Both ways in the skill
- **WHEN** the skill is generated
- **THEN** SKILL.md names `create_branch`, `get_connection_string` and `remove_branch`, still shows `sqlbranch branch create`, and is under 200 lines

#### Scenario: Reference entry
- **WHEN** the skill is generated
- **THEN** a reference file has an entry for `sqlbranch mcp` that says a client starts it and that expired agent branches stay until `sqlbranch branch prune`
