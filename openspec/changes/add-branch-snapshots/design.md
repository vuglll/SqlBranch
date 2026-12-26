# Design

## Context

A branch is an attached database with its files in `/pool/branches/<name>/data`. An image build ends with these steps: checkpoint, detach, new log, move the files into the image, write the manifest, publish. They work on a temporary database in `/pool/build/<id>`.

Measurements and sources: [facts note](../../../docs/research/2026-12-25-branch-snapshot-facts.md). "Measured" below means on SQL Server 2022 and 2025, unless a version is named.

## Goals / Non-Goals

**Goals:** a consistent copy of a branch in use; no failure loses data of the source branch or leaves it needing repair; a pause that the engine ends by itself once the files have had their limit, with one rare exception, a trigger enabled after the check (D2); no hidden leftovers; reuse of the image build.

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

A stopped client keeps its session, and with it the pause. So one batch does everything from start to end, on its own session. Two sessions take part, both as `sa` in `master`, because an application lock belongs to a database, a principal and a name:

- **Main session:** holds the command's locks, and an exclusive application lock `sqlbranch:pause:<build id>` that means "still copying".
- **Pause session:** used for this batch only, `Pooling = false`, `ConnectRetryCount = 0`, no command timeout.

```sql
SET NOCOUNT ON; SET LOCK_TIMEOUT 10000;
DECLARE @r int, @result nvarchar(2000) = N'failed';
BEGIN TRY
  ALTER DATABASE [b] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY);
  EXEC @r = sp_getapplock @Resource = N'sqlbranch:pause:<id>', @LockMode = 'Shared',
                          @LockOwner = 'Session', @LockTimeout = <limit in ms>;
  SET @result = CASE
    WHEN NOT <this session holds the pause> THEN N'lost'
    WHEN @r IN (0, 1) THEN N'held'
    WHEN @r = -1 THEN N'limit'
    ELSE CONCAT(N'failed lock ', @r) END;
END TRY
BEGIN CATCH
  SET @result = CONCAT(N'failed ', ERROR_NUMBER(), N' ', ERROR_MESSAGE());
END CATCH;
SET @result = CONCAT(N'sqlbranch pause ', @result);
RAISERROR(N'%s', 20, 1, @result) WITH LOG;
```

"Holds the pause" is a row in `sys.dm_server_suspend_status` with this database, `suspend_session_id = @@SPID` and `is_write_io_frozen = 1`. `@r` is 1 when the batch waited for the lock and 0 when the lock was free at once. 0 happens when the pause session is delayed after the pause began and a fast copy releases the lock before it asks. Both are `held` when the pause is still ours at the end. The client accepts `held` only after its own acknowledged normal release, with the worker exited 0, no cancel and no connection failure, so a lock lost in any other way never counts.

The client:

1. takes the application lock and checks that `sp_getapplock` returned 0 or more; reads the session id and login time of the pause session; notes the time and sends the batch;
2. polls the view from the main session until the pause session holds the pause. The polling also stops when the batch ends, a connection fails or a cancel comes. Then the attempt is over. Poll, release and `KILL` each have a time limit of their own, so none of them can hold the client back. An answer that says "held" after the limit starts no copy;
3. checks the files (D3) and copies them;
4. when the copy worker has exited with 0 and there was no cancel, does the **normal release** of the application lock, which ends the batch;
5. goes on only when `sp_releaseapplock` returned 0 and the batch ended with `held`.

`held` counts only after a normal release. Anything else discards the copy and releases all locks of the command. A lost reply is not `held`. The client closes the pause connection before it waits for the copy worker, because a batch can fail with its session still open, and it waits 10 s for the worker at most.

**Ending by severity 20.** Every path ends with an error that ends the session, and SQL Server then resumes the database. This can only end our own pause. `SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` ends the pause of any session, so a check before it leaves a gap in which we could end somebody else's. The command never sends `OFF`. The text is passed as an argument, because a message of a trigger can contain `%` (measured). The price is two lines in the engine's error log for each snapshot, "Error: 50000, Severity: 20, State: 1." and "sqlbranch pause held". The documentation says so.

**Another pause or a backup.** SQL Server reports 3081 and then 5069. `CATCH` sees only the last one, so the result is "failed 5069 ALTER DATABASE statement failed." (measured). 5069 is a general `ALTER DATABASE` failure, so the client looks once, from the main session, at `sys.dm_server_suspend_status` and at the state of the branch:

| What it finds | Message |
|---|---|
| The branch is paused | Names the session, and says to check that it is a stuck SqlBranch snapshot and not a backup before `KILL <id>` |
| The state of the branch is not the one of the first check | The "changed" message of D3 |
| Neither | "SQL Server refused to pause branch dev1 (error 5069). A backup or another ALTER DATABASE of it is probably running." |

