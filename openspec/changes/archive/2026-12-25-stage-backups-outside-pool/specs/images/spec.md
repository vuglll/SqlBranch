## MODIFIED Requirements

### Requirement: Build checks space before staging
Before copying a local backup, `image build` SHALL choose the engine container's own disk when it has free space for the backup plus 1 GiB, and also for the restored files when the pool is managed or on that same disk, and the staging folder can be created there. Otherwise, or when such a pool's restored size is not known yet, it SHALL stage in the pool, and MUST exit with code 1 and `error.code` "pool_full" before copying when the pool is too small.

#### Scenario: Backup and restored files do not fit together
- **WHEN** the clone mode is `thin`, `shop.bak` is 15 GiB, its restored files total 50 GiB, free pool space is 54 GiB, and the engine's own disk has 100 GiB free
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 0

#### Scenario: Host disk too small for the copy and the growing pool
- **WHEN** the clone mode is `thin`, the backend is `loop-xfs` with a 60 GB pool that has 54 GiB free, the engine's own disk has 62 GiB free, `shop.bak` is 15 GiB, and its restored files total 50 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and names 65 GiB needed and 54 GiB available
- **AND** the backup was not copied

#### Scenario: Engine disk too small
- **WHEN** the clone mode is `thin` or `copy`, `shop.bak` is 15 GiB, its restored files total 50 GiB, the engine's own disk has 10 GiB free, and free pool space is 100 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 0 and the backup was staged in the pool

#### Scenario: Not enough space to stage
- **WHEN** the clone mode is `thin` or `copy`, `shop.bak` is 20 GiB, its restored size cannot be read before the copy, the engine's own disk has 5 GiB free, and free pool space is 10 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and names 20 GiB needed and 10 GiB available
- **AND** the backup was not copied and the pool is unchanged

#### Scenario: Engine created by an older release
- **WHEN** the engine container was created by SqlBranch 0.2.2, `sqlbranch init` was not run again, the engine's own disk has enough free space, and the user runs `sqlbranch image build shop --from-bak shop.bak`
- **THEN** the command exits with code 0 and the backup was staged on the engine's own disk

### Requirement: Build checks space before restoring
Before restoring, `image build` SHALL check that free pool space is at least the restored files' total size, and MUST exit with code 1 and `error.code` "pool_full" when it is not, deleting the staged backup. For a local backup that it copies, it SHALL also make this check before the copy when it can read the size from the start of the backup (exceptions below), adding the backup size when the copy goes into the pool. When it cannot, the build SHALL go on and check after the copy.

#### Scenario: Not enough space to restore
- **WHEN** the clone mode is `thin`, `shop.bak` is 20 GiB, its restored files total 50 GiB, free pool space is 40 GiB, and the engine's own disk has 100 GiB free
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and names 50 GiB needed and 40 GiB available
- **AND** the full backup was not copied, and neither the pool nor the engine's own disk holds a part of `shop.bak`

#### Scenario: Pool and engine share one disk
- **WHEN** the clone mode is `copy`, the pool and the engine's own disk are one disk with 60 GiB free, `shop.bak` is 20 GiB, and its restored files total 50 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1 before the full copy, `error.code` is "pool_full", and names 70 GiB needed and 60 GiB available

#### Scenario: Size cannot be read early
- **WHEN** the clone mode is `thin`, the backend is `loop-xfs`, reading the start of `shop.bak` fails, `shop.bak` is 20 GiB, its restored files total 50 GiB, free pool space is 40 GiB, and the engine's own disk has 100 GiB free (tested with a fake connector)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` copies the backup into the pool, then exits with code 1, `error.code` is "pool_full", and names 50 GiB needed and 20 GiB available
- **AND** no copy of `shop.bak` is left
- **AND** the message does not say that the backup was not checked yet

### Requirement: Staged backups are removed
SqlBranch SHALL delete the copy of the backup it staged as soon as the restore ends, before any post-script runs, and also when the build fails or is cancelled. A backup the user placed under the pool's import folder SHALL be kept.

#### Scenario: Staged copy after a build
- **WHEN** the clone mode is `thin` or `copy` and the user runs `sqlbranch image build shop --from-bak shop.bak` from a file outside the pool
- **THEN** the command exits with code 0
- **AND** neither the pool nor the engine's own disk holds a copy of `shop.bak`

