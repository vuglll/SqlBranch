# Copying a live branch: facts, 2026-12-25

Facts behind the change `add-branch-snapshots`. All sources were read and all
runs were made on 2026-12-25.

**Answer.** A branch does not have to be detached or taken offline.
`ALTER DATABASE ... SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON` pauses its writes for
under a second on a thin pool. Connections and open transactions survive, and the
branch resumes by itself when the client dies or the engine restarts. A client that
hangs would keep the pause, so the engine has to end it: see "A limit that the
engine enforces".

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
combination. The runs below and task 2.6 of the change cover it.

- [Delayed durability](https://learn.microsoft.com/en-us/sql/relational-databases/logs/control-transaction-durability):
  such a commit is reported before its log is on disk. It can be lost in a crash and
  also in a planned restart. A later fully durable commit in the same database, or
  `sp_flush_log`, makes it durable.
- [Moving a TDE database](https://learn.microsoft.com/en-us/sql/relational-databases/security/encryption/move-a-tde-protected-database-to-another-sql-server):
  the target server needs the certificate or key that opens the database encryption key.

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
| Client process stopped with SIGSTOP for 20 s | **Stays frozen** until the client goes on or dies, unless the engine has a limit (below) |
| Another `sa` session runs `SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` | **Resumed, and the first session is not told.** It has to look in `sys.dm_server_suspend_status` |
| Freeze while a `BACKUP` of the branch runs | Fails at once with error 3081, the same as for a branch that is frozen already |
| Freeze of an offline branch | Fails with error 5069 |
| Freeze of a read-only or single-user branch, or one with a database snapshot | Works |
| No free block in the pool (2025) | `cp` fails, the branch resumes, stays online and readable |

`sys.dm_server_suspend_status` has the columns `db_id`, `db_name`,
`suspend_session_id`, `suspend_time_ms`, `is_diff_map_cleared` and
`is_write_io_frozen` (read from the engine).

One more result speaks against closing the branch: on the full pool,
`teardown` could not switch a database to single-user, because the engine
"could not restart" it. A database that is closed on a full pool may not open again.

## A limit that the engine enforces

Second round of runs, with a small throwaway C# program on Microsoft.Data.SqlClient
7.1.2 (`Pooling = false`, `ConnectRetryCount = 0`) on the Mac, same two versions. One
batch does the freeze, then waits with `sp_getapplock` and a lock timeout for a lock
that a second session of the client holds, then checks that it still owns the freeze.
It ends with `RAISERROR(..., 20, 1) WITH LOG`, which ends the session and so the freeze.

| Case | 2022 | 2025 |
|---|---|---|
| Client releases the lock after 1 s | Resumed 14 ms later | Resumed 30 ms later |
| Client does nothing, limit 2 s | Resumed after 2.0 s | Resumed after 2.0 s |
| SIGSTOP of the client, limit 10 s, a write that started after about 3 s | Write done after 7.0 s | 7.2 s |
| Engine cut from its network, limit 10 s, a write that started after about 5 s | Write done after 5.1 s | 5.3 s |
| Already frozen by another session | Error 3081 and 5069; the other freeze stays | Same |
| Another session ends our freeze and starts its own | Our batch reports "lost"; the other freeze stays | Same |
| `engine stop` during the freeze | Stops in 3.5 s; online after the start, committed row kept | 4.1 s, same |

`docker network disconnect` was used for the cut, so the client saw no reset. A
client that comes back can still release its lock after the limit; that release
succeeds. Only the answer of the batch says whether the limit was reached.

Ending the batch with `SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` also worked, but `OFF` ends
the freeze of any session. Each end by severity 20 writes to the error log:

```
Error: 50000, Severity: 20, State: 1.
sqlbranch pause held rc 1
```

**DDL triggers**, the same on both versions:

| Trigger | During the freeze |
|---|---|
| Database trigger for `DDL_DATABASE_LEVEL_EVENTS` | Does not fire |
| Server trigger for `ALTER_DATABASE` that writes to `master` | Fires, no harm |
| Server trigger that raises an error | The statement fails, but the branch **is frozen**, until the session ends |
| Server trigger that writes to the frozen branch | The batch **hangs and passes its limit**: still frozen 9 s after the start with a limit of 4 s. `KILL` of the session freed it |

`sys.server_trigger_events` lists `ALTER_DATABASE` also for a trigger on the group
`DDL_SERVER_LEVEL_EVENTS`.

**The final batch.** A third round tested the batch of design D2 as written there (without
the prefix "sqlbranch pause"), with `RAISERROR(N'%s', 20, 1, @result) WITH LOG`. The same on both versions:

| Case | Result |
|---|---|
| Already frozen by another session | "failed 5069 ALTER DATABASE statement failed.": `CATCH` sees 5069, not 3081. The other freeze stays |
| Server trigger that raises an error with `%`, `%s` and `%d` in its text | "failed 50000 100% bad %s %d here"; the session is gone, the branch is not frozen |
| Server trigger that writes to the frozen branch, limit 4 s, client runs | No answer after 14 s. `KILL` from the main session, with session id and login time checked, freed the branch within 0.1 s. A write that waited finished after 11.1 s (2022) and 11.3 s (2025), counted from its own start |
| The same trigger, client stopped with SIGSTOP and later killed with `kill -9` | **Still frozen** 22 s after the start, and also 10 s (2022) and more than 2 minutes (2025) after the client was killed: the engine does not notice the lost client. On 2025, `KILL` of the session in `sys.dm_server_suspend_status` freed the branch |
| Event notification for `ALTER_DATABASE` | The freeze works, one notification arrives |
| Triggers on `DDL_EVENTS`, `DDL_DATABASE_EVENTS`, `DDL_SERVER_LEVEL_EVENTS`, `ALTER_DATABASE` | All four are listed with the event `ALTER_DATABASE` |

**Reads.** An `UPDATE` waited with `WRITELOG`. Reading another row took 0 ms. Reading
the same row waited until the freeze ended (8.4 s), on both versions, with
READ_COMMITTED_SNAPSHOT off.

## Attach, seal and backups

One more copy per version, taken with four writers that insert pairs on two data files,
and one open transaction. It had written 70 MB of log on 2022 and 1.8 GB on 2025.

- No unpaired id in 128,341 (2022) and 69,075 (2025) pairs, nothing of the open
  transaction, `CHECKDB` clean. The transaction committed afterwards. The freeze
  started within 0.5 s and 0.9 s of the start of the client.
- Attach with all files: 4.5 s and 13.5 s. The time is mostly the rollback.
- Attach without naming the second data file: error 5120 for
  `/pool/branches/dev1/data/two.ndf`, **the file of the source branch**.
- SIMPLE, checkpoint, detach, log moved away, `ATTACH_REBUILD_LOG`, FULL again: works
  on both, `CHECKDB` clean.
- In the copy: TRUSTWORTHY and Service Broker off, both still on in the source; the
  database user is there; the DDL trigger of the copy wrote no row during attach, seal
  and (2025) a renamed file. A server trigger saw `CREATE_DATABASE` and `ALTER_DATABASE`.
- A full backup before and a differential backup after the copy restored together. The
  only backups in `msdb` were the ones the test made itself.
- TDE: `sys.dm_database_encryption_keys` has a row for the database. It also has one for
  `tempdb`, which has to be ignored.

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
- `ImageImporter` stops a worker in the container by its process id, and waits for it.
- `ImageCommands.Describe` has no text for a source type other than scripts, BACPAC or backup.

## The pause as built

Tasks 1.5 to 1.7: `BranchPause` against real engines, 2022 (16.0.4325.4) and
2025, on the same Mac, on a `loop-xfs` pool, 2026-12-25. The databases are
small ones made by the tests. A time "after the pause was seen" starts when the
test first saw the row in `sys.dm_server_suspend_status`.

| Case | 2022 | 2025 |
|---|---|---|
| A pause with a plain `cp`, whole call | 0.09 s | 0.63 s |
| SIGSTOP of the client, limit 20 s, a waiting write finished | 19.97 s after the pause was seen | 19.86 s |
| `kill -9` of the client, a waiting write finished | 0.02 s after the kill | 0.03 s |
| Blocking trigger, client runs, limit 10 s, a waiting write finished | 9.97 s after the pause was seen | 10.00 s |
| Blocking trigger, client stopped for 30 s and continued, a waiting write finished | 30.22 s after the pause was seen | 30.35 s |
| Blocking trigger, client stays stopped: `engine stop` and `engine start` | Took 11.4 s; the database is online, not paused and writable | 11.8 s, same |
| Event notification for `ALTER_DATABASE`, queue in another database | The pause works and the message arrives | Same |
| Event notification for `ALTER_DATABASE`, queue in the paused database | **`ALTER DATABASE` waits on `WRITELOG` and does not return**; the client's `KILL` ends it | Same |

The last row differs from the earlier rounds, which found that event
notifications run outside the statement: that holds only when delivery does not
have to write to the paused database. Design D2 therefore refuses a
notification whose queue is in the branch.

A test process that stops one of its own child processes with SIGSTOP spins on
macOS in .NET's child reaping, so the tests start such a client through a shell.

## Copies with the same broker id

Measured on 2022 (16.0.4325.4) and 2025 (17.0.5065.9): one database detached
and its files attached twice, as `b1` and `b2`. The event notification for
`ALTER_DATABASE` names the shared `service_broker_guid`; its queue is in `b1`.

| Case | Result, same on both |
|---|---|
| After `FOR ATTACH` | Same GUID, broker off in both |
| Broker on in `b1`, then in `b2` | Error 9772 for `b2`: only one can have it on |
| Broker on in `b1`, pause `b2` | Returns; the message arrives in `b1` |
| Broker on in `b1`, pause `b1` | `ALTER DATABASE` waits on `WRITELOG`; `KILL` ends it |
| Broker off in both, pause `b2` | Returns; the message waits in the transmission queue of `msdb` |
| Broker off in both, pause `b1`, which holds the queue | Returns; the message waits in the same way |

## Not verified

| Fact | Settled by |
|---|---|
| SIGSTOP during a real copy of a large branch | Task 4.1 |
| Change data capture, full-text indexes | Not tested, not claimed |
| Loss of commits with delayed durability in a copy | Not tested; the change does not promise them |

In all rounds the containers, the pool files and the empty pool folder of these runs were
removed. No other container, volume or pool was touched.

## The engine crash during a pause under emulation (2026-12-25 and 26)

On an Apple Silicon Mac, engines exited with code 139 during a pause, 21 to
26 s after the error log line `Using 'dbghelp.dll' version '4.0.5'`. SQL
Server's own telemetry session (`SQLServerCEIP`) loads it, about 6 to 10
minutes after the engine started. It came once per start in runs of up to
20 minutes.

Engines with a pause running at that moment:

| Host | Pause | Another client calls `xp_msver` | Crashed |
|---|---|---|---|
| Mac, emulated | normal | no | 0 of 3 |
| Mac, emulated | normal | yes | 3 of 5 |
| Mac, emulated | held by a blocking trigger | one yes, one only SQL Server's own calls | 2 of 2 |
| Native Linux (GitHub runner), 2022 and 2025, both pools | normal, 12 minutes | yes | 0 of 8 |

- One of the three crashes in the second row has no captured exit code.
- Two emulated engines without a pause at that moment survived it, and later
  pauses on two others did too.
- In the first four Linux runs the test failed after the pause for a reason of
  its own: its waiting write had a client timeout of 600 s. The engine had
  answered every call for 722 s. The next four passed and also checked that
  `dbghelp.dll` was loaded before the end of the pause.
- Not known: why it crashes, and whether the databases come back clean after
  this crash. Two attempts to cause it for that check did not crash.

## The command on a real engine (2026-12-26)

Measured with `branch snapshot` on 2022 (16.0.4325.4) and 2025 (17.0.5065.9)
under emulation on an Apple Silicon Mac.

**An engine killed during the pause.** `docker kill` of the test engine while
the copy of a paused branch waited, then `sqlbranch engine start`. The branch
was online with the row committed before the pause and took another one.
`DBCC CHECKDB` of that branch and of a second branch reported no errors, on
both versions, on a thin pool and on a `plain` pool. This is a killed
container, not the crash under emulation above, and both databases had no
writes in flight at the moment of the kill.

**A thin pool that is full after the clone.** The pool (XFS with reflink) had
256 KiB free when the copy was attached. SQL Server did not report "No space
left". In different runs it reported operating system error 31 on a read or a
write of the copied data file, or "Could not open new database", at the attach
or at a later step, and error 31 came with a severity that closes the
connection. So SqlBranch also looks at the free space of the pool to name the
failure `pool_full`, and drops the temporary database over a new connection.

**Statistics and reads.** In copy mode the first read of a table that had to
update its statistics waited until the pause was over, like any write. After
`UPDATE STATISTICS` the read of an unlocked row returned during the pause.

**CHECKDB on a plain pool** needs `WITH TABLOCK` there (operating system error
31 without it), as for any branch (`docs/branches.md`).

## A 50 GB branch under load, and the released 0.2.3 tool (2026-12-26)

Native x86-64 Linux (GitHub runner `ubuntu-latest`), SQL Server 2022, thin pool
of format 1. The image holds 50.2 GiB of generated rows, built with
`image build --from-scripts`. Four connections write to the branch for about
70 s, each in a loop of one transaction that updates a random row and inserts a
numbered one, while three snapshots are taken.

| | 50.2 GiB | 1.07 GiB |
|---|---|---|
| Total time of `branch snapshot`, three runs | 2.5, 2.5, 2.3 s | 2.5, 2.4, 2.3 s |
| Longest time between two commits of a writer, over all runs | 159 ms | 398 ms |
| The same without a snapshot, over 8 s | 82 ms | 81 ms |
| Writers that ended with an error | 0 of 4 | 0 of 4 |

The time between two commits is what a client sees, so it is an upper limit for
the pause. It does not grow with the size of the branch. A branch made from the
snapshot had, for each writer, every row up to its last one, with none missing.

The released 0.2.3 tool on the same pool: `image list`, `branch create` from a
snapshot and `branch list` ended with exit code 0, and the new branch took a
write. `image list` shows `-` as the source of a snapshot.

An earlier try on the Mac with a 50.8 GiB copy of StackOverflow2013 did not get
to the snapshot: the disk of the Mac was full, and the image build failed.

## The full suite (2026-12-26)

`SQLBRANCH_IT=1`, all integration tests, SQL Server 2022 and 2025.

| Host | Pool | Format | Passed | Failed | Skipped |
|---|---|---|---|---|---|
| Native x86-64 Linux (GitHub runner, run 51907554812) | loop-xfs | 1 | 302 | 0 | 16 |
| The same | plain | 1 | 274 | 0 | 44 |
| Native x86-64 Linux (run 51921821044) | loop-xfs | 2 | 304 | 0 | 14 |
| The same | plain | 2 | 275 | 1 | 42 |
| Docker Desktop, Apple Silicon Mac, emulated | loop-xfs | 1 | 301 | 2 | 15 |

**The failure on format 2** was a fault of the test
`Reads_go_on_during_the_pause_except_of_a_row_a_waiting_write_has_locked`. It
waited until the database had exactly one row lock, but SQL Server's ghost
cleanup can wait for the pause too and then holds row locks of its own. A probe
on SQL Server 2025 met this in 33 of 480 rounds, on both formats; each time the
test's write held its one lock. The test now counts only the locks of its own
write and passed 480 of 480 rounds.

**The two failures on the Mac:**

- `The_engine_survives_xp_msver_during_a_normal_pause` on 2022: the connection
  was lost about 9 minutes into the pause, and the exit code of that engine was
  not captured. Run three more times it passed once and failed twice, both times
  with exit code 139. This is the crash under emulation described above.
- `A_managed_pool_reports_thin_and_leaves_no_helper_container` saw the engine of
  another test run on the same machine. Alone it passed.

**Skipped tests**, by reason:

- In every run: four that need real Azure Blob Storage or S3, and one that
  checks that a skipped test is not counted as passed.
- On Linux: two that need Docker Desktop (the 100 GB pool size and a folder
  shared into Docker Desktop).
- On `loop-xfs`: the two copy-mode tests of `branch snapshot`, on each version
  (reads during the pause, Ctrl+C during a running copy). They ran on `plain`.
- On `plain`: the tests of thin branches, of the managed pool and of a full pool.
- Tests that need one pool format are skipped on the other. On format 1 these are
  the three spikes of image refresh and the two nightly round trips.

**Final checks** at 990c1cc with the corrected test: `dotnet build -c Release`
with warnings as errors, 0 warnings; Core 2298 passed, 1 skipped; Testing 15
passed; `openspec validate add-branch-snapshots --strict` passes.
