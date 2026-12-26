## ADDED Requirements

### Requirement: Snapshot a branch
`sqlbranch branch snapshot <branch> --as <image>` SHALL seal the data of the branch as a new image with the given name, and SHALL leave the branch online with its data. Later changes in the branch MUST NOT change the image.

#### Scenario: Save a state and branch from it
- **WHEN** the clone mode is `thin` or `copy`, branch `dev1` of image `shop` got a new table `dbo.extra` with 3 rows, and the user runs `sqlbranch branch snapshot dev1 --as shop-extra`
- **THEN** the command exits with code 0 and `sqlbranch image list` shows `shop-extra`
- **AND** after the 3 rows are deleted in `dev1`, a branch created with `sqlbranch branch create dev2 --from shop-extra` has 3 rows in `dbo.extra`, and `DBCC CHECKDB` on `dev2` reports no errors

#### Scenario: Snapshot on each pool format
- **WHEN** the clone mode is `thin` or `copy` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`, once on a pool that uses format 1 and once on one that uses format 2, publishing at 2026-12-26T10:00:00.000Z (tested with a fake clock)
- **THEN** both exit with code 0, and `image.version` is null on format 1 and "base1@20261226T100000000Z" on format 2

### Requirement: A snapshot holds one moment in time
A snapshot SHALL hold every transaction of the branch whose commit was durable before the pause, and nothing of a transaction that was open. It may miss commits made with delayed durability shortly before the pause.

#### Scenario: Durable commit and open transaction
- **WHEN** the clone mode is `thin` or `copy`, row 6 of `dbo.t` in `dev1` was committed with full durability, a client inserted row 7 and has not committed, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, and a branch created from `base1` has row 6 and not row 7
- **AND** the client can then commit, and `dev1` has rows 6 and 7

#### Scenario: Snapshot under load
- **WHEN** the clone mode is `thin` or `copy`, 8 connections with no command timeout each insert the same id into `dbo.pair1` and `dbo.pair2` of `dev1`, on two data files, in one transaction in a loop, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, and a branch created from `base1` has the same ids in both tables and `DBCC CHECKDB` on it reports no errors

#### Scenario: Large open transaction
- **WHEN** the clone mode is `thin` or `copy`, an open transaction in `dev1` has written at least 300 MB of log, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, nothing of that transaction is in a branch created from `base1`, and the transaction can then commit in `dev1`

### Requirement: The source branch stays in use
`branch snapshot` MUST NOT close connections to the branch or roll back its transactions. It SHALL pause writes only while files are cloned. Reads SHALL keep SQL Server's normal isolation and locking: they go on, except one that has to write or that needs a row a waiting write has locked.

#### Scenario: Connections survive
- **WHEN** the clone mode is `thin` or `copy`, 8 connections with no command timeout write to `dev1` in a loop, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0 and all 8 connections go on without an error

#### Scenario: Reads during the pause
- **WHEN** the clone mode is `copy`, `dev1` has READ_COMMITTED_SNAPSHOT off and is paused, an update of row 5 of `dbo.t` waits and `sys.dm_tran_locks` shows its exclusive lock on that row only, and two other connections read row 5 and row 6 under READ COMMITTED
- **THEN** the read of row 6 returns before the pause ends, and the read of row 5 returns after it

#### Scenario: Backups of the branch
- **WHEN** the clone mode is `thin` or `copy`, `dev1` is in FULL recovery, a full backup of it was made, and `sqlbranch branch snapshot dev1 --as base1` exits with code 0
- **THEN** `msdb.dbo.backupset` has no new row for `dev1`, `dev1` is still in FULL recovery, and a differential backup made afterwards restores on top of the full backup

### Requirement: The pause has a limit
Without help from the client, the engine SHALL end the pause when it has lasted the limit after `ALTER DATABASE` returned: 30 s for a `thin` clone; in `copy` mode the file size at 10 MiB/s, at least 60 s. A trigger enabled, or a notification created, after the check can delay that statement, so this is no absolute maximum. At the limit the command MUST discard the copy and exit 1 with "operation_failed". The message SHALL name size and limit, and in `copy` mode the thin pool as a way out.

#### Scenario: Client stopped
- **WHEN** the clone mode is `copy`, the files of `dev1` are 100 MiB, and the client of `sqlbranch branch snapshot dev1 --as base1` is stopped with SIGSTOP during the pause while a write waits
- **THEN** the write finishes at most 70 seconds after the pause began
- **AND** while the client is stopped, `sqlbranch branch reset dev1` exits with code 1, and `sqlbranch status` shows the build as in progress
- **AND** after SIGCONT the command exits with code 1, `sqlbranch image list` does not show `base1`, and `sqlbranch branch reset dev1` exits with code 0

#### Scenario: Limits
- **WHEN** the limit is computed (tested with a fake connector) for a thin clone of 500 GiB, a copy of 100 MiB and a copy of 10 GiB
- **THEN** the batch sent to the engine has the limits 30, 60 and 1024 seconds

#### Scenario: Client goes on after the limit
- **WHEN** the client is stopped before it saw that `dev1` is paused, and goes on after the limit has passed (tested with a fake connector)
- **THEN** the command stops waiting, exits with code 1 with `error.code` "operation_failed", copies no file, and `sqlbranch branch reset dev1` exits with code 0 afterwards

### Requirement: A stalled pause is ended by the client
The command SHALL end its own pausing session when it has not ended 10 s after its release, or 10 s after the limit counted from just before the pause was requested, whichever is first. It MUST check session id and login time first and MUST NOT end a session with another login time. It MUST then discard the copy, exit 1 with "operation_failed", and MUST NOT name a trigger as the certain cause.

#### Scenario: Trigger enabled after the check
- **WHEN** the clone mode is `thin`, a server trigger for `ALTER_DATABASE` that writes to a table in `dev1` is enabled after the first check and before the pause (tested with a step injected there), the client keeps running, and a write to `dev1` waits
- **THEN** the write finishes at most 45 seconds after the pause was requested, the command exits with code 1 with `error.code` "operation_failed", and `base1` is not created

#### Scenario: Trigger enabled after the check, and the client stopped
- **WHEN** the same trigger is enabled after the first check, and the client is stopped with SIGSTOP before the limit
- **THEN** writes to `dev1` stay blocked while the client is stopped, and `sys.dm_server_suspend_status` names the pausing session
- **AND** a write works after `KILL` of that session, after `sqlbranch engine stop` and `sqlbranch engine start`, or after SIGCONT, when the command ends the session and exits with code 1
- **AND** disabling the trigger alone does not let a write through

#### Scenario: Session id used again
- **WHEN** the pausing session is gone and its id belongs to a session with another login time (tested with a fake connector)
- **THEN** no session is ended, and the command exits with code 1

### Requirement: The pause of another session is left alone
`branch snapshot` MUST NOT end a pause that another session made. When the branch is already paused, a backup of it runs, or its own pause was ended by another session, it MUST discard any copy and exit 1 with `error.code` "operation_failed".

#### Scenario: Already paused, or a backup runs
- **WHEN** another session holds a pause of `dev1`, or runs a `BACKUP` of it, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "operation_failed", and the command does not wait for the limit
- **AND** for a pause, the message names the pausing session and says to check that it is a stuck SqlBranch snapshot and not a backup before `KILL`
- **AND** for a backup, the message is "SQL Server refused to pause branch dev1 (error 5069). A backup or another ALTER DATABASE of it is probably running."
- **AND** the other pause or backup goes on

#### Scenario: Pause replaced by another session
- **WHEN** the clone mode is `thin` or `copy`, and during the copy another session ends the pause of `dev1` and starts its own (tested with a fault injected during the copy)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the other session still holds its pause, and `base1` is not created

#### Scenario: Reply lost
- **WHEN** the connection that paused `dev1` is lost before the command got its answer (tested with a fake connector)
- **THEN** the command exits with code 1, no statement that ends a pause was sent, and `base1` is not created

### Requirement: Changes at the start of a snapshot are noticed
`branch snapshot` SHALL read the files, filegroups, state and identity of the database again during the pause, and MUST exit 1 with `error.code` "operation_failed" when they differ from its first check. It MUST NOT attach, change or delete a file outside its own build folder.

#### Scenario: Data file added in between
- **WHEN** the clone mode is `thin` or `copy`, and `ALTER DATABASE dev1 ADD FILE` adds `late.ndf` after the first check and before the pause (tested with a step injected there)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the message says that `dev1` changed and to run the command again, and `base1` is not created
- **AND** `dev1` is online and `late.ndf` is still in its data folder

#### Scenario: Attached path outside the build folder
- **WHEN** the temporary database reports a file in `/pool/branches/dev1/data` after its attach (tested with a fake connector)
- **THEN** the command exits with code 1, the temporary database is detached and not dropped, and no file in that folder is deleted

### Requirement: Copy mode says that writes wait
When files are copied in full, `branch snapshot` SHALL say on standard error, before the pause: the size, that writes to the branch wait, the copy limit in seconds, and that clients with a shorter command timeout, often 30 seconds, can fail. It MUST NOT present the copy limit as the longest possible pause.

#### Scenario: Notice in copy mode
- **WHEN** the clone mode is `copy`, the files of `dev1` are 10 GiB, and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`
- **THEN** standard error contains "dev1", "10 GiB", "copy limit", "1024 s" and "30 s", and standard output is one JSON document
- **AND** in clone mode `thin` standard error has no such notice

