## ADDED Requirements

### Requirement: Snapshot a branch
`sqlbranch branch snapshot <branch> --as <image>` SHALL seal the committed data of the branch as a new image with the given name, and SHALL leave the branch online with its data. Later changes in the branch MUST NOT change the image.

#### Scenario: Save a state and branch from it
- **WHEN** the clone mode is `thin` or `copy`, branch `dev1` of image `shop` got a new table `dbo.extra` with 3 rows, and the user runs `sqlbranch branch snapshot dev1 --as shop-extra`
- **THEN** the command exits with code 0 and `sqlbranch image list` shows `shop-extra`
- **AND** after the 3 rows are deleted in `dev1`, a branch created with `sqlbranch branch create dev2 --from shop-extra` has 3 rows in `dbo.extra`, and `DBCC CHECKDB` on `dev2` reports no errors

#### Scenario: Snapshot on each pool format
- **WHEN** the clone mode is `thin` or `copy` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`, once on a pool that uses format 1 and once on one that uses format 2, publishing at 2026-12-26T10:00:00.000Z (tested with a fake clock)
- **THEN** both exit with code 0, and `image.version` is null on format 1 and "base1@20261226T100000000Z" on format 2

#### Scenario: Fixture branch
- **WHEN** the clone mode is `thin` or `copy`, `t-1a2b3c4d` is a short-lived branch made by the testing library that has expired and was not pruned, and the user runs `sqlbranch branch snapshot t-1a2b3c4d --as failed-test`
- **THEN** the command exits with code 0, and `failed-test` still exists after `sqlbranch branch prune` removed the branch

### Requirement: Create a branch from a branch
`sqlbranch branch create <name> --from-branch <branch>` SHALL create a branch that holds the committed data of the source branch, and SHALL leave the source online with its data. The two branches MUST be isolated from each other. The command MUST NOT create an image.

#### Scenario: Branch from my branch
- **WHEN** the clone mode is `thin` or `copy`, branch `dev1` of image `shop` got a new table `dbo.extra` with 3 rows, and the user runs `sqlbranch branch create dev2 --from-branch dev1 --format json`
- **THEN** the command exits with code 0, `branch.sourceBranch` is "dev1", `dev2` has 3 rows in `dbo.extra`, and `sqlbranch image list` shows the same images as before
- **AND** a row inserted into `dev2` is not in `dev1`, and `dev2` still works after `sqlbranch branch rm dev1`

#### Scenario: Space on a thin pool
- **WHEN** the clone mode is `thin`, the files of `dev1` are 1 GiB, and the user runs `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** the command exits with code 0, reports clone mode `thin`, and pool used space has grown by less than 48 MiB

#### Scenario: Time limit and labels are not inherited
- **WHEN** `dev1` was created with `--ephemeral --ttl 1h --label team=red` and the user runs `sqlbranch branch create dev2 --from-branch dev1 --label team=blue`
- **THEN** `sqlbranch branch list --format json` shows `dev2` with `ephemeral` false, `expiresAt` null and `labels` {"team": "blue"}

#### Scenario: Thin mode required
- **WHEN** `requireThin` is on, the clone mode is `copy`, and the user runs `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** the command exits with code 3, `error.code` is "thin_required", and no folder for `dev2` exists

### Requirement: Reset of a branch made from a branch
`branch reset` of a branch made with `--from-branch` SHALL return it to the image it is based on, not to the source branch, and the text output of `branch create --from-branch` SHALL say so and name that image.

#### Scenario: Reset goes back to the image
- **WHEN** the clone mode is `thin` or `copy`, `dev1` of image `shop` has a new table `dbo.extra`, `dev2` was created with `--from-branch dev1`, and the user runs `sqlbranch branch reset dev2`
- **THEN** the command exits with code 0, `dev2` holds the rows of `shop` without `dbo.extra`, and `dev1` still has `dbo.extra`

#### Scenario: Source without a usable base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, image `shop` of `dev1` was removed with `--force`, and the user runs `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** the command exits with code 0 and `dev2` holds the data of `dev1`
- **AND** `sqlbranch branch reset dev2` exits with code 1 and `error.code` "image_not_found", and `dev2` keeps its data

