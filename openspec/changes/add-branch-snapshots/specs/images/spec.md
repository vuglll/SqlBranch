## ADDED Requirements

### Requirement: Snapshot images record their parent
The manifest of an image made by `branch snapshot` SHALL record `sourceType` "branch", the branch name as `sourceDatabase`, and `parent` with `branch`, `image` and `imageVersion`: the branch, and the image and version it is based on. `imageVersion` SHALL be null when the version is not known. All backup, BACPAC and script fields SHALL be null or empty.

#### Scenario: Parent on a format-2 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop was built with `--post-script mask.sql`, `dev1` was created from `shop@20261201T020000000Z`, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** `sqlbranch image list --format json` shows `base1` with `sourceType` "branch", `sourceDatabase` "dev1", `parent` {"branch": "dev1", "image": "shop", "imageVersion": "shop@20261201T020000000Z"}, `backupFile` null and `postScripts` []

#### Scenario: Parent on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1, `dev1` was created from `shop`, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** `sqlbranch image list --format json` shows `base1` with `parent` {"branch": "dev1", "image": "shop", "imageVersion": null}

### Requirement: Parent in image output
The JSON of `image build`, `image import` and `image list` SHALL add `parent` to each image, null when it was not made by `branch snapshot`. In the text of `image list` the source of a snapshot SHALL be `branch <name>`.

#### Scenario: Snapshot and backup image in the list
- **WHEN** image `shop` was built from `shop.bak` and `base1` is a snapshot of branch `dev1`
- **THEN** `sqlbranch image list` shows the source `shop.bak` for `shop` and `branch dev1` for `base1`
- **AND** with `--format json` the `parent` of `shop` is null

### Requirement: Snapshots do not depend on their parent
A snapshot image SHALL keep working when its parent image or branch is removed, and MUST NOT count as a use of the parent image. An archive of a snapshot SHALL carry `parent` unchanged, and `image import` MUST accept it on a pool that does not have the parent.

#### Scenario: Parent removed
- **WHEN** the clone mode is `thin` or `copy`, `base1` is a snapshot of `dev1`, `dev1` is the only branch of `shop`, and the user runs `sqlbranch branch rm dev1` and `sqlbranch image rm shop`
- **THEN** both exit with code 0, and `sqlbranch branch create dev2 --from base1` exits with code 0

#### Scenario: Import without the parent
- **WHEN** the clone mode is `thin` or `copy`, `base1` was exported to `base1.sbimg` with parent image `shop`, and the user runs `sqlbranch image import base1.sbimg` on a pool without `shop`
- **THEN** the command exits with code 0 and `sqlbranch image list --format json` shows `base1` with the same `parent` as before the export

### Requirement: Snapshots never replace an image
`branch snapshot` with the name of an existing image, or of one that is being built or imported, MUST exit 1 with `error.code` "image_exists" before pausing any writes, and MUST NOT change that image. This holds on both pool formats, also for the parent's own name.

#### Scenario: Name already used by the parent
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, and the user runs `sqlbranch branch snapshot dev1 --as shop`
- **THEN** the command exits with code 1, `error.code` is "image_exists", and `sqlbranch image list --versions` still lists only `shop@20261201T020000000Z`

### Requirement: What a snapshot seals
A snapshot SHALL get a new minimal log like any other image, and SHALL keep the recovery model the branch has. The manifest SHALL record that model as original and sealed model, the log size of the branch, and the names of its database DDL triggers.

#### Scenario: Branch with a large log in FULL recovery
- **WHEN** the clone mode is `thin` or `copy`, `dev1` was set to FULL recovery and its log grew to 256 MB, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, the log file of `base1` is smaller than 8 MiB, and a branch created from it is in FULL recovery
- **AND** `dev1` is still in FULL recovery

#### Scenario: Data file added in the branch
- **WHEN** the clone mode is `thin` or `copy`, a user added the file `more.ndf` in the data folder of `dev1` with a table on it, and runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, the manifest lists `more.ndf`, and a branch created from `base1` returns the rows of that table

### Requirement: Snapshot checks space first
Before it pauses writes or creates a file, `branch snapshot` SHALL check that the pool has at least 128 MiB free, and in `copy` mode also the total size of the branch's files. Otherwise it MUST exit 1 with `error.code` "pool_full" and name the space needed and available. It SHALL run whether or not `requireThin` is on.

#### Scenario: Copy does not fit
- **WHEN** the clone mode is `copy`, the files of `dev1` are 10 GiB, free pool space is 4 GiB, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "pool_full", the message names 4 GiB available, and `/pool/build` has no new folder

#### Scenario: Thin pool almost full
- **WHEN** the clone mode is `thin`, free pool space is 100 MiB, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1 and `error.code` is "pool_full"
