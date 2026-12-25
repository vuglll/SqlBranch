# Engine password file: facts, 2026-12-24

Facts behind the change `harden-credentials-file`. No container was run for this
note. The spike below ran earlier the same day.

## Spike: what a build script can overwrite

SQL Server 2022 (RTM-CU28) 16.0.4325.4, `mcr.microsoft.com/mssql/server:2022-latest`,
amd64 image on an arm64 Mac. The pool was a folder inside the container, not a
mounted pool. `owner_l` owned database `a`, like a build script's login.
`ddl_l` had only `db_ddladmin`, `db_datareader`, `db_datawriter`, `EXECUTE` and a
few view rights.

| File | Owner and mode | Before | `BACKUP` by `owner_l` | After |
|---|---|---|---|---|
| `engine/credentials.json` | 10001, 0600 | 20 bytes | allowed | 2936832 bytes |
| `engine/rootfile.json` | root, 0600 | 9 bytes | denied | 9 bytes |
| `images/shop/data/data.mdf` | 10001, 0440 | 10 bytes | denied | 10 bytes |
| `images/shop/manifest.json` | 10001, default mode | 8 bytes | allowed | 2936832 bytes |
| `branches/b/branch.json` | 10001, default mode | 8 bytes | allowed | 2936832 bytes |
| `engine/new.bak` | did not exist | none | allowed | created |

Output (shortened):

```text
ALLOWED [owner_l] BACKUP over engine/credentials.json
denied  [owner_l] BACKUP over engine/rootfile.json :: Msg 3201 ... Operating system error 5(Access is denied.)
ALLOWED [owner_l] ADD FILE outside
denied  [owner_l] read file via OPENROWSET :: Msg 4834 ... You do not have permission to use the bulk load statement.
denied  [owner_l] xp_cmdshell :: The EXECUTE permission was denied on the object 'xp_cmdshell' ...
ALLOWED [owner_l] RESTORE another branch's backup over own, MOVE outside
denied  [ddl_l] BACKUP over engine/credentials.json :: Msg 262 ... BACKUP DATABASE permission denied in database 'c'.
denied  [ddl_l] create user without login / role :: Msg 15247 ... User does not have permission to perform this action.
denied  [ddl_l] alter database scoped config :: Msg 15247 ...
```

What it shows: a script can destroy the password file. It does not show that a
script can read the password: the one read that was tried (`OPENROWSET`) was
denied. The `manifest.json` row does not match a real pool, where sealed
manifests are read-only (0444). The last two lines are why the build login keeps
its rights: normal scripts would break without them.

## Sources, checked 2026-12-24

