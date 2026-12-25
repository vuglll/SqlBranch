# Copying a live branch: facts, 2026-12-25

Facts behind the change `add-branch-snapshots`. All sources were read and all
runs were made on 2026-12-25.

**Answer.** A branch does not have to be detached or taken offline.
`ALTER DATABASE ... SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON` pauses its writes for
well under a second on a thin pool. Connections and open transactions survive,
and the branch resumes by itself when the client dies or the engine restarts.

**Test setup.** Docker Desktop on an Apple Silicon Mac (Engine VM: 10 CPUs, 7.7
GiB), SQL Server under x86-64 emulation, so times are not those of a Linux host.
Another agent's test engine was running at the same time. One throwaway engine
at a time, created and removed with this repository's own CLI through
`tests/SqlBranch.CliHarness`, on a `loop-xfs` pool:

- SQL Server 2022 CU28 (16.0.4325.4): branch of 5,832 MiB data and 813 MiB log, pool format 1
- SQL Server 2025 (17.0.5065.9): branch of about 0.4 GiB data, pool format 2

Load: 8 connections on 2022, 4 on 2025. Each loops over one transaction that
inserts the same id into `pair1` and `pair2` and updates rows of a large table.
A clone is consistent when no id is in only one of the two tables.

## What Microsoft documents

- [Transact-SQL snapshot backup](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/create-a-transact-sql-snapshot-backup):
  SQL Server 2022 and later, also on Linux. SQL Server prepares the data and log
  files so that they can later be restored, then pauses writes; reads go on.
  `MODE = COPY_ONLY` leaves the differential bitmap alone. The documented restore is
  `RESTORE ... WITH METADATA_ONLY`, which the page compares to an attach. The page
  does not say what happens when the session that froze the database ends.
- [Detach and attach](https://learn.microsoft.com/en-us/sql/relational-databases/databases/database-detach-and-attach-sql-server):
  a copied database can be attached. An existing log file is used whether or not
  the database was shut down cleanly. Attach turns off Service Broker and
  TRUSTWORTHY. A log cannot be rebuilt for a read-only database. A
  replicated database, or one with a database snapshot, cannot be detached.
- [ALTER DATABASE SET](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-database-transact-sql-set-options):
  OFFLINE closes the database and shuts it down cleanly. `ROLLBACK IMMEDIATE` ends
  the other connections.

Plain `FOR ATTACH` of files cloned during the freeze is therefore supported by
two documented statements put together, but no page describes exactly that
combination. The runs below and task 1.5 of the change cover it.

## Three ways to get consistent files

6.5 GiB branch under load, SQL Server 2022.

| | Freeze | OFFLINE, then ONLINE | Detach, then attach |
|---|---|---|---|
| Time without clone | 0.35 to 0.54 s | 3.3 s + 0.1 s | 5.6 s + 0.15 s (an earlier run: 0.15 s + 0.12 s) |
| Connections that survive | 8 of 8, and an open transaction committed later | 0 of 8 | 0 of 8 |
| Client killed halfway | Writes resume at once | Branch stays offline, also after an engine restart | Database is no longer registered (not run; follows from the documentation) |
| SQL Server | 2022 and later | All | All |

A clone of the files with `cp --reflink=always` took 64 to 83 ms on 2022 and 41
to 51 ms on 2025. The whole freeze, clone included, was 0.45 to 0.61 s under load
and 0.19 to 0.29 s idle on 2022, and 0.42 to 0.72 s on 2025. The slowest
transaction of the 8 writers was 1.0 s on 2022 (2.0 s in an earlier run that was
not counted, because its writers reused ids); on 2025 it was 0.12 s.

Cloning without a freeze is not an option: the files are cloned one after the
other, so data and log would come from different moments.

## The clones are consistent

Five clones on 2022 and three on 2025, all taken under load, attached with
`CREATE DATABASE ... FOR ATTACH`: no unpaired id in any of them, and `DBCC
CHECKDB` had no findings. Attach with recovery took 0.4 to 0.8 s. A transaction
that was open during the freeze is not in the clone.

On 2022 one clone then went through the steps of an image build: SIMPLE,
checkpoint, detach, delete the log, `ATTACH_REBUILD_LOG`. It kept its rows and
passed `CHECKDB`. After attach on 2025: recovery model FULL kept, TRUSTWORTHY
and Service Broker off, owner `sa`.

## Failures

| Event | Result |
|---|---|
| `kill -9` of the client that holds the freeze, a write waiting | 2022: the write finished at once. 2025: not frozen any more (no waiting write in that run) |
| `KILL` of its session | Resumed |
| Client disconnects | Resumed |
| Engine container killed during the freeze (2022) | After `engine start` the branch is online, writable, and the last committed row is there |
| Client process stopped with SIGSTOP for 20 s | **Stays frozen** until the client goes on or dies |
| Another `sa` session runs `SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` | **Resumed, and the first session is not told.** It has to look in `sys.dm_server_suspend_status` |
| Freeze while a `BACKUP` of the branch runs | Fails at once with error 3081 |
| Freeze of an offline branch | Fails with error 5069 |
| Freeze of a read-only or single-user branch, or one with a database snapshot | Works |
| No free block in the pool (2025) | `cp` fails, the branch resumes, stays online and readable |

`sys.dm_server_suspend_status` has the columns `db_id`, `db_name`,
`suspend_session_id`, `suspend_time_ms`, `is_diff_map_cleared` and
`is_write_io_frozen` (read from the engine).

One more result speaks against closing the branch: on the full pool,
`teardown` could not switch a database to single-user, because the engine
"could not restart" it. A database that is closed on a full pool may not open again.

## Copy mode

A full copy of the 6.5 GiB took 82 s on this Mac, and writes were paused for all
of it. A client that wrote during the copy got its 30 s command timeout. With OFFLINE
the branch would be closed for the same time.

## Facts from the code

- The session of `SqlClientEngineConnector` has `Pooling = false`, so closing it
  ends the engine session and the freeze.
- `BranchRecord` and `ImageManifest` ignore unknown JSON fields when read; 0.2.2
  `BranchRecord` has no strict option either.
- 0.2.2 `image list` shows `-` as the source of an image with an unknown `sourceType`.
- `pool upgrade`, `branch reset`, `image prune` and the image lists bind a branch
  without a recorded base by comparing its `createdAt` with the image's `builtAt`.
  A copy of a branch has a later `createdAt`, so it would be bound to a newer image
  than its source.
- `pool upgrade` waits for the lock of every branch that existed when it started.

## Not verified

| Fact | Settled by |
|---|---|
| Times and behavior on native x86-64 Linux, and with a 50 GB branch | Task 4.1, 4.2 |
| Rebuilding the log of a clone on 2025 (not run) | Task 1.5 |
| `plain` pool with real copies | Task 1.5 |
| Encrypted (TDE) databases, change data capture, full-text indexes | Not tested, not claimed |
| Full disk during the attach of a clone | Task 1.4 |

All containers, the pool files and the empty pool folder of these runs were
removed. No other container, volume or pool was touched.