### Requirement: A failed snapshot leaves the branch working
When `branch snapshot` fails or is cancelled after it began to create the image, writes to the branch SHALL resume, durable commits SHALL be kept, and the command SHALL remove only what it created itself and exit 1. If it cannot remove something, the message SHALL name it and `status` SHALL list it as `build_folder` or `build_database` and exit 1.

#### Scenario: Pool fills up
- **WHEN** the pool runs out of space, once while the files of `dev1` are copied (clone mode `copy`) and once while the copy is attached (clone mode `thin`)
- **THEN** each command exits with code 1, `dev1` is online and not paused, `base1` does not exist, and `sqlbranch status` reports no mismatches
- **AND** once there is free space, a row can be inserted into `dev1`

#### Scenario: Cancelled with Ctrl+C
- **WHEN** the clone mode is `copy` and the user presses Ctrl+C while the files of `dev1` are copied
- **THEN** the command exits with code 1, its message says that it was cancelled, a row can be inserted into `dev1`, `base1` does not exist, and `sqlbranch status` reports no mismatches

#### Scenario: Cancelled between two files
- **WHEN** the user presses Ctrl+C after the first of two files is copied, and the copy still ends with exit code 0 (tested with a fake runtime)
- **THEN** the command exits with code 1, its message says that it was cancelled, the pause ends before the copy is stopped, and `base1` does not exist

