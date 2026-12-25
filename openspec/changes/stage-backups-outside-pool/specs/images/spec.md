## MODIFIED Requirements

### Requirement: Build checks space before staging
Before copying a local backup, `image build` SHALL stage it on the engine container's own disk when that disk has free space of at least the backup size plus 1 GiB, and otherwise in the pool. When it must use the pool and free pool space is below the backup size, it MUST exit with code 1 and `error.code` "pool_full" before copying.

#### Scenario: Backup and restored files do not fit together
- **WHEN** the clone mode is `thin`, `shop.bak` is 15 GiB, its restored files total 50 GiB, free pool space is 54 GiB, and the engine's own disk has 100 GiB free
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 0

#### Scenario: Engine disk too small
- **WHEN** the clone mode is `thin` or `copy`, `shop.bak` is 15 GiB, its restored files total 50 GiB, the engine's own disk has 10 GiB free, and free pool space is 100 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 0 and the backup was staged in the pool

#### Scenario: Not enough space to stage
- **WHEN** the clone mode is `thin` or `copy`, `shop.bak` is 20 GiB, the engine's own disk has 5 GiB free, and free pool space is 10 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and names 20 GiB needed and 10 GiB available
- **AND** the backup was not copied and the pool is unchanged

#### Scenario: Engine created by an older release
- **WHEN** the engine container was created by SqlBranch 0.2.2, `sqlbranch init` was not run again, and the user runs `sqlbranch image build shop --from-bak shop.bak`
- **THEN** the command exits with code 0 and the backup was staged on the engine's own disk

### Requirement: Build checks space before restoring
Before restoring, `image build` SHALL check that free pool space is at least the restored files' total size, and MUST exit with code 1 and `error.code` "pool_full" when it is not, deleting the staged backup. For a local backup with set 1 it SHALL make this check before the full copy, adding the backup size when the copy uses the same disk as the pool. When the size cannot be read that early, the build SHALL go on and check after the copy.

#### Scenario: Not enough space to restore
- **WHEN** the clone mode is `thin`, `shop.bak` is 20 GiB, its restored files total 50 GiB, free pool space is 40 GiB, and the engine's own disk is a separate disk with 100 GiB free
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and names 50 GiB needed and 40 GiB available
- **AND** the full backup was not copied, and neither the pool nor the engine's own disk holds a part of `shop.bak`

#### Scenario: Pool and engine share one disk
- **WHEN** the clone mode is `copy`, the pool and the engine's own disk are one disk with 60 GiB free, `shop.bak` is 20 GiB, and its restored files total 50 GiB (tested with a fake runtime)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1 before the full copy, `error.code` is "pool_full", and names 70 GiB needed and 60 GiB available

#### Scenario: Size cannot be read early
- **WHEN** the clone mode is `thin` or `copy`, reading the start of `shop.bak` fails, its restored files total 50 GiB, and free pool space is 40 GiB (tested with a fake connector)
- **THEN** `sqlbranch image build shop --from-bak shop.bak` copies the backup, then exits with code 1, `error.code` is "pool_full", and names 50 GiB needed and 40 GiB available
- **AND** no copy of `shop.bak` is left

#### Scenario: Backup in the import folder
- **WHEN** the clone mode is `copy`, `shop.bak` is under the pool's import folder, its restored files total 50 GiB, and free pool space is 40 GiB
- **THEN** `sqlbranch image build shop --from-bak <pool>/import/shop.bak` exits with code 1 and `error.code` "pool_full" before it hashes the file, and the file is unchanged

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

### Requirement: Pool full names a pool size that fits
When a build from a backup file or URL fails with "pool_full" on a managed pool because the restored files do not fit, the message SHALL name a `poolSize` that fits what the pool holds now plus the space needed, with 10 percent added and rounded up to the next 10 GB. It SHALL say that the change needs `sqlbranch teardown --force` and `sqlbranch init`, which remove every image and branch. On other pools the message MUST NOT name `poolSize`.

#### Scenario: Managed pool
- **WHEN** the clone mode is `thin`, the backend is `loop-xfs`, the pool has 1.5 GiB used and 54 GiB free, and the restored files of `shop.bak` total 80 GiB
- **THEN** `sqlbranch image build shop --from-bak shop.bak` exits with code 1, `error.code` is "pool_full", and the message names 80 GiB needed, 54 GiB available, `poolSize` and `100GB`
- **AND** it names `sqlbranch teardown --force` and says that images and branches are removed

#### Scenario: Plain pool
- **WHEN** the clone mode is `copy`, the backend is `plain`, and the restored files do not fit
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message does not contain `poolSize`

### Requirement: Staged backups are protected from build scripts
SQL in a build script MUST NOT be able to overwrite, replace or delete another build's staged backup on storage that enforces file ownership. SqlBranch SHALL give each staged backup a path that a build script cannot list or derive from the build's name, because the owner of a database may restore it from any backup file whose path it knows.

#### Scenario: Script writes over another build's backup
- **WHEN** the clone mode is `thin` or `copy`, build A has staged its backup, and a script of build B runs `BACKUP DATABASE` of its own database to the exact path of A's copy (the test passes the path in)
- **THEN** build B exits with code 1 and `error.code` is "script_failed"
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