| Fact | Source |
|---|---|
| In a folder with the sticky bit, only the file's owner, the folder's owner or a privileged process can rename or delete a file | [inode(7)](https://man7.org/linux/man-pages/man7/inode.7.html) |
| `fs.protected_regular`: with value 1, opening an existing regular file of another user with `O_CREAT` is refused in a world-writable sticky folder, unless the folder's owner owns the file. Value 2 extends this to group-writable sticky folders | [Linux kernel documentation](https://docs.kernel.org/admin-guide/sysctl/fs.html) |
| `BACKUP DATABASE` is allowed for `sysadmin`, `db_owner` and `db_backupoperator`. The account SQL Server runs as needs access to the file and folder, and a problem may show only when the file is opened | [BACKUP (Transact-SQL)](https://learn.microsoft.com/en-us/sql/t-sql/statements/backup-transact-sql) |
| SQL Server 2019 and later containers start as a non-root user. The documentation uses UID 10001, and describes both group 0 and custom groups | [Secure SQL Server Linux containers](https://learn.microsoft.com/en-us/sql/linux/containers/security) |
| `docker exec --user` takes a name or UID, with an optional group | [docker container exec](https://docs.docker.com/reference/cli/docker/container/exec/) |

Measured in this project: on native Linux the exec user is
`uid=10001(mssql) gid=10001(mssql) groups=10001(mssql)`, so it is **not** in
group 0 ([run of 2026-11-20](2026-11-20-x86-64-release-gate-run.md)).

## Read in the source

| Fact | Where |
|---|---|
| A re-read of the password file is `docker inspect` plus `docker exec` as the engine's user | `EngineCredentials.ReadThroughEngineAsync`, `DockerRuntime.ExecAsync` |
| `image list` reads the format with `grep` as the engine's user, and treats an unreadable file as format 1 | `ImageCatalog.ImageListingScript`, `FormatOf` |
| The upgrade's cleanup runs as the engine's user with `set -e` and includes `credentials.json.new`. A resumed upgrade skips the first write | `UpgradeTemporaryFiles.CleanupScript`, `PoolUpgrader.UpgradeAsync` |
| An error while a managed pool is prepared becomes a fallback to copy mode under `auto` | `PoolProvisioner.CreateManagedAsync` |
| On a first `init`, `operation_failed` is reported as `init_failed` | `EngineInitializer.Describe` |
| 0.2.2 reads the password file as root in a work container | tag v0.2.2, `EngineCredentials.ReadAsync` |
| 0.2.2 `init` runs `chown -R 10001:0 /pool` when the engine container is missing, before it reads the password file | tag v0.2.2, `EngineInitializer.FirstInitAsync`, `DirectoryPool.InitializeAsync` |
| 0.2.2 writes `branch.json` in place, as the engine's user. On a read-only record `branch reset` would replace the database, then exit 1, and again on every retry | tag v0.2.2, `BranchEngine.WriteRecordAsync`, `BranchResetter` |

## Not verified

| Question | Settled by |
|---|---|
| Do SQL Server 2022 and 2025 start and restart when root owns their home folder? | Task 1.1, check 1 |
| Does a `BACKUP` over the protected file fail through both mounts, on both pool types? | Task 1.1, check 2 |
| Does the released 0.2.2 tool work on a protected format-1 pool? | Task 1.1, check 4 |
| Does a shared macOS folder on Docker Desktop enforce file ownership? No current Docker documentation was found for this | Task 5.2 |

## Docker check of the layout (task 1.1, run 2026-12-24)

Docker Desktop on Apple Silicon, images emulated. Layout D1 set by hand as root.
`fs.protected_regular` is 0 on this host. In both images the exec user is
`uid=10001(mssql) gid=10001(mssql) groups=10001(mssql)` and `id -g mssql` prints 10001.
Pools were made and used by the released 0.2.2 tool: `loop-xfs` (XFS), and `plain` on the
VM's own disk (ext4).

| Check | loop-xfs | plain |
|---|---|---|
| 1. Engine restarts with the layout (2022, 16.0.4325.4) | pass | pass |
| 2. A build script's `BACKUP DATABASE` over the file, through `/pool/engine` and through `/var/opt/mssql` | refused, `Operating system error 5(Access is denied.)`; SHA-256 unchanged | same |
| 3. The engine's user cannot delete, rename or append to the file, or rename `/pool/engine`; it can create a folder in `/pool` and a file in `/pool/engine` | pass | pass |
| 4. 0.2.2 `branch create`, `branch reset`, `init` | exit 0; layout and hash unchanged | same |

First start on an empty engine folder of a Docker volume (ext4), then login, stop,
start, login: the sequence passed for `2022-latest` (16.0.4325.4) and `2025-latest`
(17.0.5065.9). **It did not test the layout** (corrected 2026-12-25): Docker
replaced the mode of the empty folder with the image's `770` on that first mount, so
the engine ran without mode `1775` and the sticky bit. See "Empty folder of a Docker
volume" below. Not run then: a first start on XFS with this layout, and 2025 on a
real pool.

**Control.** With 0.2.2's own owners and modes, the same build script succeeded (exit 0),
the file's hash changed, and every later command failed with "The engine credentials file
in ... is not valid" (exit 1), on both pools. So the weakness is confirmed with the
released tool, not only at file level.

## Folder shared from macOS (observed 2026-12-25, input for task 5.2)

Seen while running the integration tests of task group 2: Docker Desktop on Apple
Silicon, engine image `2022-latest`, a `plain` pool in a folder under the macOS
temporary directory, shared into the Docker VM.

| Action as SQL Server's user (10001) | Result |
|---|---|
| Read `engine/credentials.json`, which `stat` showed as `600`, user 0 | allowed |
| `rm -f` of a file of user 0, mode 600, in `engine/` set to `root:10001` mode 1775 | allowed, the file was gone |

`chown` and `chmod` succeed there and `stat` reports the new owner, but access is
not enforced. So the layout of design D1 does not protect the file on such a pool,
and the check of D4 has to say so. Not measured: the append test of D4 itself
(task 3.4 covers it) and any Windows shared folder. On the same host, a Docker
volume (ext4) and the managed XFS pool did enforce ownership.

## Empty folder of a Docker volume at the engine's mount point (measured 2026-12-25)

Docker Desktop on Apple Silicon, engine image `2022-latest`, whose
`/var/opt/mssql` is empty, mode `770`, user 0, group 10001. A volume held
`engine/` set to `1775 root:10001`, then a container mounted it with
`volume-subpath=engine` at `/var/opt/mssql`.

| Folder in the volume | Mount option | Mode afterwards |
|---|---|---|
| empty | none | `770`, the image folder's mode: the sticky bit is gone |
| empty | `volume-nocopy` | `1775`, unchanged |
| holds one file | none | `1775`, unchanged |

So the engine mount of a volume pool uses `volume-nocopy`. Without it a first
`init` of such a pool ends with a folder that lets SQL Server's user delete the
password file. A bind mount (managed pool, plain folder on Linux) copies nothing.

## First `init` with 2025 on a volume pool (checked 2026-12-25)

SQL Server `2025-latest` (17.0.5065.9) on Docker Desktop on Apple Silicon, a Docker
volume pool, the layout set by `init` itself with the `volume-nocopy` mount.
`/pool` and `/pool/engine` ended as `1775 root:10001` and the file as `600 root`.
As SQL Server's user (`uid=10001 gid=10001`), `rm` of the file through both mounts,
an append to it and `mv` of `/pool/engine` were all refused.


## Docker Desktop for macOS shows the warning (local part of task 5.2, 2026-12-25)

`init` with a `plain` pool in a folder shared from macOS exits 0 and prints the
warning of design D4, on the first and on a repeated `init`
(`Init_on_a_folder_shared_into_Docker_Desktop_warns_and_succeeds`).

## Full suite on native Linux (task 5.2, 2026-12-25)

GitHub-hosted `ubuntu-latest`, commit b2771df,
[run 51736851817](https://github.com/vuglll/SqlBranch/actions/runs/51736851817), 219 tests:

| Pool | Passed | Failed | Skipped |
|---|---|---|---|
| `loop-xfs` | 207 | 0 | 12 |
| `plain` | 180 | 0 | 39 |

Skipped on both: 4 tests that need a cloud account, 5 that need
`SQLBRANCH_IT_POOL_FORMAT=2`, and 1 that needs a folder shared into Docker
Desktop. `loop-xfs` also skips 1 test of Docker Desktop's disk and 1 thin-mode
test on its copy pool; `plain` skips 16 tests of the managed pool and 13 of thin
mode.