#### Scenario: Staged copy during a post-script
- **WHEN** the clone mode is `thin` or `copy` and `sqlbranch image build shop --from-bak shop.bak --post-script mask.sql` is running `mask.sql`
- **THEN** neither the pool nor the engine's own disk holds a copy of `shop.bak`

### Requirement: Space checks on refresh
A replacement SHALL use first-build space checks, counting retained versions as used. A failed pool-space check MUST exit 1 `pool_full` with available and known required bytes. Outer-disk exhaustion during loop-xfs restore MUST exit 1 `operation_failed` with the engine write error. Post-script growth that fills the pool MUST exit 1 `script_failed`. Each failure MUST remove staged files and preserve retained versions and the current ID. No command SHALL prune to make room.

#### Scenario: Too little space for the restore
- **WHEN** the clone mode is `thin`, the pool uses format 2, shop exists, the pool has 40 GiB free, the engine's own disk is a separate disk with 100 GiB free, and `sqlbranch image build shop --from-bak shop.bak --replace` is given a 20 GiB local backup whose database needs 50 GiB
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message names 50 GiB needed and 40 GiB available
- **AND** no copy of the backup is left and `sqlbranch image list --versions` lists only the previous version

#### Scenario: Outer disk fills during restore
- **WHEN** shop has two retained versions on a format-2 loop-xfs pool, the pool-space check passes, and the backing disk fills during restore by `sqlbranch image build shop --from-bak next.bak --replace --format json`
- **THEN** the build exits 1 with `error.code` "operation_failed" and the engine's write error
- **AND** after backing space is freed, both versions have their original checksums, the same version is current, a branch of shop reads its rows and `sqlbranch status` exits 0

## ADDED Requirements

### Requirement: Refusals before the copy do not promise a build
A "pool_full" refusal before the copy SHALL say, before any advice, that the backup was not checked yet and that only a full backup from the same or an older SQL Server version can be restored. It MUST NOT refuse for the restored files when the start of the backup shows a striped or log backup, or FILESTREAM or memory-optimized data; the build SHALL then go on and fail as it would without the early size.

#### Scenario: Differential or newer backup with little space
- **WHEN** the clone mode is `thin`, `shop.bak` is a differential backup, or a full backup of a newer SQL Server than the engine, its file list totals 144 MiB, and free pool space is 120 MiB
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and the message says that the backup itself was not checked yet and that SqlBranch can only restore a full backup from the same or an older SQL Server version
- **AND** the backup was not copied

#### Scenario: Striped or log backup with little space
- **WHEN** the clone mode is `thin`, `shop.bak` is one file of a striped backup or a log backup of 21 MiB, its file list totals 144 MiB, and free pool space is 120 MiB
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1 and `error.code` is "unsupported_backup_type"

#### Scenario: Memory-optimized backup with little space
- **WHEN** the clone mode is `thin`, `shop.bak` is a full backup of 6 MiB with a FILESTREAM or memory-optimized filegroup, its file list totals 208 MiB, and free pool space is 120 MiB
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1 and `error.code` is "unsupported_feature"

### Requirement: Builds copy one backup at a time
From the check of free space until its copy ends, an `image build` that copies a local backup SHALL keep other builds from doing the same. A second build SHALL wait, print one progress line on standard error, and then check free space itself. A wait that is cancelled MUST leave nothing behind.

#### Scenario: Two builds at once
- **WHEN** the clone mode is `copy`, the pool is on a separate disk with 200 GiB free, the engine's own disk has 25 GiB free, and two builds with different names each copy a 15 GiB backup whose restored files total 50 GiB at the same moment (tested with a fake runtime and connector)
- **THEN** both exit with code 0, one of them printed "Waiting for another build that is copying its backup" on standard error, and the copies did not overlap
- **AND** the second build read the free space after the first copy had ended, and staged its backup in the pool while the first copy was still on the engine's disk

#### Scenario: Cancelled while waiting
- **WHEN** a build waits for another build's copy and the user presses Ctrl+C
- **THEN** the command stops, no part of its backup and no build folder is left, and the other build exits with code 0