### Requirement: Older records keep their base when copied
When the source branch has no recorded base version, as on a pool that uses format 1, a branch made from it MUST later be bound to the same base as its source, never to an image built after the source was created.

#### Scenario: Image rebuilt before the copy
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1, `dev1` was created from `shop`, shop was then removed with `--force` and built again, `dev2` was created with `--from-branch dev1`, and the user runs `sqlbranch pool upgrade --yes --format json`
- **THEN** the command exits with code 0 and `branches.unknownBase` contains both `dev1` and `dev2`

### Requirement: The source branch stays in use
`branch snapshot` and `branch create --from-branch` MUST NOT close connections to the source branch, roll back its transactions or stop reads from it. They SHALL pause its writes only while its files are cloned. The copy SHALL hold one moment in time: every transaction committed before the pause and nothing of the others.

#### Scenario: Snapshot under load
- **WHEN** the clone mode is `thin` or `copy`, 8 connections each insert the same id into `dbo.pair1` and `dbo.pair2` of `dev1` in one transaction in a loop, with no command timeout, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0 and all 8 connections go on without an error
- **AND** a branch created from `base1` has the same ids in `dbo.pair1` and `dbo.pair2`, and `DBCC CHECKDB` on it reports no errors

#### Scenario: Open transaction
- **WHEN** the clone mode is `thin` or `copy`, a client inserted row 7 into `dbo.t` of `dev1` and has not committed, and the user runs `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** the command exits with code 0 and `dev2` does not have row 7
- **AND** the client can then commit, and `dev1` has row 7

### Requirement: Copy mode says that writes wait
When the files of the source branch are copied in full, `branch snapshot` and `branch create --from-branch` SHALL say on standard error, before the pause, that writes to that branch wait until the copy ends.

#### Scenario: Notice in copy mode
- **WHEN** the clone mode is `copy` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`
- **THEN** standard error names `dev1` and says that its writes wait, and standard output is one JSON document
- **AND** in clone mode `thin` standard error has no such notice

### Requirement: A failed copy leaves the source branch working
Whatever step of `branch snapshot` or `branch create --from-branch` fails or is cancelled, writes to the source branch SHALL resume, it SHALL keep every committed row, and the command SHALL remove what it created and exit with code 1. No image or branch with the new name may be left.

#### Scenario: Pool fills up during the copy
- **WHEN** the clone mode is `copy` and the pool runs out of space while the files of `dev1` are copied for `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `dev1` is online with all its rows, `sqlbranch image list` does not show `base1`, and `sqlbranch status` reports no mismatches

#### Scenario: Cancelled with Ctrl+C
- **WHEN** the clone mode is `copy` and the user presses Ctrl+C while files are copied, once for `sqlbranch branch snapshot dev1 --as base1` and once for `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** each exits with code 1, a row can be inserted into `dev1`, neither `base1` nor `dev2` exists, and `sqlbranch status` reports no mismatches

#### Scenario: Pause ended by another session
- **WHEN** the clone mode is `thin` or `copy` and another session ends the pause of `dev1` before its files are cloned (tested with a fault injected after the pause)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the message says to run it again, and no image or branch was created

### Requirement: A killed client does not block the source branch
When the client of `branch snapshot` or `branch create --from-branch` is killed, or the engine stops, the source branch SHALL be online and writable without a repair command, in the second case after `engine start`. `status` SHALL list what the command left, as it does for a killed build or create.

#### Scenario: Client killed during the copy
- **WHEN** the clone mode is `copy` and the client of `sqlbranch branch snapshot dev1 --as base1` is killed while files are copied
- **THEN** a row can be inserted into `dev1` within 10 seconds
- **AND** `sqlbranch image list` does not show `base1`, and `sqlbranch status` exits with code 1 and lists the build folder

#### Scenario: Engine killed during the copy
- **WHEN** the clone mode is `copy`, a row was committed in `dev1`, and the engine container is killed while files are copied for `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** after `sqlbranch engine start`, `dev1` is online, has that row and accepts another one

### Requirement: Branches that cannot be copied
Before pausing any writes, `branch snapshot` and `branch create --from-branch` MUST exit 1 with "branch_not_found" when the source is not a branch SqlBranch created, and with "operation_failed" when it is broken, offline or read-only. The message SHALL name the branch and the reason.

#### Scenario: Not a branch
- **WHEN** a user created database `scratch` through the engine connection and runs `sqlbranch branch snapshot scratch --as base1`
- **THEN** the command exits with code 1, `error.code` is "branch_not_found", and `scratch` is unchanged

#### Scenario: Offline and read-only branches
- **WHEN** `dev1` was set OFFLINE and `dev3` was set READ_ONLY through the engine connection, and the user runs `sqlbranch branch snapshot dev1 --as a` and `sqlbranch branch create b --from-branch dev3`
- **THEN** each exits with code 1, `error.code` is "operation_failed", the messages say offline and read-only, and both databases keep their state

### Requirement: Content that cannot be copied
Before pausing any writes, `branch snapshot` and `branch create --from-branch` MUST exit 1 with `error.code` "unsupported_feature" when the engine is older than SQL Server 2022, or when the source has a FILESTREAM or memory-optimized filegroup or a file outside its own data folder. The message SHALL name the version, filegroup or file.

#### Scenario: SQL Server 2019 engine
- **WHEN** the engine runs SQL Server 2019 (tested with a fake connector) and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", and the message names SQL Server 2019 and `engineImage`

#### Scenario: File added elsewhere
- **WHEN** a user added the file `/var/opt/mssql/data/more.ndf` to `dev1` and runs `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `/var/opt/mssql/data/more.ndf`, and no folder for `dev2` exists

### Requirement: Snapshot and copy input is checked first
`branch snapshot` and `branch create --from-branch` MUST exit 2 before any Docker command when `--as` is missing, when `--from-branch` is given together with `--from` or `--copy`, when the source and the new branch have the same name, or when an image or branch name breaks its rules.

#### Scenario: Missing image name
- **WHEN** the user runs `sqlbranch branch snapshot dev1`
- **THEN** the command exits with code 2, `error.code` is "usage_error", it names `--as`, and no Docker command runs

#### Scenario: Two sources
- **WHEN** the user runs, in turn, `sqlbranch branch create dev2 --from shop --from-branch dev1`, `sqlbranch branch create dev2 --from-branch dev1 --copy` and `sqlbranch branch create dev1 --from-branch dev1`
- **THEN** each exits with code 2, `error.code` is "usage_error", it names `--from-branch`, and no Docker command runs

#### Scenario: Version ID as the new name
- **WHEN** the user runs `sqlbranch branch snapshot dev1 --as shop@20261201T020000000Z`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs

### Requirement: One operation on a branch at a time
While `branch snapshot` or `branch create --from-branch` reads its source branch, a reset, removal or second copy of that branch MUST exit 1 with `error.code` "operation_failed" without waiting, and `branch prune` SHALL skip the branch. The same SHALL happen to a snapshot or copy that starts while a reset or removal of the source runs.

#### Scenario: Reset during a snapshot
- **WHEN** the clone mode is `copy`, `sqlbranch branch snapshot dev1 --as base1` is copying files, and the user runs `sqlbranch branch reset dev1`
- **THEN** the reset exits with code 1, `error.code` is "operation_failed", and names `dev1`
- **AND** the snapshot exits with code 0