**Cancel.** Ctrl+C is recorded as the final result first, and nothing later can turn it into a success, also not a copy that exits with 0 after it. Then the client releases the application lock, so that writes resume, and then it stops the `cp`. The batch itself is never cancelled: that would leave the session open with the pause. The message says that writes go on only when the pause session is known to have ended. Otherwise it gives the ways out below.

**Limit.** It is the longest wait for the lock after `ALTER DATABASE` has returned, counted by the engine:

| Clone mode | Limit |
|---|---|
| `thin` | 30 s |
| `copy` | total size of the files at 10 MiB/s, at least 60 s |

10 GiB give 1024 s. The batch, the client and the message use one number, so it is never more than 2147483 s, the longest wait `sp_getapplock` takes in whole seconds. 10 MiB/s is an eighth of what a Mac under emulation reached (80 MiB/s). It is not an absolute maximum of the pause: a trigger or event notification added after the check can hold `ALTER DATABASE` back, before the wait starts (below). The command calls the number the copy limit. At the limit the message says: "Copying 10 GiB took longer than the copy limit of 1024 s, so the copy was discarded and writes to branch dev1 go on. On a thin pool this takes seconds." The last sentence is left out in `thin` mode.

Measured with a 10 s limit: with the client under SIGSTOP and with the engine's network cut, a waiting write finished when the limit was reached, and the branch was no longer paused.

**Triggers and event notifications.** A server-level DDL trigger for `ALTER_DATABASE` runs inside the first statement of the batch, while the branch is already paused:

- one that raises an error jumps to `CATCH`, and the batch ends its session;
- one that writes to the paused branch waits for itself, and the batch never reaches its limit.

A server event notification for `ALTER_DATABASE` whose queue is in the paused branch blocks the same way: `ALTER DATABASE` waits on `WRITELOG` and does not return (measured on both versions). With the queue in another database the statement returns and the message arrives (measured).

So there are two steps:

