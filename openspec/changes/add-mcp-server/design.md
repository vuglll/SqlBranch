# Design

## Context

See proposal.md for why, and [the research note](../../../docs/research/2026-12-24-mcp-server-facts.md) for every platform fact used here. What shapes the approach:

- `SqlBranch.Core` already has every branch operation, with cancellation and stable error codes. The testing library uses the same classes, prunes by the label `sqlbranch.owner=testing`, and picks random branch names.
- `sqlbranch branch conn` returns the `sa` password. `sa` can read, change and drop every database on the engine.
- Script builds already run as a login that owns only the build database. Integration tests show that it cannot enter or drop another branch.
- `CliApp` renders one result document per command and gives handlers nothing that reads input. `mcp` needs a way around both.

## Goals / Non-Goals

**Goals:**

- The limits hold in the server, not in a tool description.
- One code path for create, reset and remove, shared with the CLI.

**Non-Goals:**

- Containing an agent that has a shell, Docker access or hostile intent (D3).

## Decisions

### D1. Use the official SDK, the Core package only

`SqlBranch.Cli` references `ModelContextProtocol.Core` 2.5.0, pinned. The five tools are registered through its low-level list and call handlers, so names, schemas and texts are ours and the committed contract (D7) can be compared byte for byte. `mcp` runs outside the result renderer. Dependabot proposes updates like for any package.

| | SDK (chosen) | Small hand-written server |
|---|---|---|
| Protocol | Both the 2026-07-28 revision and the older handshake, seen working | We write and test both, plus cancellation and error rules |
| Next revision | A package update | Our work. The last revision removed the handshake and changed every result |
| Dependencies | Three new assemblies, two raised, about 2.2 MiB | None |
| Risk | Frequent releases (five between 2026-10-20 and 2026-12-18), one major version already replaced | Subtle client incompatibilities |

The full `ModelContextProtocol` package was rejected: it adds hosting packages, and attribute-based tools would make the schemas depend on SDK versions.

The SDK does not cancel a running call at end of file, and SIGINT kills the process. So the server wraps standard input to notice its end, registers SIGINT and SIGTERM, and cancels one token that every call is linked to. It then waits for the calls to finish their cleanup.

### D2. The handle proves who created the branch

`create_branch` returns `handle` = `<name>.<32 lowercase hex characters>`, 128 bits from the system's random source. The branch record gets two labels: `sqlbranch.owner` = `mcp`, and `sqlbranch.mcp-key` = the SHA-256 of the 32 characters. The tools split the handle, read the record, and compare both labels, the hash in constant time. For reset and remove this happens inside Core, on the record read under the branch lock, so a name that was removed and used again is not touched. `get_connection_string` takes the same lock.

What the check covers:

- **Restarts.** Nothing is kept in the process.
- **Two agents.** Neither has the other's handle, whether they use two servers or share one.
- **CLI users.** `--label` refuses `sqlbranch.` keys, so no one can mark an ordinary branch as an agent's by accident.

What it does not cover: anyone who can write to the pool or log in as `sa` can write any label, but they can already do everything the tools can. A handle is also in the agent's transcript, and whoever reads that can use it until the branch is gone. An agent that loses its handle cannot clean up; the branch then goes when it expires.

Labels are used because older clients keep them on a reset, while they drop unknown fields of `branch.json`.

Alternatives:

- The owner label alone: survives restarts, but any agent could remove any other agent's branch.
- A session ID per server process: separates agents, but after a restart the agent has lost its branch, and clients do restart servers.
- A state file on the client: needs locking and cleanup, and breaks when the client moves.
- The random name as the only secret: names show in `branch list` and `sys.databases`.

### D3. A login per branch instead of the `sa` password

This is the main security decision.

