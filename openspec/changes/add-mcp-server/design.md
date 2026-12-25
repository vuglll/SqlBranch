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
- One code path for create and remove, shared with the CLI.

**Non-Goals:**

- Containing an agent that has a shell, Docker access or hostile intent (D3).
- Resetting an agent branch. The agent removes it and creates a new one. The draft `add-mcp-reset` holds the open problems.

## Decisions

### D1. Use the official SDK, the Core package only

`SqlBranch.Cli` references `ModelContextProtocol.Core` 2.5.0, pinned. The four tools are registered through its low-level list and call handlers, so names, schemas and texts are ours and the committed contract (D7) can be compared byte for byte. `mcp` runs outside the result renderer. Dependabot proposes updates like for any package.

| | SDK (chosen) | Small hand-written server |
|---|---|---|
| Protocol | Both the 2026-07-28 revision and the older handshake, seen working | We write and test both, plus cancellation and error rules |
| Next revision | A package update | Our work. The last revision removed the handshake and changed every result |
| Dependencies | Three new assemblies, two raised, about 2.2 MiB | None |
| Risk | Frequent releases (five between 2026-10-20 and 2026-12-18), one major version already replaced | Subtle client incompatibilities |

The full `ModelContextProtocol` package was rejected: it adds hosting packages, and attribute-based tools would make the schemas depend on SDK versions.

The SDK does not cancel a running call at end of file, and SIGINT kills the process. So the server wraps standard input to notice its end, registers SIGINT and SIGTERM, and cancels one token that every call is linked to. It then waits up to 30 seconds for the calls to finish their cleanup. After that, or on a second signal, it exits with code 1.

### D2. The handle proves who created the branch

`create_branch` returns `handle` = `<name>.<32 lowercase hex characters>`, 128 bits from the system's random source. The branch record gets two labels: `sqlbranch.owner` = `mcp`, and `sqlbranch.mcp-key` = the SHA-256 of the 32 characters. The tools split the handle, read the record, and compare both labels, the hash in constant time. Both tools that take a handle do this in Core, on the record read under the branch lock, so a name that was removed and used again is not touched. A string that does not have the form of a handle is refused before any Docker command or SQL.

The lock is tried for 10 seconds, then the call fails with `operation_failed` and a hint to try again. The CLI keeps failing at once.

What the check covers:

- **Restarts.** Nothing is kept in the process.
- **Two agents.** Neither has the other's handle, whether they use two servers or share one.
- **CLI users.** `--label` refuses `sqlbranch.` keys, so no one can mark an ordinary branch as an agent's by accident.

What it does not cover: anyone who can write to the pool or log in as `sa` can write any label, but they can already do everything the tools can. A handle is also in the agent's transcript, and whoever reads that can use it until the branch is gone. An agent that loses its handle cannot clean up; the branch then goes when it expires.

Labels are used because older clients keep them when they reset a branch, while they drop unknown fields of `branch.json`.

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
| B. A login that owns the branch | Its database, and through `BACKUP`, `RESTORE` and `ADD FILE` the files of the pool, the credentials file included (seen in the spike) | Ownership step on each create |
| **C. A login with roles in the branch (chosen)** | Data and schema of its branch, `public` rights on the server, databases open to `guest` | A user in each branch; some DDL is not possible |
| D. Return no password | Nothing. An agent with a shell would run `sqlbranch branch conn` and get `sa` | The tool is of little use |

**Rights.** The login `sqlbranch_mcp_<branch name>` gets a user in the branch with:

- the roles `db_ddladmin`, `db_datareader` and `db_datawriter`;
- `EXECUTE`, `VIEW DEFINITION`, `REFERENCES` and `SHOWPLAN` on the database;
- a `DENY` on `BACKUP DATABASE` and `BACKUP LOG`, in case the image grants them to `public`;
- a `DENY` on creating and altering certificates, asymmetric and symmetric keys and assemblies. `db_ddladmin` allows them, `BACKUP CERTIFICATE` writes a file, and an assembly is code in the engine;
- a `DENY CONTROL` on each certificate and key the image already has. Without it, the `VIEW DEFINITION` above would be enough to export one to a file. The cost is that the agent cannot decrypt data with the image's keys.

The owner stays as the attach left it, `sa`.

**What an agent cannot do** with its own rights, and `docs/mcp.md` lists: back up or restore; create, drop or rename a database (so EF Core's `EnsureDeleted` fails); add files; change database options such as `READ_COMMITTED_SNAPSHOT`, or scoped configuration; create users or roles; read other databases. A migration that needs one of these has to run in a branch made with the CLI.

**Users already in the image.** The user name is `sqlbranch_` and 12 random hex characters, picked again if the image has it. The image's own users, roles and grants are not changed. SqlBranch leaves every `DENY` in place. One given to `public` also applies to the agent; one given to a custom role does not, because the agent is not a member. Neither is a wall: a procedure the agent creates in the `dbo` schema reads other `dbo` tables through ownership chaining, whatever is denied to `public`. The docs say so. An image that is read-only, or that denies `CONNECT` to `public`, is refused with its own hint.

**Where SqlBranch runs SQL as `sa`.** A trigger the agent planted must not run as `sa`.

| Operation | At server level | Inside the branch's database |
|---|---|---|
| Create | attach, `CREATE LOGIN`, `ALTER DATABASE` | Reads of users and keys, then `CREATE USER`, `ALTER ROLE`, `GRANT`, `DENY`, before anyone else can enter |
| Remove, prune | `ALTER LOGIN`, `KILL`, `ALTER DATABASE`, `DROP DATABASE`, `DROP LOGIN` | nothing |
| List, status | reads of `sys.databases`, `sys.master_files`, `sys.sql_logins` and the management records | nothing |
| `get_connection_string` | the same reads, `ALTER LOGIN`, and `HAS_DBACCESS` as the login, from `master` | One read of `sys.database_principals`, by three-part name from `master` |

`ALTER DATABASE`, `DROP DATABASE` and login statements raise server-level events only, and a read raises none, so no database trigger fires. The setup statements in the last column do fire the image's own triggers. That is code the user put in the image, because no one else can enter before the setup is done:

**Closed until ready.** The attach uses `FOR ATTACH WITH RESTRICTED_USER`, so there is no moment between the attach and an `ALTER DATABASE` in which the database is open. SQL Server then admits only members of `db_owner`, `dbcreator` and `sysadmin`. The last two are administrators' own choice. For the first, SqlBranch reads `dbo` and the members of `db_owner`, nested roles included, from the catalog before its first change. It refuses and drops the database when one is `guest` or has the SID of a login on this engine that is not a `sysadmin`. `SET MULTI_USER` comes last.

*What this leaves open:* a login that matches an owner in the image can enter between the attach and the refusal. If it changes the image's members or triggers in that moment, the check can miss it, and its trigger can run as `sa` during the setup. Only an administrator can make such a login, because the logins of agents get random SIDs. An image that makes `guest` a member of `db_owner` would open the same moment to other agents; task 1.2 checks whether SQL Server allows that. It also checks which SID `dbo` has right after an attach. If the attach always sets it to `sa`, an owner outside `db_owner`'s member list is no risk, and the scenario "Owner of the image matches a login" is dropped. `docs/mcp.md` says this next to the guarantee.

A person who opens an agent's branch as `sa`, for example with `branch conn`, can run the agent's triggers as `sa`. The docs warn about it.

**Owner-run modules.** An agent cannot create a module that runs as the owner. But if the image has one that calls a procedure or fires a table trigger, the agent can change what is called, and that code then has the owner's rights in the branch. That includes `BACKUP`, which can overwrite files SQL Server's user may write, such as another branch's `branch.json`. Microsoft warns about this for `db_ddladmin`. Refusing such images would block many ordinary databases, so it is documented, in the proposal and in `docs/mcp.md`, next to the guarantee.

**Passwords.** `get_connection_string` sets a new random password each time and stores nothing. Storing it would put a second secret in the pool. Deriving it from the `sa` password would let its holder guess at a weak one offline. The cost is that a second call breaks new connections made with the first string; the tool description says so.

**What remains open.** Databases that grant `CONNECT` to `guest`. Names of databases, and of folders through `xp_dirtree`. Disk and CPU. Application locks: any login can take locks in `master`, SqlBranch's own included, and so make other commands fail with "busy". These are documented, not solved.

### D4. The login's life, in Core

**Management record.** Core generates a random 16-byte SID and creates the login and a row with its name and SID in one transaction. The row is in the table `dbo.sqlbranch_agent_logins` in `master`, which only `sysadmin` can read or write. A row is never added for a login that already exists. SqlBranch changes or drops a login only when the row holds the same name and full SID. An old client that removes the branch leaves both, so prune can still prove whose login it is.

`master` is where the login itself lives, so both exist or are lost together. The first create makes the table; when two do so at once, the second goes on with the table it finds. A missing table means "no records".

*Rejected:* a record in the pool (an `init` of 0.2.2 gives every pool file to SQL Server's user), and a hash of the branch name inside the SID (it does not prove who made the login).

**A lock for the file scripts.** A script in the container goes on when its client or SQL session is gone, so the branch lock alone does not cover it. For an agent branch, every script that publishes, clones or deletes files first takes an exclusive `flock` on `/tmp/sqlbranch-<branch name>.lock` in the engine container. The script and its `cp` hold it until they end. The file contains the ID of the current attempt: create writes it first, and undo, remove and prune clear it. A publish or clone script that does not find its own ID there does nothing. An ordinary create takes the lock and clears the ID while it makes its folder.

Create and remove take the branch lock, then wait for this one, 10 seconds in all, and otherwise say that the branch is busy. Prune does not wait and skips the name. SqlBranch never ends a running copy. One that hangs keeps this branch name busy until the engine restarts; `docs/mcp.md` says so.

**Create**, under the branch lock:

1. Check that no folder, database, login or management record has the name. If one does, the server picks another.
2. One script makes the folder `/pool/branches/.new-<name>-<attempt ID>`, writes the branch record with its expiry into it, and renames it to `<name>`. The rename fails when `<name>` exists. Listings skip names with a dot, in 0.2.x too.
3. Clone, attach restricted, check the owners (D3).
4. Create the login, with a password no one knows, and its management record. Add the user, roles, grants and denials in one transaction.
5. Open the database (`MULTI_USER`) and check that the login can connect.

Undo first waits up to 10 seconds for the file lock. Then it runs in reverse: database, login, management record, data files, branch record and folder. If a copy is still running or a step fails, the rest stays, so a prune after the expiry can finish. Until the attach, `branch list` shows the branch as `broken`, because it has no database. Ordinary creates keep today's order.

**After a lost session** another command may have the name. Create does not go on. It opens a new session, waits up to 10 seconds for both locks, and undoes its work only when the record in the folder has its own `sqlbranch.mcp-key`. Otherwise it changes nothing.

**Remove**, in the one method that `rm`, `prune` and the testing library share: disable the login, close its sessions, drop the database, drop the login, delete the management record once the login is gone, delete the data files, then the branch record and folder. A login that cannot be dropped is an error, and both records stay. A login without a matching management record is left alone with a warning. When `branch.json` cannot be read, a management record or a login with the branch's name makes it an agent branch. The check that a database's files are in the branch's folder stays as it is: with its own rights an agent cannot move or add files.

**Sweep in `branch prune`.** For each login named `sqlbranch_mcp_<name>`, each management record and each `.new-<name>-*` folder, prune takes both locks, or skips the name when one is held. Under the locks it reads again:

| Found | Action |
|---|---|
| The record of an agent branch | Nothing to do |
| Any other branch record, readable or not, a folder, or a database of that name | Leave everything, warn |
| None of these; management record matches name and full SID | Drop the login, then the management record |
| None of these; management record, but no login | Delete the management record |
| None of these; no management record, or another SID | Leave the login, warn |

A `.new-` folder holds only a record and is deleted. A read that fails is never "not there". `status` uses the same rules and changes nothing. A login with only the name, and no management record, folder or database, is a warning there too: nothing of SqlBranch's is wrong. The testing library's prune skips the sweep.

**`branch reset`** reads the owner label under the branch lock and refuses an agent branch. The code for other branches does not change.

**A 0.2.x client** on a format-1 pool knows none of this. If it resets an agent branch, the new database has no user for the login. The agent can no longer connect, `get_connection_string` says to create a new branch, and remove and prune still work. If it removes the branch, the login is a leftover for `branch prune`.

**`get_connection_string`**, under the branch lock: check the branch record, the database, and the login against its management record. Check that the login is enabled, that the database has its user, and that `HAS_DBACCESS`, asked as that login, is 1. Only then set the new password. If the answer is lost after that, the agent calls again.

*Rejected:* login work in the CLI project only (`rm` and `prune` would leave logins behind), and dropping by name (could delete someone else's login).

### D5. Lifetime

Default 4 hours, maximum 24 hours. The CLI's 1 hour fits a test run; an agent session is often longer, and losing the database in the middle costs more than a thin branch does. Over the limit is an error, not a silent cut, so the agent knows what it got. An agent that needs longer creates a new branch.

Only `branch prune` cleans up expired branches. No tool does, and neither does the server at start or exit: a create that also deletes is a surprise, clients kill the server within half a second, and branches are meant to survive a restart. The cost is that expired branches stay on disk until someone runs `branch prune`. The tool description asks the agent to remove its branch, and `docs/mcp.md` shows how to schedule the prune.

### D6. Tools and results

| Tool | Input | Result besides `schemaVersion`, `ok`, `warnings` |
|---|---|---|
| `list_images` | none | `images[]`: `name`, `imageVersion`, `sizeBytes`, `builtAt`, `isDefault` |
| `create_branch` | `image?`, `ttl?` | `branch`: `handle`, `name`, `image`, `imageVersion`, `cloneMode`, `server`, `database`, `expiresAt` |
| `get_connection_string` | `handle` | `connectionString`, `server`, `database`, `user` |
| `remove_branch` | `handle` | `branch`: `name` |

- Failures are normal results with the error flag, so the model can read them. Only an unknown tool or a malformed request is a protocol error.
- Codes are the CLI's; none is new. Core's messages name CLI commands, which an agent should not always run, and can hold raw diagnostics, so they are not passed on (D9). `error.hint` says what to do with the tools or what to ask the user. It matters most for `pool_upgrade_required`, since the upgrade cannot be undone.
- `get_connection_string` is marked destructive and not read-only: it ends the earlier password for new logins. Open and pooled sessions go on.
- An image without a version on a format-2 pool (written by a 0.2.x client after the upgrade) is refused with a hint. Giving it one writes to the image, and no tool may do that.
- `create_branch` returns no password, so the secret is only in the one result that needs it.
- Settings and the pool format are read again on every call. That covers an upgrade or a config change while the server runs, and lets the server start when nothing is ready or the config file is missing or not valid.
- Settings come from the server's working directory or `--config`. The directory Claude Code uses is not documented, so the docs show `--config ${CLAUDE_PROJECT_DIR:-.}/.sqlbranch.yml` for projects that have a config file.
- The server instructions (under 4,096 characters) give the order of the calls, the lifetime, how to start over (remove, then create), and the advice to keep the connection string out of files and output.

Rejected: a tool that runs SQL (a client, with result limits and types, is a feature of its own), and a list of the agent's branches (without handles it could not be acted on).

### D7. Versioning

Tool results carry their own `schemaVersion`, 1, a constant apart from the CLI's. The shapes differ, and a CLI change should not look like a tool change. Adding an optional input, a result field or a tool does not raise it. A committed file with the names, schemas and hints is compared in the unit tests, like the committed skill. The server's own version is the SqlBranch version.

Alternative: return the CLI's JSON unchanged. Rejected: it has fields an agent should not see (`backupUrl`, branch names of others) and ties the two contracts together.

### D8. The skill and the server

The skill stays for agents that have a shell, and is the only one of the two that explains how to work with a branch. It now says to prefer the tools when they exist. `mcp` is an ordinary entry in the command metadata, so the reference is generated. The server does not ship the skill, and `skill export` does not write client configuration.

### D9. Secrets and logs

**Results.** The connection string is built by its own function from the branch login's name and new password. Its result type has no way to hold the engine's credentials, unlike the one behind `branch conn`. `connectionString` and `branch.handle` of a successful result are returned as they are; the redactor would destroy them.

**Errors.** The server never forwards the message of a Core error. Core errors get a cause and a few named values (image, limit, path of a config file). The server has its own text for each code and cause, and a general one for each code. Unknown failures become `operation_failed` with a fixed text. Argument errors name the argument, not its value, so `handle` is never repeated.

**At the source.** When reading the credentials file fails, Core today puts the first line of Docker's error output into the message. The file travels as base64, which the redactor does not recognize. Core drops that text and keeps only the exit code, for the CLI too.

**Logs.** One line per call: tool, outcome, time, and the branch name after the handle was found valid. No arguments and no exception texts; SDK logging is limited to its own fixed messages. The redactor stays as a second net, with the handle and new password registered for the length of one call. Docker child processes have their own pipes, so they cannot write to the protocol stream.

*Rejected:* redacting Core's messages. It only finds secrets it knows, in the form it knows.

## Risks / Trade-offs

- [A user believes agents are sandboxed] → README and `docs/mcp.md` state the limits of D3 next to the setup steps, and advise not to give an untrusted agent a shell on the same machine.
- [The permission list was tested on plain databases, on SQL Server 2022 only] → Task 1.1 repeats it on real branches, on 2022 and 2025, and stays in the suite. If a denied item is allowed there, stop and ask before group 2.
- [The denials for certificates, keys and assemblies are not tested yet] → Task 1.1. If one does not hold, stop and ask, as for every promised denial.
- [An image with owner-run modules lets the agent gain the owner's rights, and with them `BACKUP`] → Documented. `harden-credentials-file`, which ships first, protects the most valuable file. The draft `seal-pool-records` would protect the next ones.
- [A client kills the server during a create] → The folder appears together with its record, so the branch is listed and pruned after its expiry (D4).
- [`RESTRICTED_USER` on attach, or the setup in one transaction, does not work as documented on 2022 or 2025] → Task 1.2 tests both before group 2. Stop and ask if one fails.
- [A copy that never ends keeps its branch name busy] → Restarting the engine ends it. The docs say so. Names are random, so no other branch is held up.
- [Expired branches pile up because no one runs `branch prune`] → `status` counts them, as today, and the docs show a scheduled prune.
- [Raised `Microsoft.Extensions.*` 11.0.1 next to SqlClient and the Azure SDK] → The scratch project built without warnings. The full integration suite in group 5 covers runtime behavior.
- [An agent creates many branches] → Expiry, and `pool_full` in copy mode. A limit can come later without a contract change.
- [The SDK moves fast] → One pinned package, used in one folder of `SqlBranch.Cli`.

## Migration Plan

Nothing to migrate. Without `sqlbranch mcp` no login is created and no behavior changes. To go back, run `sqlbranch branch rm` for the agent branches before installing an older version, so their logins go too.
