# Proposal

## Why

An AI agent that needs a database today gets one through the shell: the agent skill tells it to run `sqlbranch` commands, and nothing but the skill's text keeps it inside its own branches. This change implements feature F7 (`add-mcp-server`) of release 0.3 in `docs/roadmap.md`: a tool server that hands out short-lived branches, with limits the server enforces.

Prerequisite, checked 2026-12-24: "0.2 archived (agent skill)" is met. `add-test-fixtures` was archived 2026-11-18 (`openspec/changes/archive/2026-11-18-add-test-fixtures/`), and labels, time limits and the skill are in the main specs. `harden-credentials-file`, which keeps an agent with owner rights away from the engine's password file, was archived 2026-12-25. The gate of task group 1 was passed the same day with the setup in design D3. Facts and sources are in [the research note](../../../docs/research/2026-12-24-mcp-server-facts.md).

## What Changes

- New command `sqlbranch mcp`: a Model Context Protocol server over stdin and stdout, with four tools: `list_images`, `create_branch`, `get_connection_string` and `remove_branch`.
- `create_branch` picks the branch name and returns a secret **handle**. The other branch tools take only the handle, so a tool can act only on a branch whose creator shared it. Handles work after a server restart and keep two agents apart.
- Agent branches always expire: 4 hours by default, 24 hours at most. `sqlbranch branch prune` removes expired ones; no tool prunes expired branches automatically.
- **An agent never gets the `sa` password.** Each agent branch has its own SQL login. It can read, write and change the schema of that one database, and does not own it. `get_connection_string` returns that login with a new password.
- `branch rm` and `branch prune` in the CLI also remove that login. `branch reset` refuses an agent branch; to start over, create a new one. `branch prune` also removes agent logins an old client left behind, when it can prove SqlBranch made them, and `status` reports them.
- Tool results have their own schema version, separate from the CLI's JSON.
- The agent skill tells an agent to prefer these tools when it has them.
- New dependency of the `sqlbranch` tool: `ModelContextProtocol.Core` 2.5.0 (Apache-2.0).

**What the login does and does not do.** With its own rights, the login cannot change other databases, or back up, restore, or write files into the pool. A leaked connection string dies with the branch. It is a guard against mistakes, not a sandbox for hostile code:

- If the image has a module that runs as the database owner and calls other code, the agent can change that code and gain the owner's rights in its branch. That includes `BACKUP`, which can overwrite pool files such as another branch's record.
- What an image denies to `public` is not a wall. A procedure the agent creates can reach such data through ownership chaining.
- If the image has `guest` in `db_owner`, another agent may, on every attempt, read the new branch, change its settings, take it offline or delete it before SqlBranch refuses the image. The create then fails.
- After a lost connection, another login may write what the image allows `public` into an unfinished branch. Such a branch is never handed out.
- When a branch is removed, SqlBranch lets the database itself disconnect whoever uses it. Only a session that still holds it in single-user mode after that is ended by its number. In a very small window that session may just have moved to another database, or its number been given to a new connection; that connection is then ended and its open work rolled back.
- An event notification in the image can run its code as the database owner, not as `sysadmin`.
- An agent that also has a shell can run `sqlbranch` or `docker` itself.
- Databases that let `guest` connect stay open to it, and it can fill the pool or slow the engine.
- Its triggers run with the rights of whoever fires them, so opening an agent's branch as `sa` runs the agent's code as `sa`.

`docs/mcp.md` says all of this. A spike on SQL Server 2022 (2026-12-24, in the research note) showed that a login that owns its database can overwrite pool files through `BACKUP`, and that this login cannot.

## Capabilities

### New Capabilities

- `mcp-server`: the `sqlbranch mcp` command, its tools, their results, the limits on what an agent can reach, and the lifetime of agent branches.

### Modified Capabilities

- `branches`: remove and prune take care of an agent branch's login and of a database that another login holds, and reset refuses agent branches.
- `engine`: `status` reports agent logins without a branch and files of unfinished agent creates and removals.
- `cli-output`: `mcp` is the one command that does not print a result document and that reads standard input.
- `agent-skill`: the skill points to the tools when they are available.

## Impact

- `SqlBranch.Cli`: the new command and the SDK reference. Publish size grows by about 2.2 MiB, and two `Microsoft.Extensions.*` abstractions packages move from 10.0.15 to 11.0.1. `SqlBranch.Testing` gets no new dependency.
- `SqlBranch.Core`: an optional guard and login step in create, remove, prune and status, and two refusals in reset. No change to pool formats, `branch.json` fields, error codes or settings. The JSON of `branch prune` gets one new list, `removedLogins`.
- Pool formats 1 and 2 both work. The server never upgrades a pool.
- SqlClient's silent reconnect is off (`ConnectRetryCount=0`) on each engine connection whose session matters, because it holds locks or runs a setup, a removal or an image's scripts. A connection that was lost while idle, after an engine restart for example, now fails on its next use. Before, a new session took its place without the locks the old one held. This affects `image build`, `import`, `export`, `rm` and `prune`, `branch create`, `reset`, `rm` and `prune`, `pool upgrade` and the testing library. Connections that only read, as in `status`, `branch list` and `branch conn`, reconnect as before.
- A program that keeps reconnecting to an agent branch can block its removal until it is stopped. The command names the login.
- `create_branch` refuses an image that denies `CONNECT` to `public`, gives `guest` more than `CONNECT`, gives owner-like rights to `public`, or has a user of a login on this engine that is not a `sysadmin`. The last happens with an image made from a backup of an agent's branch that still exists. It refuses an image whose files need a version upgrade on this engine: build the image again there. It refuses a pool that ignores file modes, such as a folder shared from macOS: use the managed pool. The CLI still makes ordinary branches in all these cases.
- An agent branch takes 0.6 to 1.1 seconds longer to create than an ordinary one, measured on an emulated engine.
- `create_branch` also refuses while the engine has a login that someone added and that is not a `sysadmin`. Such a login could get into the agent's branch in ways the check of the image does not see, for example through a group. The error names the logins to remove. It refuses for the same reason while `contained database authentication` is on, which SqlBranch never does. The CLI checks neither.
- `branch rm` and `branch prune` find the database of any branch by its files. Today they delete the files of a renamed database while it is still attached. A database that is not provably the branch's is never dropped. `branch reset` refuses a renamed database.
- `master` gets a small table with one row per agent login.
- When reading the engine credentials fails, the CLI's message no longer quotes Docker's error output.
- On a format-2 pool the tools refuse an image that has no version yet, instead of giving it one as `branch create` does.
- A 0.2.x client on a format-1 pool that resets an agent branch cuts off its login, so the agent has to create a new branch. One that removes it leaves an unused login until `branch prune` runs. A 0.2.x `branch rm` still deletes the files of a renamed database while it is attached.

## Out of scope

Resetting an agent branch (draft `add-mcp-reset` in `docs/feature-drafts.md`), HTTP transport, a tool that runs SQL, listing branches, agent-chosen branch names or labels, extending a lifetime, `--copy` and `--latest` for agents, a limit on the number of branches, tools for the engine, pool or images, starting a stopped engine, MCP resources and prompts, installing the server into a client's configuration, removing expired branches from a tool, and a sandbox against hostile SQL. The draft `seal-pool-records` covers other pool files that SQL Server's user can overwrite. `add-github-action` is independent of this change.

## Delivery

One change in two pull requests: the login in Core with prune and status (task groups 1 and 2), then the server (groups 3 to 5). It is archived after the second.