### Requirement: Pool full names a pool size that fits
When a backup build fails with "pool_full" on a managed pool because the restored files do not fit, the message SHALL name a `poolSize` that fits what the pool holds now plus the space needed, with 10 percent added and rounded up to the next 10 GB. It SHALL say that this needs `sqlbranch teardown --force` and `sqlbranch init`, removes every image and branch, and needs that much free space on the container host. On other pools the message MUST NOT name `poolSize`.

#### Scenario: Managed pool
- **WHEN** the clone mode is `thin`, the backend is `loop-xfs`, the pool has 1.5 GiB used and 54 GiB free, and the restored files of `shop.bak` total 80 GiB
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and the message names 80 GiB needed, 54 GiB available, `poolSize` and `100GB`
- **AND** it names `sqlbranch teardown --force`, says that images and branches are removed, and says that the container host needs 100GB of free space

#### Scenario: Plain pool
- **WHEN** the clone mode is `copy`, the backend is `plain`, and the restored files do not fit
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message does not contain `poolSize`

### Requirement: Staged backups are protected from build scripts
SQL in a build script MUST NOT be able to overwrite or replace another build's staged backup on storage that enforces file ownership, nor delete one on the engine container's own disk. SqlBranch SHALL give each staged backup a path that a build script cannot list or derive from the build's name, because the owner of a database may restore it from any backup file whose path it knows.

#### Scenario: Script writes over another build's backup
- **WHEN** the clone mode is `thin` or `copy`, build A has staged its backup, and a script of build B runs `BACKUP DATABASE` of its own database to the exact path of A's copy (the test passes the path in)
- **THEN** build B exits with code 1 and `error.code` is "script_failed"
- **AND** the same is true when the script restores its own database `WITH REPLACE` and moves a file onto that path
- **AND** the SHA-256 of A's copy is unchanged and build A exits with code 0

#### Scenario: Script looks for another build's backup
- **WHEN** the clone mode is `thin` or `copy`, build A is restoring its staged backup, and a script of build B lists the staging folder with `xp_dirtree` and reads `msdb.dbo.backupmediafamily`
- **THEN** neither result contains the path of A's copy

### Requirement: Leftover staged backups are removed
Each `image build` from a backup or from scripts SHALL first remove every staged backup on the engine's own disk whose build is not running, before it checks free space. It MUST NOT touch the copy of a running build. If a removal fails, the build SHALL warn on standard error and continue.

#### Scenario: Copy left by a killed build
- **WHEN** the client running `sqlbranch image build shop --from-bak shop.bak` was killed during the copy, and the user runs `sqlbranch image build crm --from-bak crm.bak`
- **THEN** the command exits with code 0 and no part of `shop.bak` is left on the engine's own disk

#### Scenario: Copy left before an engine restart
- **WHEN** a build was killed during the copy, the engine was stopped and started, and the user runs `sqlbranch image build shopdev --from-scripts db`
- **THEN** the command exits with code 0 and no part of the killed build's copy is left

#### Scenario: Another build is copying
- **WHEN** a build in another process is copying its backup and the user runs `sqlbranch image build crm --from-bak crm.bak`
- **THEN** both builds exit with code 0

#### Scenario: Removal fails
- **WHEN** a killed build left a copy and deleting it fails (tested with a fake runtime), and the user runs `sqlbranch image build crm --from-bak crm.bak`
- **THEN** the command exits with code 0 and warns on standard error naming the killed build's id

### Requirement: A cancelled build says what it left
When Ctrl+C ends an `image build` from a backup before a version is published, the command SHALL report a cancel, also when a step failed because of the cancel, and MUST exit with code 1. When its cleanup cannot remove something it made, the message MUST name it and MUST NOT say that what the build created was removed.

#### Scenario: Cancelled during the restore
- **WHEN** the clone mode is `thin` or `copy` and the user presses Ctrl+C while `sqlbranch image build shop --from-bak shop.bak` restores
- **THEN** the command exits with code 1, the message says that the build was cancelled and what it created was removed, and no staged backup, temporary database or build folder is left

#### Scenario: Cancelled with a failed removal
- **WHEN** the user presses Ctrl+C during a build and the staged backup cannot be deleted (tested with a fake runtime)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", and the message says that the build was cancelled and that the staged backup of the build is left
- **AND** the message does not say that what the build created was removed
