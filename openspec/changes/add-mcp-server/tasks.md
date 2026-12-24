# Tasks

Build and unit tests (`dotnet build -warnaserror`, `dotnet test`) are part of every task. Integration tests need Docker, are tagged, and run only with `SQLBRANCH_IT=1`, against the SqlBranch engine container only.

## 1. Confirm the login (spike)

- [ ] 1.1 On a throwaway SqlBranch pool, with SQL Server 2022 and 2025, make a login the owner of an attached branch as in design D3. Verify and record in `docs/research/2026-12-24-mcp-server-facts.md`: it reads and writes its branch; it cannot `USE` or drop another branch or create a database; ownership works again after a reset with the same password; an agent's trigger on `DDL_DATABASE_LEVEL_EVENTS` does not fire on the `sa` statements of D3; sessions in single-user mode can be closed; and what `BACKUP DATABASE ... TO DISK ... WITH FORMAT` does to `/pool/engine/credentials.json`, to another branch's `branch.json` and to an image file. Stop and ask the maintainer if a "cannot" fails or the credentials file can be overwritten.

## 2. Agent logins in Core

- [ ] 2.1 Add the agent option to branch create (D4): owner and key labels, trigger check, login, ownership, undo, and the guest list that script builds still refuse on. Verify: unit tests fail the create at each step and at a cancel, and assert no login, database or folder is left; the existing guest and trigger tests of script builds still pass.
- [ ] 2.2 Add the guard to reset, remove and connect: owner label and key hash checked on the record read under the branch lock. Verify: unit tests for a wrong key, a testing-library branch, an ordinary branch and a name reused between two calls, each with `branch_not_found`, the same message, and no SQL or file change.
- [ ] 2.3 Reset hands the new database to the login, and remove drops the login (D4). Verify: unit tests for a missing login, a failed ownership step that leaves `broken`, a login that cannot be dropped (a warning), and an ordinary branch whose SQL is unchanged apart from the login lookup on remove.
- [ ] 2.4 New password and owner check for an agent's connection string (D3). Verify: unit tests that no password reaches the record or an error text, and that a database owned by `sa` gives `operation_failed` naming `reset_branch`.
- [ ] 2.5 Integration class `AgentLoginIntegrationTests`, in both clone modes: the scenarios of the `branches` delta, "Another branch", "New database", "Not an administrator", "Second call", "Agent dropped its own database" and "Audit trigger in the image". Verify: green with `SQLBRANCH_IT=1`. Document the login, and that opening an agent's branch as `sa` can fire its triggers, in `docs/branches.md`.

## 3. The server

- [ ] 3.1 Reference `ModelContextProtocol.Core` 2.5.0 from `SqlBranch.Cli` and add the new packages to `THIRD-PARTY-NOTICES.md`. Verify: zero warnings; `dotnet list package --include-transitive` for `SqlBranch.Testing` shows no `ModelContextProtocol` package.
- [ ] 3.2 Add `sqlbranch mcp` (D1): serving outside the renderer, stdin and signal handling, metadata for the skill. Leave `mcp` out of the generic check in `NoPromptTests` and give it its own test. Verify: tests that drive the server over in-memory streams for the scenarios of "Tool server command" and "Standard output carries only the protocol", and both `mcp` scenarios of the `cli-output` delta. Document `mcp` in `docs/cli-output.md`.
- [ ] 3.3 Tool definitions, argument checks, result envelope, hints and the committed contract file (D6, D7). Verify: scenarios of "The tools", "Tool hints", "Tool results", "Result version is separate from the CLI's" and "Arguments are checked first"; every result is validated against its output schema in the tests.

## 4. The tools

- [ ] 4.1 `list_images` on both pool formats. Verify: its scenarios, an unreadable catalog, and a check that no backup path or URL is returned.
- [ ] 4.2 `create_branch`: name, handle, lifetime, prune of expired agent branches, warnings. Verify: scenarios of "Create an agent branch", "Agent branches expire", "Expired agent branches are removed on create" and "Warn about databases open to guest", with a fake clock.
- [ ] 4.3 `get_connection_string`, `reset_branch` and `remove_branch` over the handle, with hints. Verify: scenarios of "Only the handle gives access", "Reset and remove an agent branch" and "Environment problems go to the user" with the fake runtime.
- [ ] 4.4 Cancellation, shutdown, logging and redaction (D1, D9). Verify: scenarios of "Cancelled calls clean up", "Shutdown cancels running calls", "One log line per call" and "The engine password stays out of the tools"; the cancel tests run once for each step of a create.
- [ ] 4.5 Integration class `McpServerIntegrationTests`, starting the real `sqlbranch mcp` process: a whole session in both clone modes and on pool formats 1 and 2, "Server restart", "Two agents", "Interrupt during a create", "Engine stopped, then started" and "Pool upgraded while serving". Verify: green with `SQLBRANCH_IT=1`.

## 5. Docs, skill and a real client

- [ ] 5.1 Write `docs/mcp.md`: setup for Claude Code (`claude mcp add --transport stdio sqlbranch -- sqlbranch mcp`, and `.mcp.json`), the tools, handles, lifetime and who deletes, the contract version, and "What this protects against" from design D3 with the result of 1.1. Link it from `README.md`, `docs/README.md` and `docs/agent-skill.md`, and add the change to the 0.3 entry of `CHANGELOG.md` with the older-client notes. Verify: a reviewer finds each item, and a unit test checks that the documented tool table matches the contract file.
- [ ] 5.2 In a real Claude Code session on macOS or Linux with the documented setup, create a branch, run a query with the returned string, reset, remove, and quit during a create. Verify: record the client version, protocol revision, the server's working directory and what was left behind in the research note, and correct `docs/mcp.md` where it differs.
- [ ] 5.3 Update the skill text and regenerate `skills/sqlbranch/`. Verify: scenarios of the `agent-skill` delta, and the committed-copy test passes.

## 6. Integration checks

- [ ] 6.1 From a clean tree run `dotnet clean`, `dotnet build -warnaserror`, `dotnet test`, and with Docker the whole suite with `SQLBRANCH_IT=1` on pool formats 1 and 2, on the default pool and with `SQLBRANCH_IT_POOL_BACKEND=plain`. Verify: zero warnings and all green.
- [ ] 6.2 Pack the tool, install it from the local package and run a `tools/list` against the installed `sqlbranch mcp`. Verify: five tools and exit code 0.
- [ ] 6.3 Run `openspec validate add-mcp-server --strict`. Verify: it passes.
