# Tasks

Build and unit tests (`dotnet build -warnaserror`, `dotnet test`) are part of every task. Integration tests need Docker, are tagged, and run only with `SQLBRANCH_IT=1`, against the SqlBranch engine container only.

## 1. Prove the login's limits

- [ ] 1.1 Add integration class `AgentPermissionIntegrationTests`: on a real branch, with SQL Server 2022 and 2025, on pool formats 1 and 2, set up the user of design D3 with test code and run the allowed and denied lists of the spike, plus the denials for certificates, keys and a valid assembly. Compare the files under `/pool` before and after. Also check that an agent's trigger on all database events records nothing when the `sa` statements of D3 for reset, remove, list and `get_connection_string` run, and record the mode of `branch.json`. Verify: green with `SQLBRANCH_IT=1`, and the results are in `docs/research/2026-12-24-mcp-server-facts.md`. Stop and ask the maintainer if a "cannot" fails.

## 2. Agent logins in Core

- [ ] 2.1 Agent option for create (D4): labels, SID, record before the clone, login, user, rights, undo. Verify: unit tests fail and cancel the create at each step and assert that nothing is left, or that the record is left when the engine is gone; a taken login name counts as a taken branch name; an ordinary create runs the same steps as before.
- [ ] 2.2 Handle check in reset, remove and connect, on the record read under the branch lock, with the 10-second wait (D2). Verify: unit tests for a malformed handle (no Docker, no SQL), a wrong key, a testing-library branch, an ordinary branch and a reused name, each `branch_not_found` with the same message and no change; and for a lock held 3 and 11 seconds.
- [ ] 2.3 Reset (D4). Verify: unit tests that fail and cancel it at each step and assert the login is enabled again, `broken` is set only after the drop started, and a second reset works; a failed write of `broken`; a missing login; a foreign login; an ordinary branch whose SQL is unchanged.
- [ ] 2.4 Remove, and the sweep in prune (D4). Verify: unit tests for a login that cannot be dropped, a foreign login, a login with only a matching name, a held lock, an ordinary branch, and the testing library's prune, which leaves logins alone. Document `removedLogins` in `docs/cli-output.md`.
- [ ] 2.5 Leftover agent logins in `status`, kind `agent_login`. Verify: unit tests for the scenarios of the `engine` delta and for a held lock. Document the kind where the other kinds are documented.
- [ ] 2.6 The agent's connection string (D3, D9): state checks, new password, own result type. Verify: one unit test per state in "No connection string for a branch that is not ready", each asserting that no `ALTER LOGIN` ran; no password in the record or an error text.
- [ ] 2.7 Integration class `AgentLoginIntegrationTests`, in both clone modes: the scenarios of the `branches` and `engine` deltas that need no fake, "Another branch", "Second call" (with `Pooling=false` for the refused login), and the three image scenarios. Verify: green with `SQLBRANCH_IT=1`. Document the login, and that opening an agent's branch as `sa` can run its triggers, in `docs/branches.md`.

## 3. The server

- [ ] 3.1 Reference `ModelContextProtocol.Core` 2.5.0 from `SqlBranch.Cli` and add the new packages to `THIRD-PARTY-NOTICES.md`. Verify: zero warnings; `dotnet list package --include-transitive` for `SqlBranch.Testing` shows no `ModelContextProtocol` package.
- [ ] 3.2 Add `sqlbranch mcp` (D1): serving outside the renderer, stdin and signal handling, metadata for the skill. Leave `mcp` out of the generic check in `NoPromptTests` and give it its own test. Verify: tests that drive the server over in-memory streams for the scenarios of "Tool server command" and "Standard output carries only the protocol", and both `mcp` scenarios of the `cli-output` delta. Document `mcp` in `docs/cli-output.md`.
- [ ] 3.3 Tool definitions, argument checks, result envelope, hints and the committed contract file (D6, D7). Verify: scenarios of "The tools", "Tool hints", "Tool results", "Result version is separate from the CLI's" and "Arguments are checked first"; every result is validated against its output schema in the tests.

## 4. The tools

- [ ] 4.1 `list_images` on both pool formats. Verify: its scenarios, the list part of "Images are never changed", and a check that no backup path or URL is returned.
- [ ] 4.2 `create_branch`: name, handle, lifetime, refusal of an image without a version. Verify: scenarios of "Create an agent branch", "Agent branches expire", "Tools do not clean up" and "Images are never changed", with a fake clock.
- [ ] 4.3 `get_connection_string`, `reset_branch` and `remove_branch` over the handle, with hints. Verify: scenarios of "Only the handle gives access", "Busy branches and images", "No connection string for a branch that is not ready", "Reset an agent branch", "Remove an agent branch" and "Environment problems go to the user" with the fake runtime.
- [ ] 4.4 Cancellation, shutdown, logging and redaction (D1, D9). Verify: scenarios of "Cancelled calls clean up", "Shutdown cancels running calls", "One log line per call" and "The engine password stays out of the tools"; the cancel tests run once for each step of a create and of a reset.
- [ ] 4.5 Integration class `McpServerIntegrationTests`, starting the real `sqlbranch mcp` process: a whole session in both clone modes and on pool formats 1 and 2, "Server restart", "Two agents", "Interrupt during a create", "Killed while copying" (a real SIGKILL in copy mode), "Engine stopped, then started" and "Pool upgraded while serving". Verify: green with `SQLBRANCH_IT=1`.

## 5. Docs, skill and a real client

- [ ] 5.1 Write `docs/mcp.md`: setup for Claude Code (`claude mcp add --transport stdio sqlbranch -- sqlbranch mcp`, and `.mcp.json`), the tools, handles, lifetime and who deletes, the contract version, that `branch prune` is the only cleanup of expired branches and how to schedule it, and "What this protects against" with every limit in design D3. Link it from `README.md`, `docs/README.md` and `docs/agent-skill.md`, and add the change to the 0.3 entry of `CHANGELOG.md` with the older-client notes. Verify: a reviewer finds each item, and a unit test checks that the documented tool table matches the contract file.
- [ ] 5.2 In a real Claude Code session on macOS or Linux with the documented setup, create a branch, run a query with the returned string, reset, remove, and quit during a create. Verify: record the client version, protocol revision, the server's working directory and what was left behind in the research note, and correct `docs/mcp.md` where it differs.
- [ ] 5.3 Update the skill text and regenerate `skills/sqlbranch/`. Verify: scenarios of the `agent-skill` delta, and the committed-copy test passes.

## 6. Integration checks

- [ ] 6.1 From a clean tree run `dotnet clean`, `dotnet build -warnaserror`, `dotnet test`, and with Docker the whole suite with `SQLBRANCH_IT=1` on pool formats 1 and 2, on the default pool and with `SQLBRANCH_IT_POOL_BACKEND=plain`. Verify: zero warnings and all green.
- [ ] 6.2 Pack the tool, install it from the local package and run a `tools/list` against the installed `sqlbranch mcp`. Verify: five tools and exit code 0.
- [ ] 6.3 Run `openspec validate add-mcp-server --strict`. Verify: it passes.
