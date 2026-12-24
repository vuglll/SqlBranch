# Proposal

## Why

An AI agent that needs a database today gets one through the shell: the agent skill tells it to run `sqlbranch` commands, and nothing but the skill's text keeps it inside its own branches. This change implements feature F7 (`add-mcp-server`) of release 0.3 in `docs/roadmap.md`: a tool server that hands out short-lived branches, with limits the server enforces.

Prerequisite, checked 2026-12-24: "0.2 archived (agent skill)" is met. `add-test-fixtures` was archived 2026-11-18 (`openspec/changes/archive/2026-11-18-add-test-fixtures/`), and labels, time limits and the skill are in the main specs. There is no spike gate. Facts and sources are in [the research note](../../../docs/research/2026-12-24-mcp-server-facts.md).

## What Changes

- New command `sqlbranch mcp`: a Model Context Protocol server over stdin and stdout, with five tools: `list_images`, `create_branch`, `get_connection_string`, `reset_branch` and `remove_branch`.
- `create_branch` picks the branch name and returns a secret **handle**. The other branch tools take only the handle, so a tool can act only on a branch whose creator shared it. Handles work after a server restart and keep two agents apart.
- Agent branches always expire: 4 hours by default, 24 hours at most. Each `create_branch` first removes expired agent branches; `branch prune` removes them too.
- **An agent never gets the `sa` password.** Each agent branch has its own SQL login, which owns that one database. `get_connection_string` returns that login with a new password.
- `branch reset`, `branch rm` and `branch prune` in the CLI look after that login: reset keeps it working, removal deletes it.
- Tool results have their own schema version, separate from the CLI's JSON.
- The agent skill tells an agent to prefer these tools when it has them.
- New dependency of the `sqlbranch` tool: `ModelContextProtocol.Core` 2.5.0 (Apache-2.0).

**What the login does and does not do.** It stops SQL in the wrong connection from reading or changing other databases, and a leaked connection string dies with the branch. It is not a sandbox for hostile code. An agent that also has a shell on the machine can run `sqlbranch` or `docker` itself. The database owner may also run `BACKUP`, which writes files as the engine's user. The docs say both.

## Capabilities

### New Capabilities

- `mcp-server`: the `sqlbranch mcp` command, its tools, their results, the limits on what an agent can reach, and the lifetime of agent branches.

### Modified Capabilities

- `branches`: the CLI's reset, remove and prune take care of an agent branch's login.
- `cli-output`: `mcp` is the one command that does not print a result document and that reads standard input.
- `agent-skill`: the skill points to the tools when they are available.

## Impact

- `SqlBranch.Cli`: the new command and the SDK reference. Publish size grows by about 2.2 MiB, and two `Microsoft.Extensions.*` abstractions packages move from 10.0.15 to 11.0.1. `SqlBranch.Testing` gets no new dependency.
- `SqlBranch.Core`: an optional guard and login step in create, reset and remove. No change to pool formats, `branch.json` fields, error codes, settings or the CLI's JSON.
- Pool formats 1 and 2 both work. The server never upgrades a pool.
- Images with an enabled database trigger on ownership changes cannot be used by `create_branch` (`ddl_trigger`). The CLI still branches them.
- A 0.2.x client on a format-1 pool that resets an agent branch cuts off its login until `reset_branch` runs, and one that removes it leaves an unused login on the engine.

## Out of scope

HTTP transport, a tool that runs SQL, listing branches, agent-chosen branch names or labels, extending a lifetime, `--copy` and `--latest` for agents, a limit on the number of branches, tools for the engine, pool or images, starting a stopped engine, MCP resources and prompts, installing the server into a client's configuration, and a sandbox against hostile SQL. `add-github-action` is independent of this change.