#### Scenario: Prune during a snapshot
- **WHEN** the clone mode is `copy`, short-lived branch `t-old` has expired, `sqlbranch branch snapshot t-old --as base1` is copying files, and the user runs `sqlbranch branch prune --format json`
- **THEN** the prune exits with code 0 and `skipped` contains `t-old`

### Requirement: Snapshot and copy output
With `--format json`, `branch snapshot` SHALL print `image` with the fields of `image build` and `branch.name` with the source, and `--quiet` SHALL print the image name. Its text output SHALL say that the image holds everything in the branch and that no post-build scripts ran. `branch create` SHALL add `branch.sourceBranch`: the source with `--from-branch`, otherwise null.

#### Scenario: Snapshot in JSON
- **WHEN** the clone mode is `thin` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`
- **THEN** the command exits with code 0, `schemaVersion` is 1, `command` is "branch snapshot", `branch.name` is "dev1", `image.name` is "base1" and `image.cloneMode` is "thin"

#### Scenario: Ordinary create in JSON
- **WHEN** the user runs `sqlbranch branch create dev9 --from shop --format json`
- **THEN** the command exits with code 0 and `branch.sourceBranch` is null

## MODIFIED Requirements

### Requirement: Names are checked before any action
Every command that takes a branch name (`create`, also for `--from-branch`, `snapshot`, `conn`, `reset`, `rm`) MUST apply the branch name rules and exit with code 2 before running any SQL or touching any file when the name breaks them.

#### Scenario: Path in a branch name
- **WHEN** the user runs `sqlbranch branch rm ../images/shop`
- **THEN** the command exits with code 2 and states the naming rule
- **AND** no database is dropped and no file in the pool is changed

#### Scenario: Path in the source branch name
- **WHEN** the user runs, in turn, `sqlbranch branch snapshot ../images/shop --as base1` and `sqlbranch branch create dev2 --from-branch ../images/shop`
- **THEN** each exits with code 2, `error.code` is "invalid_name", and no Docker command runs

### Requirement: Copy mode checks free space first
Before copying files, a create or reset that copies files SHALL check that free pool space is at least the total file size of its source, which is the image or, with `--from-branch`, the source branch, and MUST fail with exit code 1 before creating any file when it is not.

#### Scenario: Not enough space in copy mode
- **WHEN** the clone mode is `copy`, image `shop` is 10 GiB, free pool space is 4 GiB, and the user runs `sqlbranch branch create dev1 --from shop`
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message names 10 GiB needed and 4 GiB available
- **AND** no folder for `dev1` exists in the pool

#### Scenario: Not enough space to copy a branch
- **WHEN** the clone mode is `copy`, the files of branch `dev1` are 10 GiB, free pool space is 4 GiB, and the user runs `sqlbranch branch create dev2 --from-branch dev1`
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message names 10 GiB needed and 4 GiB available
- **AND** no folder for `dev2` exists, and the writes of `dev1` were never paused

### Requirement: Track the branch base
On a pool that uses format 2, `branch create` SHALL record the ID of the image's current version as the branch's base; with `--from-branch` it SHALL record the base of the source branch instead. The base stays recorded, whatever the branch's state, until a reset changes it.

#### Scenario: Create records the current version
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T090000000Z`, and the user runs `sqlbranch branch create dev2 --from shop --format json`
- **THEN** the command exits with code 0 and `branch.imageVersion` is "shop@20261201T090000000Z"

#### Scenario: Create from a branch records the source's base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, shop's current version is `shop@20261202T020000000Z`, and the user runs `sqlbranch branch create dev2 --from-branch dev1 --format json`
- **THEN** the command exits with code 0, `branch.image` is "shop" and `branch.imageVersion` is "shop@20261201T020000000Z"
- **AND** `sqlbranch image prune --keep 1` keeps `shop@20261201T020000000Z`, also after `sqlbranch branch rm dev1`
