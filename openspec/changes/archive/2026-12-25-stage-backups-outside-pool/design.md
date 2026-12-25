# Design

## Context

The engine container has two mounts, `/pool` and `/var/opt/mssql`, and both are the pool. Every other path is in the container's writable layer, on Docker's own disk. A build stages a local backup in `/pool/build/<id>/backup.bak`, owned by SQL Server's user.

Build scripts run as the owner of the build database. Such a login can write files as SQL Server's user (`BACKUP`) and can restore its own database from any backup SQL Server can read, if it knows the path. Measurements and sources: [facts note](../../../docs/research/2026-12-25-backup-staging-facts.md).

## Goals / Non-Goals

**Goals:** the pool needs room only for the restored files; a pool that is too small fails before the long copy; staged copies are safe from other builds and do not stay behind.

**Non-Goals:** no copy at all, pool resizing, and protection from someone who controls Docker.

## Decisions

### D1. Stage in `/sqlbranch-staging` in the container's writable layer

| Path | Owner | Mode |
|---|---|---|
| `/sqlbranch-staging` | root : engine group | 0710 |
| `/sqlbranch-staging/<build id>-<token>.bak` | root : engine group | 0640 |

SQL Server can open a file whose path it is given, but cannot list the folder or write in it. The engine group is what `id -g mssql` prints, as in `CredentialsProtection`. The token is 128 random bits in hex. It is needed because every login can read the build id in `sys.databases`.

A build that stages there creates the folder if it is missing, as root (D3). So this works in existing engines. Only root can write to `/`, so nobody can plant a link there. The copy uses `docker cp` as today and then sets owner and mode.

*Alternatives:*
- `/var/opt/mssql/staging` (the draft). Rejected: it is `/pool/engine/staging`.
- A new volume or bind mount. Rejected: existing engines would have to be recreated.
- `/tmp` or `/var/tmp`. Rejected: SQL Server's user can write there.
- Restore from a named pipe. Rejected: SQL Server refuses it (error 3201).
- Serve the file to the engine as S3 storage. Rejected: needs SQL Server 2022, a trusted certificate and a server in the client, far too much for this fix.

### D2. Read the size from the first 1 MiB

This comes first, because the choice of the place needs the size. The client writes the first 1 MiB of the backup to `/tmp/sqlbranch-head-<build id>-<token>.bak` in the engine container, through the existing streaming `docker exec`, readable by SQL Server's user only. `RESTORE LABELONLY` and `RESTORE FILELISTONLY ... WITH FILE = 1` run on it, the `Size` column is summed, and the file is deleted right away. If the client is killed before that, the file stays until the next build removes it (D7). It is outside the pool, so the read needs no room there and the build folder is still made after the space check: a full pool gives `pool_full`, not a failed `mkdir`. It is never restored, so it needs no more protection than that. The engine gave all files and their sizes from 64 KiB on 2022 and 2025; 1 MiB leaves a margin.

The full inspection cannot run on the head: of a cut-off backup `RESTORE HEADERONLY` returns a row without type, database name or version. So the head proves neither the backup type nor the SQL Server version.

- The read uses its own connection, so a failure cannot harm the session that holds the build's locks.
- If the read works, its sizes are used for the place and the early space check, and for nothing else.
- Every failure except a cancel is caught, and the build goes on without a size. The full inspection after the copy gives the errors a user sees.
- No size is used when the head shows a backup that cannot be restored: `FamilyCount` above 1 (striped), data files with `BackupSizeInBytes` 0 (log), or a file of type `S` (FILESTREAM or memory-optimized). The build then goes on as without the read and ends in the error of the full inspection.
- A differential backup and a backup from a newer SQL Server cannot be told from a full one by the head. With too little space they are refused with "pool_full" before the copy, so that message says that the backup was not checked (D4).
- With `--backup-set` above 1 the step is skipped, because later sets are not at the start.

A backup in the import folder is not copied, so nothing changes for it. The check after the copy stays, because free space can change during the copy.

