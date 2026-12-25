# Where a build can stage a backup: facts, 2026-12-25

Facts behind the change `stage-backups-outside-pool`. All sources were read and
all runs were made on 2026-12-25.

**Test setup.** Docker Desktop on an Apple Silicon Mac: Engine 29.10.2, containerd
image store (`overlayfs`), 8 GB, amd64 images. Throwaway containers labeled
`io.sqlbranch.managed=true`, one at a time, removed afterwards:

- SQL Server 2022 CU28 (16.0.4325.4), `2022-latest`
- SQL Server 2025 CU11 (17.0.5065.9), `2025-latest`

The containers of these first measurements had no pool mount. Later runs on native
Linux and with both pool types are under "Integration checks". Not run: Colima,
other SQL Server versions, encrypted or TDE backups.

## The path in the draft is still in the pool

`EngineInitializer.EngineSpec` mounts the pool's `engine` folder at
`/var/opt/mssql`. So `/var/opt/mssql/staging` is `/pool/engine/staging`.
The engine has only two mounts, `/pool` and `/var/opt/mssql`. Any other path is
in the container's writable layer.

A new mount would need a new container: the options of
[`docker container update`](https://docs.docker.com/reference/cli/docker/container/update/)
do not include mounts. A folder in the writable layer needs no mount, so it works in
engines that already exist.

## Where the writable layer is

| Host | Place | Source |
|---|---|---|
| Linux, `overlay2` (upgraded installs) | `/var/lib/docker` | [daemon docs](https://docs.docker.com/engine/daemon/) |
| Linux, containerd store (default for fresh installs from 29.0) | `/var/lib/containerd`; `data-root` does not move it | [daemon docs](https://docs.docker.com/engine/daemon/), [containerd store](https://docs.docker.com/engine/storage/containerd/) |
| Docker Desktop | The Linux disk image, with a "Disk usage limit" setting | [settings](https://docs.docker.com/desktop/settings-and-maintenance/settings/) |

Either Linux folder may be on a small root partition, so the room must be measured.
`df /` inside the container does that:

| Run | Result |
|---|---|
| `df -B1` on `/` in the engine | 485473984512 total, 448136351744 available: the whole VM disk |
| `df -B1 --output=size,avail / /pool`, pool a Docker volume | Same total and same available bytes for both, also after writing 500 MB to `/`. They share one disk |

Docker says that data in the layer
[does not persist when the container is destroyed](https://docs.docker.com/engine/storage/).
It does survive `docker stop` and `docker start` (measured). So a leftover needs
someone to remove it.

A `loop-xfs` pool file is made with `truncate` (`ManagedPool.cs`), so it is sparse
and takes space from the host's disk only as it fills.

## The file list can be read from the start of the backup

`RESTORE FILELISTONLY` on a file that holds only the first bytes of a backup:

| Backup | Engine | First 64 KiB | 1 MiB |
|---|---|---|---|
| Plain, 331 MB | 2022 | All 3 files, right sizes | Same |
| Compressed, 321 MB | 2022 | Same | Same |
| Two compressed sets, 641 MB, set 1 | 2022 | Same | Same |
| Compressed, 24 MB | 2025 | Same | Same |

On 2022, 256 KiB, 4 MiB and 64 MiB gave the same file list, and `LABELONLY` worked
too. `HEADERONLY` does not work on a cut-off backup: it returns one row with
`Position` 1 and an empty type, database name and version. (The first version of this
note said that it worked.) Six measurements on 2022 (16.0.4325), a database with a
72 MiB data file and a 136 MiB log file:

| Backup | Prefix | `LABELONLY` | `HEADERONLY` | `FILELISTONLY` |
|---|---|---|---|---|
| Plain, 46264320 bytes | 64 KiB | Works | Empty type, name, version | Both files, right sizes |
| Plain | 1 MiB | Works | Same | Same |
| Plain | 16 MiB | Works | Same | Same |
| Compressed, 37031936 bytes | 64 KiB | Works | Same | Same |
| Compressed | 1 MiB | Works | Same | Same |
| Compressed | 16 MiB | Works | Same | Same |

Repeated on 2025 (17.0.5065) with a plain and a compressed backup at 64 KiB, 1 MiB
and 16 MiB: the same answers, and `FILELISTONLY` gave the same sizes as on the whole
backup.

The head also answers `FILELISTONLY` with sizes for a differential, a log and a
striped backup, and for a 2025 backup on a 2022 engine. From the head, only two of
these showed what they are: `LABELONLY` gives `FamilyCount` 2 for two stripes, and a
log backup has `BackupSizeInBytes` 0 for its data file. A `RESTORE DATABASE` from the
head fails with error 3287 for full, differential, log and newer backups alike.

`image build` on a real engine and a `loop-xfs` pool, with restored files of 144 MiB,
before this change (6953b85) and with an early refusal for every backup. "Little
space" is 120 MiB free:

| Backup | Enough space, both | Little space, before | Little space, refusing all early |
|---|---|---|---|
| Differential, 4 MiB | `unsupported_backup_type` | `unsupported_backup_type` | `pool_full` |
| Log, 1.7 MiB | `unsupported_backup_type` | `unsupported_backup_type` | `pool_full` |
| Striped, 21 MiB | `unsupported_backup_type` | `unsupported_backup_type` | `pool_full` |
| 2025 backup on 2022, 36 MiB | `version_mismatch` | `version_mismatch` | `pool_full` |

So the striped and log signs above are used to skip the early refusal. Differential
and newer backups still get `pool_full` early, with a message that says that the
backup was not checked yet.

A memory-optimized container shows in the head too, as a row of type `S` with `Size` 0
(2022, a backup of 6 MiB; its data file was 200 MiB). This Linux engine cannot make
a FILESTREAM filegroup: error 5591, "FILESTREAM feature is disabled".

A set that is smaller than the prefix is complete, and `HEADERONLY` then answers
normally.

`HEADERONLY` on a whole backup lists only the sets it can see. Set 2 is not in a
64 MiB prefix: error 4038, "Cannot find file ID 2 on device".

Microsoft documents `Size` as the
[current size in bytes](https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-filelistonly-transact-sql?view=sql-server-ver17)
of each file. It does not document reading a cut-off backup. So the result may stop a
build early, but a failed read must never fail a build.

## Reading the backup without a copy

| Way | Result |
|---|---|
| Named pipe with `FROM DISK` | Fails on 2022 and 2025: error 3201, "Operating system error 2" |
| Bind mount of the user's folder | Needs a new engine container |
| `<pool>/import/` | Works today, in place |
| `FROM URL` | Only [Azure Blob Storage or S3-compatible storage](https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-transact-sql?view=sql-server-ver17#restore-from-url) |

## What a build script can do to a staged backup

Layout: folder `/sqlbranch-staging` root:mssql 0710, file root:mssql 0640. The login
`bld` owned one database and nothing else, like a build's login. Same results on 2022
and 2025:

| Action | Result |
|---|---|
| `sa`: `FILELISTONLY`, `RESTORE DATABASE` from the file | Works |
| `bld`: `BACKUP` over the file, or to a new file in the folder | Denied, error 3201, "Operating system error 5" |
| `bld`: `xp_dirtree` on the folder and on `/` | 0 rows |
| `bld`: `xp_fileexist` on the file | 0 |
| `bld`: `RESTORE FILELISTONLY` | Denied, error 262 |
| `bld`: `OPENROWSET(BULK ...)` | Denied, error 4834 |
| `bld`: `RESTORE` its own database `WITH REPLACE` from the file | **Works** |
| `mssql` user in a shell: list the folder, delete the file, rename the folder | Denied |
| SHA-256 of the file afterwards | Unchanged |

The `RESTORE` result agrees with the
[documentation](https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-transact-sql?view=sql-server-ver17#permissions):
the owner of an existing database may restore it. File rights cannot stop this,
because SQL Server must read the file for the build that owns it. **So a script can
read another build's backup if it knows the path.** What it can find out:

- `sys.databases` shows every login the name `sqlbranch_build_<id>`. The build id is not a secret.
- `msdb.dbo.backupmediafamily` is readable by `bld` and holds the full path of a
  restored backup. The row was absent in every poll during a 3 second restore and
  present right after it.

So the file name needs a random part, and the file must go right after the restore.

A copy that has to stay in the pool lies in a folder that SQL Server's user owns. Same
test there, with the file root:mssql 0640 in a folder mssql:mssql 0755, on 2022 and 2025:

| Action by `bld` | Result |
|---|---|
| `BACKUP ... WITH FORMAT, INIT` over the file | Denied, error 3201, "Operating system error 5" |
| `RESTORE` its own database `WITH REPLACE, MOVE` a data file onto the file | Denied, errors 3634 and 3156 |
| SHA-256 of the file afterwards | Unchanged |

## A killed copy

`docker cp` of a 3 GB file, client killed after 1.2 seconds: a partial file of
305 MB stayed, owner root:root, mode 0644, and did not grow in the next 4 seconds.
It was still there after a stop and start of the container.

When only the `sqlbranch` process is killed, the `docker cp` it started survives:
on Docker Desktop a copy of 1 GiB ran on for about 6 seconds and the file was
complete. While `docker cp` writes into a container, `docker exec` in the same
container waits for it (measured with the same copy), so a copy cannot be watched
from inside.

## Integration checks

Commit cce1719, 228 tests in the full suite, SQL Server under test 2022 and 2025.

| Host | Pool | Passed | Failed | Skipped |
|---|---|---|---|---|
| Linux x86-64, [GitHub run](https://github.com/vuglll/SqlBranch/actions/runs/51776958664) | `loop-xfs` | 216 | 0 | 12 |
| Same | `plain` | 184 | 0 | 44 |
| Docker Desktop, Apple Silicon (at e74b5c2) | `loop-xfs` | 216 | 2 | 10 |
| Same | `plain` | 183 | 0 | 45 |

cce1719 differs from e74b5c2 only in one test. The two Docker Desktop failures look
for containers that must not exist and saw those of the other suite, which ran at
the same time. Run alone, both checks hold. One of the two tests then skips its last
step, because a folder shared into Docker Desktop does not enforce file ownership;
it passes in full on Linux. The skips need a cloud account, a format-2 pool, Docker
Desktop, or the pool type of the other run.

An earlier Linux run failed one test, which retagged the SQL Server 2022 image before
anything had downloaded it. The test now downloads it.

**An engine created by 0.2.2.** Init with the published 0.2.2 tool, then `image build
--from-bak` with this change (backup of 168 MB), a branch, and `status` with both
versions. All exit codes were 0, the container was not recreated, the copy went to
`/sqlbranch-staging` (710 root:mssql) and was gone afterwards.

| Host | Pool | `/` total, available | `/pool` total, available |
|---|---|---|---|
| Linux x86-64 | `loop-xfs` | 154993672192, 88344932352 | 19932889088, 19200819200 |
| Linux x86-64 | `plain` | 154993672192, 88657035264 | the same as `/` |
| Docker Desktop | `loop-xfs` | 485473984512, 447489032192 | 19932889088, 19167277056 |
| Docker Desktop | `plain`, shared folder | 485473984512, 444944842752 | 494384795648, 137889107968 |

So equal numbers do show a pool on Docker's own disk on Linux. On Docker Desktop
`df /` gives the free space of the virtual disk, here 417 GiB, while the Mac had only
131 GiB free. The space check cannot see that. The same holds for a pool file on that
disk, before and after this change.

**The 0.1 bench again.** StackOverflow2013, backup of 14846439424 bytes, 50.78 GiB of
files, default 60 GB `loop-xfs` pool, Docker Desktop on Apple Silicon, 417 GiB
available on `/` after `init`: exit code 0 after 361 seconds. The lowest free pool
space, read every 5 seconds, was 3.50 GiB. Before this change the same build ended in
`pool_full`.

**Build and unit tests** at cce1719: 0 warnings, 0 errors; Core 2104 passed and 1
skipped, Testing 15 passed.