1. A snapshot is refused while such a trigger or notification exists. Triggers: enabled ones, from `sys.server_triggers` with `sys.server_trigger_events`, which also lists the events of trigger groups. Database triggers do not fire. Notifications: `sys.server_event_notifications` joined to `sys.server_events` on `object_id`, with `type_desc = N'ALTER_DATABASE'` (also listed for event groups), where `TRY_CONVERT(uniqueidentifier, broker_instance)` is the `service_broker_guid` of the branch and the branch's broker is enabled. That is true for a queue named by the GUID and by `'current database'`. Copies of one image can share the GUID: only one database of the instance with it can have the broker on (error 9772) and it gets the messages. With the branch's broker off the pause is not held back, even when the branch has the queue: the messages wait in `msdb` (measured on both versions). All other notifications are allowed.
2. A trigger can be enabled, or a notification created, between this check and the pause. The client ends the pause session with `KILL` when the batch has not answered 10 s after the release was sent, or 10 s after the limit, counted from just before the batch was sent, whichever comes first. It does the same when the batch fails: a broken pause connection also ends the batch for the client, while the session and its pause can live on (only the batch's own answer proves their end). It uses the main session when that is usable, and otherwise a new control connection. A `KILL` of a session that is not there confirms the end; one sent after the batch had already failed is followed by one more check; in every other case that is not confirmed, the message gives the ways out below. The check of session id and login time and the `KILL` are one batch, because SQL Server uses session ids again. Measured on both versions: the pause ended and the waiting write finished. The message says that the pause session did not end and had to be ended. It does not name a trigger as the certain cause, because a slow or hanging engine looks the same.

A small risk remains. `KILL` takes only a session id. If the pause session ends and SQL Server gives its id to a new session between the check and the `KILL` inside that one batch, the new session is ended. We accept it: the window is the time between two statements, and it exists only for a pause that is already overdue.

**What remains:** a trigger or notification that appeared in that short moment and writes to the branch, or a broker switched on then in a branch that already held the queue of one, **and** a client that is stopped, killed or cut off at the same time. Then writes to the branch stay blocked until the client goes on and ends its pause session, or until someone acts. There are two ways out: `sqlbranch engine stop` and `sqlbranch engine start` (confirmed by task 1.6), or checking which session holds the pause and ending it with `KILL`. Disabling the trigger does not free the branch. Ending the client is not enough: on 2025 the branch was still paused two minutes after `kill -9`, and only `KILL` freed it (measured), because the engine does not notice a lost client while the trigger waits. The number for `KILL` is `suspend_session_id` in `sys.dm_server_suspend_status`. A backup can hold such a row too, so check the owner first. The documentation says this plainly.

*Alternatives:* a client-side timer alone (rejected: it stops with the client); a second engine session that always waits and ends the first with `KILL` (rejected: it covers the remaining case, but adds a third session to every snapshot for something this rare); polling in the batch instead of a lock (rejected: slower and more code).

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

- `check-branch` refuses, before the pause: no `branch.json`; a branch that is not ONLINE, MULTI_USER and writable; an engine older than 2022; a FILESTREAM or memory-optimized filegroup; a database encryption key, also after decryption, because the log can still hold encrypted records; a file that is not directly in the branch's `data` folder; the triggers and event notifications of D2.
- `check-space` needs 128 MiB on a thin pool (64 MiB for the build's reserve, the rest for recovery and the new log). For a full copy it also needs the size of all files.
- The recovery model stays as it is in the branch, as with `--keep-recovery-model`. No flag.
- No script login is made. `requireThin` is ignored, as for builds.

The copy runs in the container under `timeout` with the limit of D2, and writes its process id to the build folder. After a cancel or a failure, the client first ends the pause (D2), then stops the worker and waits for it, and then deletes the folder, as `ImageImporter` does with its worker. Ctrl+C also reaches the `docker` client, so a copy that fails after a cancel counts as cancelled, as in `ImageBuilder` today.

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
- When the limit ends the pause of a stopped client, writes to the source work again. Reset and removal stay blocked until the main session of that client ends, because it still holds the source's lock.

### D6. State after a failure

The files of the source are only read.

| Failure | Source branch | Left behind | Who repairs |
|---|---|---|---|
| Client killed during the pause | Writes resume at once, except in the case under "What remains" in D2 | Build folder | `status` lists it; delete it by hand, as for a killed build |
| Client stopped, or its network cut | Writes resume at the limit, counted after `ALTER DATABASE` returned, except when a trigger or notification added after the check holds that statement back (D2); reset and removal stay blocked until its main session ends | Build folder, if the client never goes on | `status` shows the build as in progress while the session lives. Delete the folder only once `status` lists it as a mismatch |
| Trigger or notification added in between that writes to the branch (D2) | Writes resume at the latest 10 s after the limit; if the client is stopped or killed too, only after an engine restart or `KILL` (D2) | Nothing, or the build folder of a killed client | For a branch still paused: `engine stop` and `engine start`, or `KILL` of the checked session. Then disable the trigger, or drop the notification, and run the command again |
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

> Copying 10 GiB. Writes to branch dev1 wait until the copy ends. The copy limit is 1024 s. Clients with a shorter command timeout (often 30 s) can fail.

The notice promises no longest pause (D2).

| Case | Code | Exit |
|---|---|---|
| Missing `--as` | `usage_error` | 2 |
| Bad name | `invalid_name` | 2 |
| Not a branch | `branch_not_found` | 1 |
| Image name taken | `image_exists` | 1 |
| Older than SQL Server 2022, TDE, FILESTREAM, memory-optimized, a file elsewhere, an `ALTER_DATABASE` server trigger or a blocking event notification | `unsupported_feature` | 1 |
| No room | `pool_full` | 1 |
| Broken, offline, read-only, not MULTI_USER or busy branch; a pause by someone else or a running backup; the limit; a lost pause; changed files; Ctrl+C | `operation_failed` | 1 |

SQL Server gives the same error 5069 for a pause by someone else, a running backup and other failures of `ALTER DATABASE`, so the client looks before it words the message (D2).

## Risks / Trade-offs

- **Unmasked data** can get into an image that is then exported (D7).
- **Long pause in copy mode.** 82 s for 6.5 GiB on a Mac. The notice, the copy limit and the documentation say so.
- **Engine crash under emulation on a Mac.** The engine sometimes exits with code 139 when it loads `dbghelp.dll` during a pause, once per start, about 6 to 10 minutes after it. Native x86-64 Linux did not crash in 8 of 8 runs. It is documented, not prevented: SqlBranch cannot see the moment coming, and a refusal by engine age would block the usual short pause too. Numbers are in the facts note; what a killed engine leaves is covered by task 2.7.
- **A slow disk** below 10 MiB/s cannot take a snapshot in copy mode. It fails safely, at the limit.
- **More copy-on-write.** After a clone on a thin pool, the source's next writes to shared blocks need new space, as for any branch.

## Migration Plan

None. Rolling back to an earlier 0.3 build leaves ordinary images.

## Open Questions

None that block the work. The proposal lists what is not verified.
