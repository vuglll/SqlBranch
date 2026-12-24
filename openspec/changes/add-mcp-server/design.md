# Design

## Context

See proposal.md for why, and [the research note](../../../docs/research/2026-12-24-mcp-server-facts.md) for every platform fact used here. What shapes the approach:

- `SqlBranch.Core` already has every branch operation, with cancellation and stable error codes. The testing library uses the same classes, prunes by the label `sqlbranch.owner=testing`, and picks random branch names.
- `sqlbranch branch conn` returns the `sa` password. `sa` can read, change and drop every database on the engine.
- A login that owns its database can write files as the engine's user. The spike overwrote a file with the owner and mode of the credentials file.
- Database triggers run with the rights of whoever fires them.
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

`create_branch` returns `handle` = `<name>.<32 lowercase hex characters>`, 128 bits from the system's random source. The branch record gets two labels: `sqlbranch.owner` = `mcp`, and `sqlbranch.mcp-key` = the SHA-256 of the 32 characters. The tools split the handle, read the record, and compare both labels, the hash in constant time. All three tools do this in Core, on the record read under the branch lock, so a name that was removed and used again is not touched. A string that does not have the form of a handle is refused before any Docker command or SQL.

The lock is tried for 10 seconds, then the call fails with `operation_failed` and a hint to try again. The CLI keeps failing at once.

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

### D3. A login per branch that does not own it

This is the main security decision.

| Option | What the agent can reach | Cost |
|---|---|---|
| A. Return the `sa` string | Every database on the engine, and the SQL Server process. The handle check in D2 would be decoration | None |
| B. A login that owns the branch | Its database, and through `BACKUP`, `RESTORE` and `ADD FILE` the files of the pool, the credentials file included (seen in the spike) | Ownership step on each create and reset |
| **C. A login with roles in the branch (chosen)** | Data and schema of its branch, `public` rights on the server, databases open to `guest` | A user in each branch; some DDL is not possible |
| D. Return no password | Nothing. An agent with a shell would run `sqlbranch branch conn` and get `sa` | The tool is of little use |

**Rights.** The login `sqlbranch_mcp_<branch name>` gets a user in the branch with `db_ddladmin`, `db_datareader`, `db_datawriter`, and `EXECUTE`, `VIEW DEFINITION`, `REFERENCES` and `SHOWPLAN` on the database. The owner stays as the attach left it, `sa`. The user is also denied creating and altering certificates, asymmetric and symmetric keys and assemblies: `db_ddladmin` allows them, `BACKUP CERTIFICATE` writes a file, and an assembly is code in the engine.

