# Design

## Context

A branch is an attached database with its files in `/pool/branches/<name>/data`. An image build ends with these steps: checkpoint, detach, new log, move the files into the image, write the manifest, publish. They work on a temporary database in `/pool/build/<id>`.

Measurements and sources: [facts note](../../../docs/research/2026-12-25-branch-snapshot-facts.md). "Measured" below means on SQL Server 2022 and 2025, unless a version is named.

## Goals / Non-Goals

**Goals:** a consistent copy of a branch in use; no failure loses data of the source branch or leaves it needing repair; a pause that always ends; no hidden leftovers; reuse of the image build.

**Non-Goals:** a branch made directly from a branch, replacing images, scripts on a snapshot, SQL Server 2019.

## Decisions

### D1. Pause writes, do not close the branch

`ALTER DATABASE [b] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY)` pauses the writes of one database. The files are cloned with `docker exec` meanwhile. `COPY_ONLY` is always written out: it leaves the differential base of the branch alone.

| Alternative | Why not |
|---|---|
| Detach and attach (the draft) | Ends all connections. A dead client leaves the files without a database |
| OFFLINE and ONLINE | Ends all connections. A dead client leaves the branch offline. On a full pool it may not open again |
| Clone without a pause | Data and log files come from different moments |
| `xfs_freeze` | Needs a privileged container and stops every database in the pool |
| `BACKUP` and `RESTORE` | Works on 2019 and never pauses writes, but always writes two full copies |

### D2. The engine ends the pause, not the client

A stopped client keeps its session, and with it the pause. So one batch does everything from start to end, on its own session. Two sessions take part:

- **Main session:** holds the command's locks, and an exclusive application lock `sqlbranch:pause:<build id>` that means "still copying".
- **Pause session:** used for this batch only, `Pooling = false`, `ConnectRetryCount = 0`, no command timeout.

```sql
BEGIN TRY
  ALTER DATABASE [b] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY);
  EXEC @r = sp_getapplock @Resource = N'sqlbranch:pause:<id>', @LockMode = 'Shared',
                          @LockOwner = 'Session', @LockTimeout = <limit in ms>;
END TRY
BEGIN CATCH
  IF <this session does not hold the pause> THROW;
  -- else @result = 'failed <number> <message>'
END CATCH
-- held:  this session still holds the pause, and @r >= 0
-- limit: it holds the pause, and @r < 0
-- lost:  it does not hold the pause any more
RAISERROR(@result, 20, 1) WITH LOG;
```

"Holds the pause" is a row in `sys.dm_server_suspend_status` with this database, `suspend_session_id = @@SPID` and `is_write_io_frozen = 1`.

The client:

1. starts the batch, and polls that view from the main session until the pause session has the pause;
2. checks the files (D3) and copies them;
3. releases the application lock, which ends the batch;
4. goes on only when the copy succeeded, the release succeeded, and the batch ended with `held`.

Anything else discards the copy. A lost reply is not `held`.

**Ending by severity 20.** The error ends the session, and SQL Server then resumes the database. This can only end our own pause. `SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` ends the pause of any session, so a check before it leaves a gap in which we could end somebody else's. The command never sends `OFF`. Measured: with a pause by another session, and with one that replaced ours, theirs stayed. The price is a line "Error: 50000, Severity: 20" and "sqlbranch pause held" in the engine's error log for each snapshot. The documentation says so.

**Cancel.** The batch is never cancelled from the client: that would leave the session open with the pause. Ctrl+C releases the application lock instead.

**Limit**, counted from the start of the pause:

| Clone mode | Limit |
|---|---|
| `thin` | 30 s |
| `copy` | total size of the files at 20 MiB/s, at least 60 s |

20 MiB/s is a quarter of what a Mac under emulation reached (80 MiB/s). 10 GiB give 512 s.

Measured with a 10 s limit: with the client under SIGSTOP and with the engine's network cut, a waiting write finished when the limit was reached, and the branch was no longer paused.

**Triggers.** A server-level DDL trigger for `ALTER_DATABASE` runs inside this batch, while the branch is already paused:

- one that raises an error jumps to `CATCH`. Without the check there, the session stayed open and the pause had no limit;
- one that writes to the paused branch waits for itself, and the limit is never reached. Only `KILL` ended it.