*Alternatives:* parse the backup format in the client (rejected: only the engine reads backups), keep only the late check (rejected: that is half of the problem), or refuse only after the copy and the full inspection (rejected: a backup that does not fit would again be copied first).

### D3. Choose the place before the copy

One `df` call reads `/` and `/pool`. A `loop-xfs` pool is a sparse file on the container host's disk. It grows during the restore, and `df /pool` does not show that. So it always counts as sharing Docker's disk. A `plain` pool counts as sharing it when total and available bytes of `/` and `/pool` are equal, as measured with a pool in a Docker volume.

| Pool | Size from D2 | Engine's disk is used when `df /` shows at least |
|---|---|---|
| Shares Docker's disk | known | backup + restored files + 1 GiB |
| Shares Docker's disk | not known | never |
| Separate disk (`plain`) | known or not | backup + 1 GiB |

Otherwise the copy goes to the pool. The 1 GiB keeps Docker's disk from filling to the last block.

The staging folder is created only when the engine's disk is chosen. If creating it fails, the build stages in the pool and says so in one warning on standard error: nothing has been copied yet. A `docker_unavailable` error is not caught. A copy that goes to the pool needs only the engine group, which is read without creating anything.

Without a size, a shared disk could fill during the restore in a build that today stops with `pool_full`. Staging in the pool is what happens today, so it is never worse. This includes `--backup-set 2` on a managed pool.

If Docker's data is on another disk than the `loop-xfs` file, the rule asks for more than needed. Then the build stages in the pool, as today. If other writes make the two `df` results of a shared `plain` pool differ, the copy may go to the engine's disk with too little room for the restore. The check after the copy then gives `pool_full`, late, as today.

**In the pool**, the copy is `<build folder>/<build id>-<token>.bak`, with the owner and mode of D1. SQL Server's user owns the build folder, so everything that removes a build folder today still works, also from an older client.

*Alternative:* fail when the engine's disk is too small. Rejected: machines with a small Docker root and a large pool work today.

### D4. The early check, and one copy at a time

| Where the copy goes | Free pool space must be at least |
|---|---|
| Engine's disk | restored files; 1 MiB or the backup size, whichever is less, when the size is not known |
| Pool, size known | restored files + backup |
| Pool, size not known | backup; the restored files are checked after the copy |

Every refusal before the copy adds, after the sizes and before any advice (the `poolSize` hint of D5 comes after it):

```text
The backup itself was not checked yet: SqlBranch can only restore a full backup from the same or an older SQL Server version, so make sure of that before you change the pool.
```

The check after the copy and the full inspection does not add it. The build folder is made after this check, just before the copy, while the lock is held.

`df` does not see a copy that another build is about to make. So a build takes the session lock `sqlbranch:staging` before `df` and gives it back when the copy ends, in either place. A second build waits, prints "Waiting for another build that is copying its backup" once, and tries again every 2 seconds, like the wait for a credential name. An engine error or a cancel ends the build as it does there, and cleanup runs. If the client dies, SQL Server frees the lock. Builds that copy nothing do not take it.

*Alternatives:* let the second build fail (rejected: it only has to wait), or hold the lock until the restore ends (rejected: builds would run one after another).

### D5. The `pool_full` message

For the restored files, on a managed pool:

```text
The pool is too full for the restored database files: it needs 80 GiB and 54 GiB is available. A pool with poolSize 100GB would fit them. The size is fixed when the pool is created: set poolSize, then run 'sqlbranch teardown --force' and 'sqlbranch init'. This removes every image and branch. The container host needs 100GB of free space for the new pool, so check that first.
```

`init` fails with `host_disk_full` when that space is missing, and by then `teardown` has removed everything. So the message says it.

Suggested size = (pool used + space needed) × 1.1, rounded up to the next 10 GB. "Used" is total minus available from `df`, so it includes XFS's own data and existing images. When the copy goes to the pool, the space needed includes the backup. Other backends get the sizes without `poolSize`.