| Option | What the agent can reach | Cost |
|---|---|---|
| A. Return the `sa` string and document it | Every database on the engine, including other people's branches, and the SQL Server process itself. The handle check in D2 would then be decoration, and the password outlives the branch, in a transcript | None |
| **B. A login that owns only the branch (chosen)** | Its own database, `public` rights on the server, and databases open to `guest` | Login work in create, reset and remove; the limits below |
| C. Do not return a password | Nothing. An agent without a shell cannot use its branch. One with a shell runs `sqlbranch branch conn` and gets `sa` | The tool is of little use |

**How B works.** The login is `sqlbranch_mcp_<branch name>`, created with a generated password and the branch as default database. After the attach, `ALTER AUTHORIZATION` makes it the owner, the same pattern script builds use. Reset repeats that step on the new files. The login's identity and password do not change, so the agent's string keeps working.

**Owner, not a `db_owner` member.** Adding a member runs `CREATE USER` in the database and leaves `sa` as owner. Ownership needs one statement, is already tested here, and leaves no `sysadmin` owner for a planted module to exploit. A smaller set of roles (read, write, DDL) would also block `BACKUP`, but breaks migrations that create users or change database options.

**Passwords.** `get_connection_string` sets a new random password each time and stores nothing. Storing it would put a second secret in the pool. Deriving it from the `sa` password would let its holder guess at a weak `sa` password offline. The cost is that a second call breaks new connections made with the first string; the tool description says so.

**`sa` never works inside an agent's database.** Triggers run with the rights of whoever fires them, so an agent could plant one and wait for `sa`. After the agent has the login, SqlBranch runs only server-level statements about the branch (`ALTER LOGIN`, `ALTER DATABASE`, `DROP DATABASE`, `KILL`) and reads of catalog views, none of which fire database triggers. Reset hands over ownership on fresh files, before the agent can connect to them. A person who opens an agent's branch as `sa` does take that risk; `docs/mcp.md` says so.

**What B costs and does not stop:**

- Images with an enabled trigger on ownership changes are refused with `ddl_trigger`, the rule script builds have. Turning the trigger off and on again would work, but changes the user's data behind their back and can fail halfway.
- The login cannot create databases or read most server views. An EF Core test that calls `EnsureDeleted` and `EnsureCreated` loses its database; `reset_branch` brings it back.
- Databases that grant `CONNECT` to `guest` stay open to it. Script builds refuse to run in that case. Here a refusal would block every agent as soon as one such branch exists, so `create_branch` warns instead.
- The owner may run `BACKUP DATABASE ... TO DISK`, which writes as the engine's user. The credentials file and branch files may be within reach of a deliberate overwrite. Not verified: task 1.1 finds out, and its result goes into the docs. Script builds have the same exposure today.
- It can fill the pool, or slow the engine, for everyone.

So B protects against mistakes and leaked strings, not against an attacker.

### D4. Where the login lives in Core

- **Create** takes an optional agent flag. After the attach it checks the ownership triggers, creates the login and hands over the database. The existing undo also drops the login. The guest check becomes a list that script builds refuse on and `create_branch` turns into warnings.
- **Reset** does the login step when the record's owner label is `mcp`, for the CLI too. It closes the login's sessions before the drop, so a branch the agent put in single-user mode can be reset. It creates the login when it is missing. The record stays `broken` until ownership is handed over.
- **Remove** looks for the login by name, in the one method that `rm`, `prune` and the testing library share. It disables the login, closes its sessions, drops the database and folder, then drops the login. A login left at the end is a warning, because it opens nothing.

A 0.2.x client does none of this. After its reset `sa` owns the database, which `get_connection_string` detects by comparing the owner. After its remove, a login without a database stays on the engine until `teardown`. Names are random, so it is not picked up by a later branch.

Alternative: do the login work in the CLI project only. Rejected, because a person's `branch reset` would then break the agent's string and `branch prune` would leave logins behind.

### D5. Lifetime

Default 4 hours, maximum 24 hours. The CLI's 1 hour fits a test run; an agent session is often longer, and losing the database in the middle costs more than a thin branch does. Over the limit is an error, not a silent cut, so the agent knows what it got. An agent that needs longer creates a new branch.