So a snapshot is refused while an enabled server trigger for `ALTER_DATABASE` exists (`sys.server_triggers` with `sys.server_trigger_events`, which also lists the events of trigger groups). Database triggers did not fire.

*Alternatives:* a client-side timer (rejected: it stops with the client); a second engine session that ends the first with `KILL` (rejected: it also covers the trigger, but adds a session and `KILL` by number for a rare case); polling in the batch instead of a lock (rejected: slower and more code).

### D3. Files are read under the pause and named one by one

A SQL client can add a file or change the state of the branch at any time; our lock does not stop that. So the checks run twice: before the pause, to refuse early, and under the pause. Both read, from the main session:

- `database_id`, `create_date`, state, `user_access`, `is_read_only`, and TDE
- all files: id, type, logical name, path. Sizes may differ
- all filegroups

Any difference between the two ends the pause and fails with `operation_failed` and "changed while the snapshot started; run it again". Only the second list is copied.

The first attach names every file, logs included, at its path in the build folder. This matters: when a data file is not named, SQL Server looks for it at the path stored in the database, which is the file of the source branch (measured: error 5120 for that path). After the attach, and before anything else, the file list of `sqlbranch_build_<id>` must have the same number of files, each of them directly in `/pool/build/<id>/`. If not, the temporary database is detached, never dropped, because a drop deletes its files. The build's cleanup gets the same rule for snapshots; it has it for builds with scripts today.

Why no database trigger of the copy fires: attach, checkpoint, `SET RECOVERY`, `MODIFY FILE ... NEWNAME`, detach and the log rebuild are server-level events. Measured with a trigger for `DDL_DATABASE_LEVEL_EVENTS` in the copy: no entry. The owner is not changed, because `ALTER AUTHORIZATION` is the one statement of the build that can fire such a trigger. A server trigger for `CREATE_DATABASE` fires, as for every build.

We do not use `BACKUP` and `RESTORE ... WITH METADATA_ONLY`: it gives the same files, but adds a metadata file and rows in `msdb`. Microsoft documents attaching copied files with their log, but not this exact combination. The facts note has ten copies under load without a finding, and task 2.6 repeats this on both versions.

### D4. A snapshot is an image build with a new source

`ImageBuilder` gets the source `Branch`, with these steps before the existing ones:

`check-name`, `check-branch`, `check-space`, `build-folder`, `clone` (D2, D3), `attach`

The files go to `/pool/build/<id>` and are attached as `sqlbranch_build_<id>`. Cleanup, `status`, Ctrl+C, publication and both pool formats are then those of a build, with no new kind of leftover.