### D6. Delete the copy right after the restore

`msdb.dbo.backupmediafamily` shows the path of a restored backup to every login once the restore ends. So the copy is deleted as the next step, before the build reads anything from the restored database (today it reads the triggers next) and before its scripts run. The separate delete before publishing a replacement goes away. Cleanup after a failure or cancel deletes the copy too, as root.

A gap of moments remains between the end of the restore and the delete, in which another build's script could read the path and open the file. It is accepted.

*Alternative:* keep the copy until the end of the build, as today. Rejected: it holds disk space and leaves the path known for as long as the scripts run.

### D7. Leftovers

| Who | What it does |
|---|---|
| `image build` from a backup, URL or scripts | Before its space check, lists the staging folder as root, and the head files with `find /tmp -maxdepth 1 -type f`, also as root. It skips its own id, because a session can take its own lock again. For each other file it tries the lock of that build id. If it gets the lock, the build is dead and the file is deleted. A failure is a warning |
| `status` | Lists the staging folder with its own root command, because the existing listing runs as SQL Server's user. If that fails, `status` fails with `operation_failed`, like the existing listing. It only tests the lock. Dead builds become mismatches of kind `staged_backup`. It does not list head files: each holds 1 MiB at most |
| `teardown`, or a new engine container | The staging folder and the head files go with the container |

A build takes its lock before it creates any file and holds it until it ends. SQL Server frees the lock when the client dies or the engine stops.

SQL Server's user can write to `/tmp`, so a name there proves nothing by itself. Only a regular file whose name matches `sqlbranch-head-<12 hex>-<32 hex>.bak` exactly counts, and the path to delete is built from the checked name. In the staging folder the pattern is `<12 hex>-<32 hex>.bak`. Other names are ignored.

Leftovers in the pool are in the build folder, which `status` lists already. The next build does not remove that folder, as today.

*Alternative:* clean up in `status` or `engine start`. Rejected: `status` changes nothing today, and `engine start` would need its own rules for a case the next build covers.

### D8. Root commands

A few more fixed scripts run through `ExecAsRootAsync`: create the staging folder, list it, and delete one file. Ids and tokens are checked against the pattern above before they go into a command. None of them touches `/pool/engine`, so the protection of the password file is not affected.

### D9. Ctrl+C

Ctrl+C can reach the build as a `SqlException` of a cancelled `RESTORE`, or as a failed `docker cp` that got the signal too. A failure is shown as a cancel when the token was already cancelled when the step failed, the build did not succeed and no version was published. When it is not known whether a version was published, the failure keeps its own message.

A cancel whose cleanup cannot remove something names it and points to `status`. It does not say that what the build created was removed. A head file that could not be deleted is tried again in that cleanup.

## Risks / Trade-offs

- **Reading a cut-off backup is not documented.** A failed read only loses the early error and, on a managed pool, the new place. A wrong size is unlikely, because it comes from the backup's own header.
- **Docker's disk needs room for the backup.** On Docker Desktop that is the VM disk. A leftover copy stays there until the next build; `status` shows its size.
- **Two restores at once can still fill the host's disk.** The lock ends with the copy, so a second build does not see how much the first restore will still write. Builds then fail with `operation_failed`. This can happen today too, but an extra copy outside the pool makes it a little more likely.
- **A copy staged in the pool is less protected.** Its folder belongs to SQL Server's user. `BACKUP` over the root-owned file and `RESTORE ... WITH REPLACE, MOVE` onto it are still denied (measured on 2022 and 2025). A script may be able to delete it with `xp_delete_file` (not measured), which is no worse than today. Task 1.5 tests the first two in both places and the delete on the engine's disk.
- **Storage that ignores file owners** (a macOS folder shared into Docker Desktop) cannot protect a copy staged in the pool. The copy on the engine's own disk is protected.
- **An older client does not see the new folder.** Its `status` does not list leftovers there. Its builds still stage in the pool and do not take the new lock.