#### Scenario: Cleanup fails too
- **WHEN** the copy fails and its build folder `/pool/build/7f3a` cannot be deleted (tested with a fake runtime)
- **THEN** the command exits with code 1, the message names the first failure and `/pool/build/7f3a`, and `sqlbranch status` exits with code 1 and lists it as `build_folder`

### Requirement: A killed client or engine needs no repair of the branch
When the client of `branch snapshot` is killed, or the engine is stopped or killed, the branch SHALL be online and writable with no repair command (after `engine start` in the second case) and SHALL keep its durable commits. The one exception is a pause blocked by a server trigger or event notification that appeared after the check: then the engine has to be stopped and started, or the pausing session ended with `KILL`. `status` SHALL list what the command left, as for a killed build.

#### Scenario: Client killed during the copy
- **WHEN** the clone mode is `copy` and the client is killed while the files of `dev1` are copied
- **THEN** a row can be inserted into `dev1` within 10 seconds
- **AND** `sqlbranch image list` does not show `base1`, and `sqlbranch status` exits with code 1 and lists the build folder

#### Scenario: Engine stopped or killed during the copy
- **WHEN** the clone mode is `copy`, a row was committed in `dev1` with full durability, and during the copy the engine is stopped with `sqlbranch engine stop`, or its container is killed
- **THEN** after `sqlbranch engine start`, `dev1` is online, is not paused, has that row and accepts another one

### Requirement: Branches that cannot be snapshotted
Before pausing any writes, `branch snapshot` MUST exit 1 with "branch_not_found" when the source is not a branch SqlBranch created, and with "operation_failed" when it is broken, read-only, not ONLINE or not in MULTI_USER mode. The message SHALL name the branch and the reason.

#### Scenario: Not a branch
- **WHEN** a user created database `scratch` through the engine connection and runs `sqlbranch branch snapshot scratch --as base1`
- **THEN** the command exits with code 1, `error.code` is "branch_not_found", and `scratch` is unchanged

#### Scenario: Offline, read-only and single-user branches
- **WHEN** `dev1` was set OFFLINE, `dev2` READ_ONLY and `dev3` SINGLE_USER through the engine connection, and the user runs `sqlbranch branch snapshot` for each
- **THEN** each exits with code 1, `error.code` is "operation_failed", the message names the state, and all three keep it

### Requirement: Content that cannot be snapshotted
Before pausing any writes, `branch snapshot` MUST exit 1 with `error.code` "unsupported_feature" when the engine is older than SQL Server 2022, or when the branch has a FILESTREAM or memory-optimized filegroup, a database encryption key (TDE), or a file outside its own data folder. The message SHALL name the reason.

#### Scenario: SQL Server 2019 engine
- **WHEN** the engine runs SQL Server 2019 (tested with a fake connector) and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", and the message names SQL Server 2019 and `engineImage`

#### Scenario: Encrypted branch
- **WHEN** TDE was turned on in `dev1`, and once more after it was turned off again but the key is still there, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** each exits with code 1, `error.code` is "unsupported_feature", and the message names TDE