**What an agent cannot do**, and `docs/mcp.md` lists: back up or restore; create, drop or rename a database (so EF Core's `EnsureDeleted` fails); add files; change database options such as `READ_COMMITTED_SNAPSHOT`, or scoped configuration; create users or roles; read other databases. A migration that needs one of these has to run in a branch made with the CLI.

**Users already in the image.** The user name is `sqlbranch_` and 12 random hex characters, picked again if the image has it. The image's own users, roles and grants are not changed. A `DENY` to `public` also applies to the agent. A `DENY` to a custom role does not, because the agent is not a member.

**Where SqlBranch runs SQL as `sa`.** A trigger the agent planted must not run as `sa`.

| Operation | At server level | Inside the branch's database |
|---|---|---|
| Create | attach, `CREATE LOGIN` | `CREATE USER`, `ALTER ROLE`, `GRANT`, `DENY`, before the agent has a password |
| Reset | `ALTER LOGIN`, `KILL`, `ALTER DATABASE`, `DROP DATABASE`, attach | The same four, on fresh image files and with the login disabled |
| Remove, prune | `ALTER LOGIN`, `KILL`, `ALTER DATABASE`, `DROP DATABASE`, `DROP LOGIN` | nothing |
| List, status | reads of `sys.databases`, `sys.master_files`, `sys.sql_logins` | nothing |
| `get_connection_string` | the same reads, `ALTER LOGIN` | One read of `sys.database_principals`, by three-part name from `master` |

`ALTER DATABASE`, `DROP DATABASE` and login statements raise server-level events only, and a read raises none, so no database trigger fires. The four statements in the last column do fire the image's own triggers. That is code the user put in the image, not the agent's. If a trigger refuses, create is undone; a reset leaves the branch `broken`.

A person who opens an agent's branch as `sa`, for example with `branch conn`, can run the agent's triggers as `sa`. The docs warn about it.

**Owner-run modules.** An agent cannot create a module that runs as the owner. But if the image has one that calls a procedure or fires a table trigger, the agent can change what is called, and that code then has the owner's rights in the branch. Microsoft warns about this for `db_ddladmin`. Refusing such images would block many ordinary databases, so it is documented.

**Passwords.** `get_connection_string` sets a new random password each time and stores nothing. Storing it would put a second secret in the pool. Deriving it from the `sa` password would let its holder guess at a weak one offline. The cost is that a second call breaks new connections made with the first string; the tool description says so.

**What remains open.** Databases that grant `CONNECT` to `guest`. Names of databases, and of folders through `xp_dirtree`. Disk and CPU. Application locks: any login can take locks in `master`, SqlBranch's own included, and so make other commands fail with "busy". These are documented, not solved.

### D4. The login's life, in Core

**Identity.** Core generates the login's SID before it creates the login and stores it in the record as label `sqlbranch.mcp-sid`. The first 8 bytes are a hash of a fixed text and the branch name, the other 8 are random. A login is changed or dropped only when its name and SID both match the record. Without a record, `branch prune` and `status` recognize a leftover by its name and the hash part of the SID. BACPAC builds already record a SID before the login exists.

**Create.** Under the branch lock: check that no folder, database or login has the name (a taken name means the server picks another), make the folder, write the record with expiry and labels, clone, attach, create the login with a password no one knows, add the user and rights. Undo runs in reverse and deletes the folder last. If the database or login cannot be removed, the record stays, so a prune after the expiry can finish. While the clone runs, `branch list` shows the branch as `broken`. Ordinary creates keep today's order.

**Reset**, also from the CLI when the record's owner label is `mcp`:

1. Check the image and the login. Stop if the name belongs to a login with another SID.
2. Clone the new files next to the old ones.
3. Disable the login and close its sessions.
4. Write `broken` to the record. If that fails, stop: nothing was dropped.
5. Drop the old database, move the files, attach.
6. Create the login if it is missing, with the recorded SID. Add the user and rights.
7. Write the record without `broken`, then enable the login.

Every failure and cancel after step 3 enables the login again. Before the drop, it also clears `broken`. After it, the branch is `broken` and a second reset repairs it. If the process is killed while the login is disabled, `get_connection_string` or a reset enables it. An administrator who wants to lock an agent out should remove the branch.

Today the reset ignores a failed write of `broken`. For agent branches it does not, because the tools decide on that state.

**Remove**, in the one method that `rm`, `prune` and the testing library share: disable the login, close its sessions, drop the database, drop the login, delete the folder. A login that cannot be dropped is an error and keeps the record. A login with another SID is left alone with a warning. The check that a database's files are in the branch's folder stays as it is: without ownership an agent cannot move or add files.

**Prune** then takes the branch lock for each leftover agent login, looks again for a record, and drops it. A held lock means a create is running, so it is left out. The testing library's prune skips this step.

**A 0.2.x client** does none of this. After its reset the agent's user is missing, which `get_connection_string` detects. After its remove the login is a leftover for `branch prune`.

Alternatives: login work in the CLI project only (a person's reset would break the agent's string); a `NOT FOUND`-tolerant drop by name (could delete someone else's login).

### D5. Lifetime

Default 4 hours, maximum 24 hours. The CLI's 1 hour fits a test run; an agent session is often longer, and losing the database in the middle costs more than a thin branch does. Over the limit is an error, not a silent cut, so the agent knows what it got. An agent that needs longer creates a new branch.

Only `branch prune` cleans up expired branches. No tool does, and neither does the server at start or exit: a create that also deletes is a surprise, clients kill the server within half a second, and branches are meant to survive a restart. The cost is that expired branches stay on disk until someone runs `branch prune`. The tool description asks the agent to remove its branch, and `docs/mcp.md` shows how to schedule the prune.

### D6. Tools and results

| Tool | Input | Result besides `schemaVersion`, `ok`, `warnings` |
|---|---|---|
| `list_images` | none | `images[]`: `name`, `imageVersion`, `sizeBytes`, `builtAt`, `isDefault` |
| `create_branch` | `image?`, `ttl?` | `branch`: `handle`, `name`, `image`, `imageVersion`, `cloneMode`, `server`, `database`, `expiresAt` |
| `get_connection_string` | `handle` | `connectionString`, `server`, `database`, `user` |
| `reset_branch` | `handle` | `branch`: `name`; `connectionStringValid`, `hint?` |
| `remove_branch` | `handle` | `branch`: `name` |

- Failures are normal results with the error flag, so the model can read them. Only an unknown tool or a malformed request is a protocol error.
- Codes are the CLI's; none is new. Core's messages name CLI commands, which an agent should not always run, so `error.hint` says what to do with the tools or what to ask the user. It matters most for `pool_upgrade_required`, since the upgrade cannot be undone.
- `get_connection_string` is marked destructive and not read-only: it ends the earlier password for new logins. Open and pooled sessions go on.
- An image without a version on a format-2 pool (written by a 0.2.x client after the upgrade) is refused with a hint. Giving it one writes to the image, and no tool may do that.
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

The connection string is built by its own function from the branch login's name and new password. Its result type has no way to hold the engine's credentials, unlike the one behind `branch conn`. Only the `connectionString` field of that type skips redaction, in the structured content and in its text copy.

Everything else passes through the redactor. The handle and the new password are registered for the length of one call, on top of the process-wide list, so a long-running server does not collect them. Statements that contain a password report a fixed text when they fail, not the engine's message. The log has one line per call without arguments. Docker child processes have their own pipes, so they cannot write to the protocol stream.

## Risks / Trade-offs

- [A user believes agents are sandboxed] → README and `docs/mcp.md` state the limits of D3 next to the setup steps, and advise not to give an untrusted agent a shell on the same machine.
- [The permission list was tested on plain databases, on SQL Server 2022 only] → Task 1.1 repeats it on real branches, on 2022 and 2025, and stays in the suite. If a denied item is allowed there, stop and ask before group 2.
- [The denials for certificates, keys and assemblies are not tested yet] → Task 1.1. If they do not hold, remove that scenario and document the limit.
- [An image with owner-run modules lets the agent gain the owner's rights, and with them `BACKUP`] → Documented. `harden-credentials-file` protects the most valuable file.
- [A client kills the server during a create] → The record is written before the clone, so the branch is listed and pruned after its expiry. Only a kill between making the folder and writing the record leaves a folder that `status` reports, as for a killed CLI today.
- [Expired branches pile up because no one runs `branch prune`] → `status` counts them, as today, and the docs show a scheduled prune.
- [Raised `Microsoft.Extensions.*` 11.0.1 next to SqlClient and the Azure SDK] → The scratch project built without warnings. The full integration suite in group 6 covers runtime behavior.
- [An agent creates many branches] → Expiry, and `pool_full` in copy mode. A limit can come later without a contract change.
- [The SDK moves fast] → One pinned package, used in one folder of `SqlBranch.Cli`.

## Migration Plan

Nothing to migrate. Without `sqlbranch mcp` no login is created and no behavior changes. To go back, run `sqlbranch branch rm` for the agent branches before installing an older version, so their logins go too.