`create_branch` calls the pruner with owner `mcp`, as the testing library does with its own label. No cleanup at exit: clients kill the server within half a second, and branches are meant to survive a restart. No cleanup at start: clients start the server in every session, also with the engine stopped. If no one creates a branch or runs `branch prune` again, the last expired branches stay on disk.

### D6. Tools and results

| Tool | Input | Result besides `schemaVersion`, `ok`, `warnings` |
|---|---|---|
| `list_images` | none | `images[]`: `name`, `imageVersion`, `sizeBytes`, `builtAt`, `isDefault` |
| `create_branch` | `image?`, `ttl?` | `branch`: `handle`, `name`, `image`, `imageVersion`, `cloneMode`, `server`, `database`, `expiresAt` |
| `get_connection_string` | `handle` | `connectionString`, `server`, `database`, `user` |
| `reset_branch` | `handle` | `branch`: `name`, `image`, `imageVersion`, `cloneMode` |
| `remove_branch` | `handle` | `branch`: `name` |

- Failures are normal results with the error flag, so the model can read them. Only an unknown tool or a malformed request is a protocol error.
- Codes are the CLI's; none is new. Core's messages name CLI commands, which an agent should not always run, so `error.hint` says what to do with the tools or what to ask the user. It matters most for `pool_upgrade_required`, since the upgrade cannot be undone.
- `create_branch` returns no password, so the secret is only in the one result that needs it.
- Settings and the pool format are read again on every call. That covers an upgrade or a config change while the server runs, and lets the server start when nothing is ready.
- Settings come from the server's working directory or `--config`. The directory Claude Code uses is not documented, so the docs show `--config ${CLAUDE_PROJECT_DIR:-.}/.sqlbranch.yml` for projects that have a config file.
- The server instructions (under 4,096 characters) give the order of the calls, the lifetime, and the advice to keep the connection string out of files and output.

Rejected: a tool that runs SQL (a client, with result limits and types, is a feature of its own), and a list of the agent's branches (without handles it could not be acted on).

### D7. Versioning

Tool results carry their own `schemaVersion`, 1, a constant apart from the CLI's. The shapes differ, and a CLI change should not look like a tool change. Adding an optional input, a result field or a tool does not raise it. A committed file with the names, schemas and hints is compared in the unit tests, like the committed skill. The server's own version is the SqlBranch version.

Alternative: return the CLI's JSON unchanged. Rejected: it has fields an agent should not see (`backupUrl`, branch names of others) and ties the two contracts together.

### D8. The skill and the server

The skill stays for agents that have a shell, and is the only one of the two that explains how to work with a branch. It now says to prefer the tools when they exist. `mcp` is an ordinary entry in the command metadata, so the reference is generated. The server does not ship the skill, and `skill export` does not write client configuration.

### D9. Secrets and logs

The `sa` password, each generated password and each handle are registered with the redactor, and error texts and log lines pass through it. The result of `get_connection_string` does not. The log has one line per call without arguments. Docker child processes have their own pipes, so they cannot write to the protocol stream.

## Risks / Trade-offs

- [A user believes agents are sandboxed] → README and `docs/mcp.md` state the limits of D3 next to the setup steps, and advise not to give an untrusted agent a shell on the same machine.
- [`BACKUP` by the login can damage the pool] → Measured in task 1.1. If it can overwrite the credentials file, stop and ask before group 2.
- [A client kills the server during a create] → The next prune removes what has a record. A folder without one is reported by `status`, as for a killed CLI today.
- [Raised `Microsoft.Extensions.*` 11.0.1 next to SqlClient and the Azure SDK] → The scratch project built without warnings. The full integration suite in group 6 covers runtime behavior.
- [An agent creates many branches] → Expiry, and `pool_full` in copy mode. A limit can come later without a contract change.
- [The SDK moves fast] → One pinned package, used in one folder of `SqlBranch.Cli`.

## Migration Plan

Nothing to migrate. Without `sqlbranch mcp` no login is created and no behavior changes. To go back, run `sqlbranch branch rm` for the agent branches before installing an older version, so their logins go too.