- `check-branch` refuses, before the pause: no `branch.json`; a branch that is not ONLINE, MULTI_USER and writable; an engine older than 2022; a FILESTREAM or memory-optimized filegroup; a database encryption key, also after decryption, because the log can still hold encrypted records; a file that is not directly in the branch's `data` folder; the triggers of D2.
- `check-space` needs 128 MiB on a thin pool (64 MiB for the build's reserve, the rest for recovery and the new log). For a full copy it also needs the size of all files.
- The recovery model stays as it is in the branch, as with `--keep-recovery-model`. No flag.
- No script login is made. `requireThin` is ignored, as for builds.

The copy runs in the container under `timeout` with the limit of D2, and writes its process id to the build folder. After a cancel or a failure, the cleanup stops it and waits for it before it deletes the folder, as `ImageImporter` does with its worker. Ctrl+C also reaches the `docker` client, so a copy that fails after a cancel counts as cancelled, as in `ImageBuilder` today.

*Alternative:* seal straight from the branch's files. Rejected: the log must be rebuilt, which needs an attached copy.

### D5. Locks

Nothing waits, except the batch of D2 for its own lock.

| Lock | Until |
|---|---|
| Source branch | the pause is over |
| Target image, build id | the end |

- After the locks, the pool format is read again, as in other commands. An unfinished upgrade refuses.
- `branch reset`, `rm` and a second snapshot of the source fail with `operation_failed` while its lock is held, and `branch prune` skips it. In the other order the snapshot fails the same way. A taken image name is `image_exists`.
- This also holds for `ResetAsync` and dispose in SqlBranch.Testing: dispose logs the branch, and a later prune removes it.
- A stopped client keeps the source's lock until it ends. Then the branch can be used, but not reset or removed.

### D6. State after a failure

The files of the source are only read.

| Failure | Source branch | Left behind | Who repairs |
|---|---|---|---|
| Client killed during the pause | Writes resume at once | Build folder | `status` lists it; delete it by hand, as for a killed build |
| Client stopped, or its network cut | Writes resume at the limit | Build folder, if the client never goes on | The same |
| Client killed later | Not affected | Build folder, maybe `sqlbranch_build_<id>` | The same |
| Engine stopped or killed | Online after `engine start` | Build folder | The same |
| Pool full | The pause ends; a write works once there is space | Nothing | The user makes room |
| Limit reached, pause ended by someone else, files changed | Writes resume | Nothing | Run the command again |
| Ctrl+C | Writes resume | Nothing | Nobody |
| Any of these, and the cleanup fails too | Writes resume | Build folder or database, named in the message | `status` lists it |

**Delayed durability.** With `DELAYED_DURABILITY`, SQL Server reports a commit before it is on disk, and can lose it in a crash. A snapshot may miss such commits, too. The contract therefore covers durable commits only. *Alternative:* refuse those branches. Rejected: the option is legal in a test database, and its users have accepted this loss.

### D7. What an image holds

| Travels with the image | Does not |
|---|---|
| All tables and data of the branch, also data loaded after masking | Logins of the engine and their passwords |
| Database users with their SIDs, roles and grants | Jobs, linked servers and other data in `master` and `msdb` |
| Password hashes of contained users | Transactions that were open |
| Deleted rows that are still in the data files | The old log |

After the attach, Service Broker and TRUSTWORTHY are off (measured), as in every branch today. The manifest says `serviceBroker` "disabled", because it describes the image.

The command prints one line about this on success, and the documentation has a warning. It cannot know whether data is masked.

### D8. Parent in the manifest

```json
"sourceType": "branch",
"parent": { "branch": "dev1", "image": "shop", "imageVersion": "shop@20261201T020000000Z" }
```

`imageVersion` is null on format 1 and for a base that is not known. `sourceDatabase` is the branch name. Backup, BACPAC and script fields are null or empty, also when the base image has post-scripts: they did not run on this state. The manifest format stays 1.

The parent is information only. Nothing looks it up, so removing or never importing the parent changes nothing. The files are complete on their own; on a thin pool they only share blocks.

*Alternative:* only the parent image's name. Rejected: after a refresh it would not say which data it was.

### D9. Output and exit codes

`branch snapshot` prints the `image` object of `image build` plus `branch.name`. `ImageCommands.Describe` gets the text "Image base1 is a snapshot of branch dev1." for this source type; today it would name an empty backup file.

In copy mode the command first prints to standard error, for 10 GiB:

> Copying 10 GiB. Writes to branch dev1 wait until the copy ends, at most 512 s. Clients with a shorter command timeout (often 30 s) can fail.

| Case | Code | Exit |
|---|---|---|
| Missing `--as` | `usage_error` | 2 |
| Bad name | `invalid_name` | 2 |
| Not a branch | `branch_not_found` | 1 |
| Image name taken | `image_exists` | 1 |
| Older than SQL Server 2022, TDE, FILESTREAM, memory-optimized, a file elsewhere, an `ALTER_DATABASE` server trigger | `unsupported_feature` | 1 |
| No room | `pool_full` | 1 |
| Broken, offline, read-only, not MULTI_USER or busy branch; a pause by someone else or a running backup (error 3081); the limit; a lost pause; changed files; Ctrl+C | `operation_failed` | 1 |

Error 3081 has the same number for a pause by someone else and for a running backup, so the message names both.

## Risks / Trade-offs

- **Unmasked data** can get into an image that is then exported (D7).
- **Long pause in copy mode.** 82 s for 6.5 GiB on a Mac. The notice, the limit and the documentation say so.
- **A slow disk** below 20 MiB/s cannot take a snapshot in copy mode. It fails safely, at the limit.
- **More copy-on-write.** After a clone on a thin pool, the source's next writes to shared blocks need new space, as for any branch.

## Migration Plan

None. Rolling back to an earlier 0.3 build leaves ordinary images.

## Open Questions

None that block the work. The proposal lists what is not verified.
