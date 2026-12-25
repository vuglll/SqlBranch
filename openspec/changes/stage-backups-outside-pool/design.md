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

### D2. Choose the place before the copy

The engine's disk is used when `df /` in the container shows at least the backup size plus 1 GiB. The 1 GiB keeps Docker's disk from filling to the last block. Otherwise the copy goes to the pool, in the build folder as today, but with the owner, mode and token of D1.

*Alternative:* fail when the engine's disk is too small. Rejected: machines with a small Docker root and a large pool work today.

### D3. Read the size from the first 1 MiB

The client writes the first 1 MiB of the backup to `<build folder>/head-<token>.bak` in the pool, through the existing streaming `docker exec`. `BackupInspector.InspectAsync` runs on it, and the file is deleted. The engine answered correctly from 64 KiB in every test; 1 MiB leaves a margin.

- If the read works, its sizes are used for the early space check and nothing else.
- If it fails for any reason, the build goes on. The full inspection after the copy gives the errors a user sees, as today.
- With `--backup-set` above 1 the step is skipped, because later sets are not at the start.
- A backup in the import folder is inspected in place, before it is hashed.

The check after the copy stays, because free space can change during the copy.

*Alternatives:* parse the backup format in the client (rejected: only the engine reads backups), or keep only the late check (rejected: that is half of the problem).

### D4. What the early check compares

| Where the copy goes | Free pool space must be at least |
|---|---|
| Engine's disk, separate from the pool | restored files |
| Engine's disk, same disk as the pool | restored files + backup |
| Pool | restored files + backup |

One `df` call reads `/` and `/pool`. They count as the same disk when both total and available bytes are equal, as measured with a pool in a Docker volume. If other writes make the numbers differ, the build only loses the early error; the check after the copy still works.

A `loop-xfs` pool file is on Docker's host disk but looks like a separate disk. If that disk fills during the restore, the build fails with `operation_failed`, as today.

### D5. The `pool_full` message

For the restored files, on a managed pool:

```text
The pool is too full for the restored database files: it needs 80 GiB and 54 GiB is available. A pool with poolSize 100GB would fit them. The size is fixed when the pool is created: set poolSize, then run 'sqlbranch teardown --force' and 'sqlbranch init'. This removes every image and branch.
```

Suggested size = (pool used + space needed) × 1.1, rounded up to the next 10 GB. "Used" is total minus available from `df`, so it includes XFS's own data and existing images. When the copy had to go to the pool, the message also names the free space on the engine's disk, because freeing Docker space is then a second way out. Other backends get the sizes without `poolSize`.

### D6. Delete the copy right after the restore

`msdb.dbo.backupmediafamily` shows the path of a restored backup to every login once the restore ends. So the copy is deleted as the next step, before this build's scripts run. The separate delete before publishing a replacement goes away. Cleanup after a failure or cancel deletes the copy too, as root.

A gap of moments remains between the end of the restore and the delete, in which another build's script could read the path and open the file. It is accepted.

*Alternative:* keep the copy until the end of the build, as today. Rejected: it holds disk space and leaves the path known for as long as the scripts run.

### D7. Leftovers

| Who | What it does |
|---|---|
| `image build` from a backup, URL or scripts | Before its space check, lists the folder as root. For each file it tries the lock of that build id. If it gets the lock, the build is dead and the file is deleted. A failure is a warning |
| `status` | Lists the folder the same way and only tests the lock. Dead builds become mismatches of kind `staged_backup` |
| `teardown`, or a new engine container | The folder goes with the container |

A build takes its lock before it creates any file and holds it until it ends. SQL Server frees the lock when the client dies or the engine stops. File names that do not match `<12 hex>-<32 hex>.bak` are ignored.

Leftovers in the pool are in the build folder, which `status` lists already.

*Alternative:* clean up in `status` or `engine start`. Rejected: `status` changes nothing today, and `engine start` would need its own rules for a case the next build covers.

### D8. Root commands

Three more fixed scripts run through `ExecAsRootAsync`: create the folder, list it, and delete one file. Ids and tokens are checked against the pattern above before they go into a command. None of them touches `/pool/engine`, so the protection of the password file is not affected.

## Risks / Trade-offs

- **Reading a cut-off backup is not documented.** A failed read only loses the early error. A wrong size is unlikely, because it comes from the backup's own header.
- **Docker's disk needs room for the backup.** On Docker Desktop that is the VM disk. A leftover copy stays there until the next build; `status` shows its size.
- **A copy staged in the pool is less protected.** Its folder belongs to SQL Server's user. Still, `BACKUP` over the root-owned file and `RESTORE ... WITH REPLACE, MOVE` onto it are both denied (measured on 2022 and 2025). Task 1.3 keeps this under test.
- **Storage that ignores file owners** (a macOS folder shared into Docker Desktop) cannot protect a copy staged in the pool. The copy on the engine's own disk is protected.
- **An older client does not see the new folder.** Its `status` does not list leftovers there, and its builds still stage in the pool.