#### Scenario: File added elsewhere
- **WHEN** a user added the file `/var/opt/mssql/data/more.ndf` to `dev1` and runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `/var/opt/mssql/data/more.ndf`, and `/pool/build` has no new folder

### Requirement: Server triggers on ALTER DATABASE are refused
Before pausing any writes, `branch snapshot` MUST exit 1 with `error.code` "unsupported_feature" and name it when the engine has an enabled server-level DDL trigger for `ALTER_DATABASE`, or a server event notification for it that sends to a queue in the branch (its broker enabled), each also through an event group. Both can block the pause. Notifications with their queue elsewhere, or for other events, MUST NOT be refused.

#### Scenario: Audit trigger on the server
- **WHEN** a user created server trigger `audit_ddl` for `DDL_SERVER_LEVEL_EVENTS` and runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `audit_ddl`, and `dev1` was not paused
- **AND** after `DISABLE TRIGGER audit_ddl ON ALL SERVER` the same command exits with code 0

#### Scenario: Event notification with its queue in the branch
- **WHEN** server event notification `audit_events` for `DDL_SERVER_LEVEL_EVENTS` sends to a queue in `dev1`, named by the broker GUID of `dev1` or as `current database`, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `audit_events`, and `dev1` was not paused

#### Scenario: Event notification elsewhere
- **WHEN** the server has an event notification for `ALTER_DATABASE` with its queue in another database, or one for another event with its queue in `dev1`, and no trigger as above, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0

### Requirement: Snapshot input is checked first
`branch snapshot` MUST exit 2 before any Docker command when `--as` is missing or when an image name breaks the name rules.

#### Scenario: Missing image name
- **WHEN** the user runs `sqlbranch branch snapshot dev1`
- **THEN** the command exits with code 2, `error.code` is "usage_error", it names `--as`, and no Docker command runs

#### Scenario: Version ID as the new name
- **WHEN** the user runs `sqlbranch branch snapshot dev1 --as shop@20261201T020000000Z`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs

### Requirement: One operation on a branch at a time
While `branch snapshot` clones a branch, a reset, removal or second snapshot of it MUST exit 1 with `error.code` "operation_failed" without waiting, and `branch prune` SHALL skip it. A snapshot that starts while a reset or removal of the branch runs MUST fail the same way.

#### Scenario: Reset during a snapshot
- **WHEN** the clone mode is `copy`, `sqlbranch branch snapshot dev1 --as base1` is copying files, and the user runs `sqlbranch branch reset dev1`
- **THEN** the reset exits with code 1, `error.code` is "operation_failed", and names `dev1`
- **AND** the snapshot exits with code 0

#### Scenario: Snapshot during a reset
- **WHEN** `sqlbranch branch reset dev1` holds the branch and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the snapshot exits with code 1, `error.code` is "operation_failed", and `dev1` was not paused

#### Scenario: Prune during a snapshot
- **WHEN** the clone mode is `copy`, short-lived branch `t-old` has expired, `sqlbranch branch snapshot t-old --as base1` is copying files, and the user runs `sqlbranch branch prune --format json`
- **THEN** the prune exits with code 0 and `skipped` contains `t-old`

### Requirement: Snapshot output
With `--format json`, `branch snapshot` SHALL print `image` with the fields of `image build`, and `branch.name` with the source. `--quiet` SHALL print the image name. The text output SHALL name branch and image, and say in one line that data added to the branch, masked or not, is now in the image and that no post-build scripts ran.

#### Scenario: Snapshot in JSON
- **WHEN** the clone mode is `thin` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`
- **THEN** the command exits with code 0, `schemaVersion` is 1, `command` is "branch snapshot", `branch.name` is "dev1", `image.name` is "base1" and `image.cloneMode` is "thin"

#### Scenario: Snapshot as text
- **WHEN** the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** standard output contains "Image base1 is a snapshot of branch dev1." and one line with "masked" and "post-build scripts"

## MODIFIED Requirements

### Requirement: Names are checked before any action
Every command that takes a branch name (`create`, `snapshot`, `conn`, `reset`, `rm`) MUST apply the branch name rules and exit with code 2 before running any SQL or touching any file when the name breaks them.

#### Scenario: Path in a branch name
- **WHEN** the user runs `sqlbranch branch rm ../images/shop`
- **THEN** the command exits with code 2 and states the naming rule
- **AND** no database is dropped and no file in the pool is changed

#### Scenario: Path in the name of the branch to snapshot
- **WHEN** the user runs `sqlbranch branch snapshot ../images/shop --as base1`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs
