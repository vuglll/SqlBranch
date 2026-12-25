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

The SDK does not cancel a running call at end of file, and SIGINT kills the process. So the server wraps standard input to notice its end, registers SIGINT and SIGTERM, and cancels one token that every call is linked to. It then waits up to 45 seconds for the calls to finish their cleanup: 10 for a running copy, 30 to remove the database and login (D3), and 5 for the files. After that, or on a second signal, it exits with code 1.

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
- `EXECUTE`, `VIEW DEFINITION`, `REFERENCES` and `SHOWPLAN` on the database. On SQL Server 2025 `db_ddladmin` also brings `ALTER ANY EXTERNAL MODEL` and `CREATE EXTERNAL MODEL`; the tests hold the full list for each version;
- a `DENY` on `BACKUP DATABASE` and `BACKUP LOG`, in case the image grants them to `public`;
- a `DENY` on creating and altering certificates, asymmetric and symmetric keys and assemblies. `db_ddladmin` allows them, `BACKUP CERTIFICATE` writes a file, and an assembly is code in the engine;
- a `DENY CONTROL` on each certificate and key the image already has. Without it, the `VIEW DEFINITION` above would be enough to export one to a file. The cost is that the agent cannot decrypt data with the image's keys.

The owner stays as the attach left it, `sa`.

**What an agent cannot do** with its own rights, and `docs/mcp.md` lists: back up or restore; create, drop or rename a database (so EF Core's `EnsureDeleted` fails); add files; change database options such as `READ_COMMITTED_SNAPSHOT`, or scoped configuration; create users or roles; read other databases. A migration that needs one of these has to run in a branch made with the CLI.

**Users already in the image.** The user name is `sqlbranch_` and 12 random hex characters, picked again if the image has it. The image's own users, roles and grants are not changed. SqlBranch leaves every `DENY` in place. One given to `public` also applies to the agent; one given to a custom role does not, because the agent is not a member. Neither is a wall: a procedure the agent creates in the `dbo` schema reads other `dbo` tables through ownership chaining, whatever is denied to `public`. The docs say so. An image that denies `CONNECT` to `public` is refused with its own hint.

**Where SqlBranch runs SQL as `sa`.** A trigger the agent planted must not run as `sa`.

| Operation | At server level | Inside the branch's database |
|---|---|---|
| Create | reads of logins, attach, `CREATE LOGIN`, `KILL`, `DROP DATABASE` | On one kept connection: database options, the owner check, then with the image's triggers disabled `CREATE USER`, `ALTER ROLE`, `GRANT`, `DENY` |
| Remove, prune | `ALTER LOGIN`, `KILL`, `ALTER DATABASE`, `DROP DATABASE`, `DROP LOGIN` | nothing |
| List, status | reads of `sys.databases`, `sys.master_files`, `sys.sql_logins` and the management records | nothing |
| `get_connection_string` | the same reads, `ALTER LOGIN`, and `HAS_DBACCESS` as the login, from `master` | One read of `sys.database_principals`, by three-part name from `master` |

`ALTER DATABASE`, `DROP DATABASE` and login statements raise server-level events only, and a read raises none, so no database trigger fires. The access setup disables the image's enabled database triggers and enables the same ones again, all in one transaction, so none of them fires.

**The setup of a new branch.** SQL Server lets members of `db_owner` into a database that was attached restricted, and an image can make `guest` such a member, which is every login. So the files are not writable for the engine until `sa` alone holds the database and has checked who owns it. Gates 2 to 4 in the research note show each step on 2022 and 2025.

1. **Probe the pool.** In the branch's `.tmp-` folder (D4), make a file with mode 440, try to append to it as the engine's user, and delete it. Go on only when the append was clearly refused. If it worked, the pool ignores file modes: refuse before any attach.
2. **Attach read only.** Set every data and log file of the clone to mode 440, then attach `WITH RESTRICTED_USER`. If the attach fails, refuse.
3. **Note** the recovery model and page verify, which the next steps lose, and require `is_read_only = 1`.
4. **Take the database.** `sa`, on one unpooled connection that is kept to the end: `USE` the branch, `SET SINGLE_USER WITH ROLLBACK IMMEDIATE`. The statement is cancelled after 10 seconds and the branch is refused: a login that keeps reconnecting can make it wait, not fail. Against the read-only database four such logins made it last about 3 seconds.
5. **Check.** Refuse when any database user, whatever its roles, has the SID of a login on this engine that is not a `sysadmin`; when the owner is not `sa`; when `guest` is in any role, `db_owner` and roles nested in it included, or has any permission but `CONNECT`; and when `public` has `CONTROL`, `TAKE OWNERSHIP`, `ALTER` or `IMPERSONATE` on anything, or a database-wide `ALTER ANY` or `CREATE`.
6. **Make it writable.** Set the files to 640, then `ALTER DATABASE CURRENT SET READ_WRITE WITH ROLLBACK IMMEDIATE`. When this fails, `sa` may already be back in `master` and the database free.
7. **Check again**: the same database, still `SINGLE_USER`, and step 5. Then read the wanted query store state, and set all three options as the image had them.
8. **Give access**, in one transaction: disable the image's enabled database triggers, add the user, roles, grants and denials, enable the same triggers. Trigger names, like every name read from a catalog, go through `Quoting.Identifier`: an image can name a trigger `a]b`.
9. **Open.** `SET MULTI_USER WITH ROLLBACK IMMEDIATE`, repeated while it fails with 924, then `USE master` in a batch of its own, then the access check. The whole step has 10 seconds. In one batch, a failed `MULTI_USER` would give up the database while it is still `SINGLE_USER`.

On a refusal, a failure or a lost connection the branch is dropped and never handed out. SqlBranch does not trust its own idea of how far it got: when the answer to `MULTI_USER` is lost, the database may be open. The kept connection is closed, which releases the single-user database, and the removal below runs: it finds the database by its files, so nothing is dropped by name alone. What it cannot remove stays for a later cleanup.

**Removing a database that someone may hold.** `SINGLE_USER` does not work while another login has the single slot. So for an agent branch, each round does this, with a pause of 200 ms between rounds. Each eviction and drop is cancelled after 3 seconds, because against a held database SQL Server does not fail them, it waits:

1. Find the database by its files under this branch's folder, and require that it is the branch's (D4). Any other database with a file there ends the removal before any drop or delete.
2. `SET SINGLE_USER WITH ROLLBACK IMMEDIATE`, which disconnects exactly the connections that use this database at that moment, with no session number involved, and `DROP DATABASE`.
3. Only when another session still holds the single-user database after that: for each such session, one batch that checks that the database is still `SINGLE_USER` and that the session still holds it, and `KILL`s it. Each has its own error handling, so one that is already gone does not stop the others. After a round that ended a session this way, the eviction runs again at once, without the pause: a holder that reconnects takes the single-user database again within milliseconds, and with the pause it would win every time. Only once, so a round that ends a session without success still pauses.

After a statement runs into its time limit, the database is looked up again before anything else is done.

Each destructive statement checks in its own batch that it still means the database that was found, and the lookup starts over when it does not. `DROP DATABASE` and `KILL` check the id, the name, the primary file and the file under the branch's folder. The eviction checks only that the name still belongs to that id: a batch with `ALTER DATABASE` is compiled each time, and with the full check in it, the eviction on SQL Server 2022 came too late for a reconnecting holder in both runs. If the database was dropped and another made with the same name and id since the lookup, the eviction disconnects its users, rolls back their open work and may leave it single-user; it is never dropped. `KILL` needs a granted lock on the database, so a session that only waits is never ended, and the only error it ignores is that the session is already gone (6106).

**A program that keeps reconnecting.** Against a login that comes back without a pause to a database that is not single-user, no `ALTER DATABASE ... WITH ROLLBACK IMMEDIATE` completes: the statement waits for an exclusive lock, and the login is let in while it waits. No session is ended by number then, because the database is not single-user. The removal gives up at its limit. Before that it reads which logins are in the database, after each failed round, and names them; when it could not read them, it says so. An eviction that never completes leaves the database as it was. When an eviction completed and the drop did not, the database stays single-user; SqlBranch never leaves it offline. The next removal handles both.

*Accepted:* such a program delays the removal until someone stops it. *Rejected:* ending sessions of a multi-user database by number, on the maintainer's decision.

This and ending the login's sessions (D4) share one limit of 30 seconds, and no statement may run past it. A large transaction that rolls back can take longer. Then the record, its expiry and everything left stay, and the next `remove_branch`, `rm` or `prune` goes on from there.

*Accepted:* `KILL` stays as the last resort, on the maintainer's decision. Between the check and the `KILL` of one batch, the session may just have moved to another database, or ended and its number gone to a new connection. That connection is ended and its open work rolled back. SQL Server has no `KILL` that names more than the number. `docs/mcp.md` says so. *Rejected:* never ending another login's connection, because a holder then blocks the cleanup until it leaves.

*What this promises:* until SqlBranch opens a branch that it hands out, no other agent has changed its data, schema or permissions. *What it does not:*

- When the image has `guest` in `db_owner`, another agent may, on every attempt, read the new branch, change its settings, take it offline or delete it before the check. No finished branch comes from such an image.
- When the kept connection is lost after step 6, another login can enter through `guest` and write what the image lets `public` write. That branch is dropped, or stays recorded as unfinished, and is never handed out.
- When `guest` may connect, others can read the branch, as they can once it is finished.

`docs/mcp.md` says all of this plainly. *Rejected:* working out what `public` could write through the image's modules. It is not needed for a branch that no one gets.

An event notification in the image can run its code after `MULTI_USER`, as the database owner and not as a `sysadmin`. That is documented too.

**What is refused, and what the user can do.** A pool that ignores file modes, such as a folder shared from macOS: use the managed pool. An image whose files this engine would have to upgrade, or that has no log file: build the image again on this engine. An image that fails step 5: take the rights from `guest` or `public`, or drop the user, and build it again. When the user is another agent's, because the image was made from a backup of that agent's branch, removing that branch is enough. Ordinary branches work in all three cases.

An image built from a backup of a `READ_ONLY` database gives a writable agent branch, as it gives a writable ordinary branch. The setup makes the branch writable whether or not its files carry the option, which it cannot tell from files that are read only because of their mode. The image does not change.

**Added logins.** Step 5 finds a login whose SID is in the image. It does not find a person who comes in through a Windows or external group, or a login with a server permission such as `CONNECT ANY DATABASE`. So `create_branch` lists the logins before it creates anything, and again right before the attach, because one can be added during a long copy, and refuses when one is left that is none of these:

- a member of `sysadmin`, by `IS_SRVROLEMEMBER`. This includes the three Windows logins of a clean engine;
- a login that cannot connect, for which `IS_SRVROLEMEMBER` returns `NULL`, as it does for one made from a certificate or key;
- `##MS_PolicyEventProcessingLogin##` or `##MS_PolicyTsqlExecutionLogin##`, with any SID, while it is a disabled SQL login and no live session is logged in as it (disabling a login does not end its sessions). Their SIDs differ between engine builds;
- an agent login whose name and full SID are in the management table (D4);
- the login of a running image build: a SQL login `sqlbranch_build_<id>` while another session holds that build's lock. The ID is 12 hex characters, or for a BACPAC `l` and 32 hex characters, which must then equal the login's SID. When the lock is free, the login is read again and refused only if it still exists, because the build may just have ended.

Anything else counts as added: SQL, Windows and external logins and groups, disabled or not, except the two above. A name that only looks like SqlBranch's is not enough. The held lock is: only someone who may create logins could fake a build login, and that person already administers the engine. An agent's login cannot create logins. A killed build's leftover login gets its own hint: run `sqlbranch status`, remove the leftover database, then the login.

Both checks also refuse while `contained database authentication` is on (`value_in_use` in `sys.configurations`), because a user with a password inside the image then needs no login. SqlBranch never turns it on.

*Rejected:* a writable attach with `RESTRICTED_USER` or `SINGLE_USER` and a check after it. A `guest` in `db_owner` got in first, planted a trigger and removed the traces that the check reads (gates 1 and 2).

A person who opens an agent's branch as `sa`, for example with `branch conn`, can run the agent's triggers as `sa`. The docs warn about it.

**Owner-run modules.** An agent cannot create a module that runs as the owner. But if the image has one that calls a procedure or fires a table trigger, the agent can change what is called, and that code then has the owner's rights in the branch. That includes `BACKUP`, which can overwrite files SQL Server's user may write, such as another branch's `branch.json`. Microsoft warns about this for `db_ddladmin`. Refusing such images would block many ordinary databases, so it is documented, in the proposal and in `docs/mcp.md`, next to the guarantee.

**Passwords.** `get_connection_string` sets a new random password each time and stores nothing. Storing it would put a second secret in the pool. Deriving it from the `sa` password would let its holder guess at a weak one offline. The cost is that a second call breaks new connections made with the first string; the tool description says so.

**What remains open.** Databases that grant `CONNECT` to `guest`. Names of databases, and of folders through `xp_dirtree`. Disk and CPU. Application locks: any login can take locks in `master`, SqlBranch's own included, and so make other commands fail with "busy". These are documented, not solved.

### D4. The login's life, in Core

**Management record.** Core generates a random 16-byte SID and creates the login and a row with its name and SID in one transaction. The row is in the table `dbo.sqlbranch_agent_logins` in `master`, which only `sysadmin` can read or write. A row is never added for a login that already exists. SqlBranch changes or drops a login only when the row holds the same name and full SID. An old client that removes the branch leaves both, so prune can still prove whose login it is.

`master` is where the login itself lives, so both exist or are lost together. The first create makes the table; when two do so at once, the second goes on with the table it finds. A missing table means "no records".

*Rejected:* a record in the pool (an `init` of 0.2.2 gives every pool file to SQL Server's user), and a hash of the branch name inside the SID (it does not prove who made the login).

**A lock and an attempt ID for the file scripts.** A script in the container goes on when its client or SQL session is gone, so the branch lock alone does not cover it. Each agent branch name has one file, `/tmp/sqlbranch-<branch name>.lock` in the engine container. It is written in place and never replaced or deleted, so everyone locks the same file. It holds the ID of the last attempt, and whether that attempt is open or closed.

- **Claim.** Create, remove and prune first take the branch lock. Then a script takes an exclusive `flock` on the file and replaces its content with a new random ID, marked open. The script is given the raw content that the command read while it held the branch lock, and does nothing when the file now has other content. A missing file counts as empty. Content that cannot be parsed counts as open. So a late claim cannot take a name from a command that came after it. If no one came after, it leaves an open ID that no one uses, and prune closes it.
- **Work.** Every script that publishes, clones or deletes files, or closes the ID, carries its command's ID. It takes the `flock`, compares, and holds the lock until its last child, `cp` included, has ended. When the ID is not its own or is closed, it changes nothing and ends with an exit code used for nothing else. No command reads that code as success.
- **Close.** A finished command closes its ID as its last step, so a script that starts later is stale. IDs are never used twice.

The lock is waited for 10 seconds together with the branch lock, and then the branch is reported as busy. Prune does not wait: it lists the name once in `skipped`, for an expired branch as well as in the sweep, before it touches the login or the database. SqlBranch never ends a running copy. One that hangs keeps this branch name busy until the engine restarts; `docs/mcp.md` says so.

An ordinary create whose name has the form `agent-` and 8 hex characters makes its folder in a script that takes the same lock without waiting. When the lock is held or the ID is open, it fails at once with `branch_exists`. Otherwise it first writes a new closed ID, so that a late claim that read the old content does nothing. For any other name nothing changes, and no lock file is made.

**Create**, under the branch lock:

1. Check for added logins (D3), and that no folder, database, login or management record has the name. If one does, the server picks another. Then claim the name.
2. One script makes the folder `/pool/branches/.tmp-<name>-<attempt ID>`, probes the pool in it (D3, step 1), writes the branch record with its expiry and the state `broken` into it, and renames it to `<name>`. The rename fails when `<name>` exists. Listings skip names with a dot, in 0.2.x too.
3. Clone, check for added logins and the engine option again (D3), then steps 2 to 7 of D3. Changing file modes is a script like the others, with the lock and the ID.
4. Create the login, with a password no one knows, and its management record. Then step 8 of D3.
5. Open the database (step 9) and check that the login can connect. Then one script, under the file lock, writes the healthy record beside the old one, closes the ID, and as its last write renames the new record over the old one. That rename is the commit point: a script that dies before it leaves the branch `broken`.

Undo first waits up to 10 seconds for the file lock. Then it runs in reverse: database (as in D3), login, management record, and the folder as in Remove. If a copy is still running or a step fails, the rest stays, so a prune after the expiry can finish. Before the folder is published, undo only deletes the `.tmp-` folder and closes its own ID. Until step 5 is done, `branch list` shows the branch as `broken`, and `get_connection_string` refuses it. Ordinary creates keep today's order.

The session that holds the branch lock is not the kept connection of D3. When only the kept connection is lost, the name is still held and undo runs as usual.

**After a lost session** that held the lock, another command may have the name. Create does not go on. It closes the kept connection, opens a new session, waits up to 10 seconds for both locks, and undoes its work only when the open ID is still its own and a published folder, if there is one, has a record with its own `sqlbranch.mcp-key`. The key covers a 0.2.x client, which does not know the ID. Otherwise it changes nothing.

**Remove**, in the one method that `rm`, `prune` and the testing library share: for an agent branch claim the name, read the record again, disable the login once its name and full SID match the management record, remove the database as in D3, end the login's own sessions, drop the login, delete the management record once no login has its SID. Then one script renames the verified branch folder, record inside, to `.tmp-<name>-<attempt ID>`, closes the ID, and deletes that folder. The branch disappears at the rename, and its name can be used again once the ID is closed and the lock released. If the script dies between the two, prune frees the name; if it dies later, prune deletes the rest. When the rename worked and the deletion failed, `rm` exits with code 1 and names `sqlbranch branch prune`. Ordinary branches are removed as today. The login's sessions can be in any database, such as a pooled one in `master`, and a disabled login keeps them. They are found by `original_security_id` and ended by the same rule and limit as in D3. A login that cannot be dropped is an error that names it, and both records stay. The sweep below ends such sessions too. A login without a matching management record is left alone with a warning. When `branch.json` cannot be read, a management record or a login with the branch's name makes it an agent branch.

**The database is found by its files**, for ordinary branches too, in `rm`, `prune`, `remove_branch`, the undo of a create and the testing library. Today `BranchRemover` looks for the name first. When the database was renamed, it finds none and deletes the files under a database that is still attached. Now it looks in `sys.master_files` for the databases with a file under the branch's folder. One is the branch's when it has the branch's name, or when its primary file (file 1) has exactly the path the branch's clone gave the primary file: the branch's data folder and the file name in the manifest of the image version the record names, compared byte for byte. Any other database with a file there is never dropped: the command exits with code 1, names it, and drops and deletes nothing. So does a database with another name when the path cannot be known, because the image is gone or the record has no base. Otherwise the branch's database is dropped, and the folder is deleted only when no database has a file there any more. The undo of a create follows the same rule. A database that only has the branch's old name is left alone, with the warning of today. Ordinary branches keep `SINGLE_USER` and `DROP`.

`BranchResetter` has the same gap: with a renamed database it would replace the files under it. It now refuses before it prepares `next/` or changes anything, and names the database and the way back. For an ordinary branch this comes after the format check; an agent branch gets the agent refusal first. It does not drop it, because someone who renamed a branch's database may want to keep it.

**Sweep in `branch prune`.** For each login named `sqlbranch_mcp_<name>`, each management record, each `.tmp-<name>-*` folder and each open attempt ID, prune claims the name, or skips it when a lock is held. Under both locks it reads everything again, the expiry too:

| Found | Action |
|---|---|
| The record of an agent branch | Remove it when it has expired, else nothing |
| Any other branch record, readable or not, a folder, or a database of that name | Leave everything, warn. If there is only an open ID to clean up, close it without a warning |
| None of these; management record matches name and full SID | Drop the login, then the management record |
| None of these; no login has the management record's SID | Delete the management record. A login of that name with another SID stays, warn |
| None of these; a login without a management record, or the record's SID under another name | Leave everything, warn |

A `.tmp-` folder counts only when its name is exactly `.tmp-`, an agent branch name, `-` and an attempt ID of the fixed length; any other is left alone. It is what a dead create or removal left, and prune deletes it in every case, also when a new branch has the name. Prune closes its ID at the end. A read that fails is never "not there". `status` uses the same rules and changes nothing; an open ID with nothing else is not a mismatch. A login with only the name, and no management record, folder or database, is a warning there too: nothing of SqlBranch's is wrong. The testing library's prune skips the sweep.

**`branch reset`** reads the owner label under the branch lock and refuses an agent branch, before it looks at the image, the base or the current version. `--latest` on a format-1 pool still ends with `pool_upgrade_required` first. The code for other branches does not change.

**A 0.2.x client** on a format-1 pool knows none of this. If it resets an agent branch, the new database has no user for the login. The agent can no longer connect, `get_connection_string` says to create a new branch, and remove and prune still work. If it resets one while the copy of a killed create still runs, that copy can write into the new files, and the branch has to be removed. If it removes the branch, the login is a leftover for `branch prune`. Its `rm` and `prune` also keep the old fault with a renamed database: they delete its files while it is attached.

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

**Errors.** The server never forwards the message of a Core error. Core errors get a cause and a few named values (image, limit, path of a config file, names of added logins, what the check of D3 found). The server has its own text for each code and cause, and a general one for each code. Unknown failures become `operation_failed` with a fixed text. Argument errors name the argument, not its value, so `handle` is never repeated.

**At the source.** When reading the credentials file fails, Core today puts the first line of Docker's error output into the message. The file travels as base64, which the redactor does not recognize. Core drops that text and keeps only the exit code, for the CLI too.

**Logs.** One line per call: tool, outcome, time, and the branch name after the handle was found valid. No arguments and no exception texts; SDK logging is limited to its own fixed messages. The redactor stays as a second net, with the handle and new password registered for the length of one call. Docker child processes have their own pipes, so they cannot write to the protocol stream.

*Rejected:* redacting Core's messages. It only finds secrets it knows, in the form it knows.

## Risks / Trade-offs

- [A user believes agents are sandboxed] → README and `docs/mcp.md` state the limits of D3 next to the setup steps, and advise not to give an untrusted agent a shell on the same machine.
- [A database that lets `guest` do more than connect is refused, although `branch create` accepts it] → The error says what was found and how to change it.
- [A program that keeps reconnecting blocks a removal, or the setup's take] → Both give up in time and say so; the removal names the login. `docs/mcp.md` says to stop the program.
- [Another login keeps a database or a rollback takes long, so a removal runs out of time] → It fails with what is left, and running it again goes on (D3).
- [The setup was not run on a native Linux host, or on a copy pool that honours file modes] → Task 1.2, before group 2. Stop and ask if a step does not hold there.
- [The setup adds 0.6 to 1.1 seconds to a create] → Accepted, measured on an emulated engine. The number is recorded, not a limit.
- [An image with owner-run modules lets the agent gain the owner's rights, and with them `BACKUP`] → Documented. `harden-credentials-file` (archived) protects the most valuable file. The draft `seal-pool-records` would protect the next ones.
- [A client kills the server during a create] → The folder appears together with its record, so the branch is listed and pruned after its expiry (D4).
- [A user has added a login to the engine and `create_branch` refuses] → The error names the login. The CLI still works, and the login can be removed.
- [A copy that never ends keeps its branch name busy] → Restarting the engine ends it. The docs say so. Names are random, so no other branch is held up.
- [Expired branches pile up because no one runs `branch prune`] → `status` counts them, as today, and the docs show a scheduled prune.
- [Raised `Microsoft.Extensions.*` 11.0.1 next to SqlClient and the Azure SDK] → The scratch project built without warnings. The full integration suite in group 5 covers runtime behavior.
- [An agent creates many branches] → Expiry, and `pool_full` in copy mode. A limit can come later without a contract change.
- [The SDK moves fast] → One pinned package, used in one folder of `SqlBranch.Cli`.

## Migration Plan

Nothing to migrate. Without `sqlbranch mcp` no login is created and no behavior changes. To go back, run `sqlbranch branch rm` for the agent branches before installing an older version, so their logins go too.
