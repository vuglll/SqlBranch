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

Each build creates the folder if it is missing, as root. So this works in existing engines. Only root can write to `/`, so nobody can plant a link there. The copy uses `docker cp` as today and then sets owner and mode.

*Alternatives:*
- `/var/opt/mssql/staging` (the draft). Rejected: it is `/pool/engine/staging`.
- A new volume or bind mount. Rejected: existing engines would have to be recreated.
- `/tmp` or `/var/tmp`. Rejected: SQL Server's user can write there.
- Restore from a named pipe. Rejected: SQL Server refuses it (error 3201).
- Serve the file to the engine as S3 storage. Rejected: needs SQL Server 2022, a trusted certificate and a server in the client, far too much for this fix.

### D2. Read the size from the first 1 MiB

This comes first, because the choice of the place needs the size. The client writes the first 1 MiB of the backup to `<build folder>/head-<token>.bak` in the pool, through the existing streaming `docker exec`. `BackupInspector.InspectAsync` runs on it, and the file is deleted. The engine answered correctly from 64 KiB in every test; 1 MiB leaves a margin.

- The read uses its own connection, so a failure cannot harm the session that holds the build's locks.
- If the read works, its sizes are used for the place and the early space check, and for nothing else.
- Every failure except a cancel is caught, and the build goes on without a size. The full inspection after the copy gives the errors a user sees, as today.
- With `--backup-set` above 1 the step is skipped, because later sets are not at the start.

A backup in the import folder is not copied, so nothing changes for it. The check after the copy stays, because free space can change during the copy.

*Alternatives:* parse the backup format in the client (rejected: only the engine reads backups), or keep only the late check (rejected: that is half of the problem).

### D3. Choose the place before the copy

One `df` call reads `/` and `/pool`. A `loop-xfs` pool is a sparse file on the container host's disk. It grows during the restore, and `df /pool` does not show that. So it always counts as sharing Docker's disk. A `plain` pool counts as sharing it when total and available bytes of `/` and `/pool` are equal, as measured with a pool in a Docker volume.

| Pool | Size from D2 | Engine's disk is used when `df /` shows at least |
|---|---|---|
| Shares Docker's disk | known | backup + restored files + 1 GiB |
| Shares Docker's disk | not known | never |
| Separate disk (`plain`) | known or not | backup + 1 GiB |

Otherwise the copy goes to the pool. The 1 GiB keeps Docker's disk from filling to the last block.

Without a size, a shared disk could fill during the restore in a build that today stops with `pool_full`. Staging in the pool is what happens today, so it is never worse. This includes `--backup-set 2` on a managed pool.

If Docker's data is on another disk than the `loop-xfs` file, the rule asks for more than needed. Then the build stages in the pool, as today. If other writes make the two `df` results of a shared `plain` pool differ, the copy may go to the engine's disk with too little room for the restore. The check after the copy then gives `pool_full`, late, as today.

**In the pool**, the copy lies in `<build folder>/staging/`, with owner, mode and token of D1. SQL Server's user cannot delete from that folder, so every place that removes a build folder first removes `staging` as root: the build's own cleanup and the removal of leftover build logins.

*Alternative:* fail when the engine's disk is too small. Rejected: machines with a small Docker root and a large pool work today.

### D4. The early check, and one copy at a time

| Where the copy goes | Free pool space must be at least |
|---|---|
| Engine's disk | restored files |
| Pool, size known | restored files + backup |
| Pool, size not known | backup; the restored files are checked after the copy |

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
| `image build` from a backup, URL or scripts | Before its space check, lists the folder as root. It skips its own id, because a session can take its own lock again. For each other file it tries the lock of that build id. If it gets the lock, the build is dead and the file is deleted. A failure is a warning |
| `status` | Lists the folder with its own root command, because the existing listing runs as SQL Server's user. If that fails, `status` fails with `operation_failed`, like the existing listing. It only tests the lock. Dead builds become mismatches of kind `staged_backup` |
| `teardown`, or a new engine container | The folder goes with the container |

A build takes its lock before it creates any file and holds it until it ends. SQL Server frees the lock when the client dies or the engine stops. File names that do not match `<12 hex>-<32 hex>.bak` are ignored.

Leftovers in the pool are in the build folder, which `status` lists already. The next build does not remove that folder, as today.

*Alternative:* clean up in `status` or `engine start`. Rejected: `status` changes nothing today, and `engine start` would need its own rules for a case the next build covers.

### D8. Root commands

A few more fixed scripts run through `ExecAsRootAsync`: create a staging folder, list the one on the engine's disk, delete one file, and delete `staging` in a build folder. Ids and tokens are checked against the pattern above before they go into a command. None of them touches `/pool/engine`, so the protection of the password file is not affected.

## Risks / Trade-offs

- **Reading a cut-off backup is not documented.** A failed read only loses the early error and, on a managed pool, the new place. A wrong size is unlikely, because it comes from the backup's own header.
- **Docker's disk needs room for the backup.** On Docker Desktop that is the VM disk. A leftover copy stays there until the next build; `status` shows its size.
- **Two restores at once can still fill the host's disk.** The lock ends with the copy, so a second build does not see how much the first restore will still write. Builds then fail with `operation_failed`. This can happen today too, but an extra copy outside the pool makes it a little more likely.
- **A copy staged in the pool is less protected.** The build folder above `staging` belongs to SQL Server's user. Even in a folder that user owns, `BACKUP` over the root-owned file and `RESTORE ... WITH REPLACE, MOVE` onto it are denied (measured on 2022 and 2025). `xp_delete_file` was not measured. Task 1.3 tests all three in both places.
- **Storage that ignores file owners** (a macOS folder shared into Docker Desktop) cannot protect a copy staged in the pool. The copy on the engine's own disk is protected.
- **An older client does not see the new folder.** Its `status` does not list leftovers there. Its builds still stage in the pool and do not take the new lock. It cannot remove a `staging` folder that a killed build left in the pool.
