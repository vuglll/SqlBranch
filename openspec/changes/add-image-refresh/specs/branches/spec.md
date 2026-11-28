## MODIFIED Requirements

### Requirement: Reset a branch
`sqlbranch branch reset <name>` SHALL close open connections to the branch and return it to the exact state of its base, keeping its name and connection string. On a pool that uses format 2 the base is the image version the branch was created from or last reset to, never a newer one; on a pool that uses format 1 it is the image.

#### Scenario: Reset after changes
- **WHEN** the clone mode is `thin` or `copy`, a table is dropped in branch `pr-142`, and the user runs `sqlbranch branch reset pr-142`
- **THEN** the command exits with code 0
- **AND** the table exists again with the image's rows
- **AND** the connection string from before the reset still works

#### Scenario: Reset on a format-2 pool keeps the base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T090000000Z` and has local edits, and the user runs `sqlbranch branch reset dev1 --format json`
- **THEN** the command exits with code 0, `dev1` holds the rows of `shop@20261201T090000000Z`, and `branch.imageVersion` is "shop@20261201T090000000Z"

#### Scenario: Plain reset after a refresh keeps its base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z` and has local edits, and shop's current version is now `shop@20261202T020000000Z`
- **THEN** `sqlbranch branch reset dev1 --format json` exits 0, `branch.imageVersion` is "shop@20261201T020000000Z", `dev1` holds that version's rows, and `sqlbranch branch list --format json` shows `dev1` with `outdated` true

### Requirement: Reset checks before it drops
`branch reset` SHALL confirm that its base exists (on a pool that uses format 1, the image; on a pool that uses format 2, the recorded base version, or with `--latest` the image's current version), check free space when it copies files, and prepare the new files before it drops the old database. A failure or cancellation in any of these steps MUST leave the branch as it was and remove the files it prepared.

#### Scenario: Reset when the image is gone
- **WHEN** the clone mode is `thin` or `copy`, the branch's image was removed, and the user runs `sqlbranch branch reset pr-142`
- **THEN** the command exits with code 1 and says the image no longer exists
- **AND** the branch is online with its data unchanged

#### Scenario: Reset of a copy branch without space
- **WHEN** branch `bench1` was created with `--copy` from a 10 GiB image, free pool space is 4 GiB, and the user runs `sqlbranch branch reset bench1`
- **THEN** the command exits with code 1 and `error.code` is "pool_full"
- **AND** `bench1` is online with its data unchanged

#### Scenario: Reset when the base version is gone
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `pr-142` was created from `shop@20261201T090000000Z`, shop was removed with `--force` and built again as `shop@20261203T020000000Z`, and the user runs `sqlbranch branch reset pr-142`
- **THEN** the command exits with code 1 and `error.code` is "image_not_found"
- **AND** the branch is online with its data unchanged

#### Scenario: Latest reset without space
- **WHEN** the clone mode is `copy`, the pool uses format 2, `bench1` was created with `--copy` from the 10 GiB `shop@20261201T020000000Z`, the current version `shop@20261202T020000000Z` is 12 GiB, free pool space is 4 GiB, and the user runs `sqlbranch branch reset bench1 --latest --format json`
- **THEN** the command exits with code 1 and `error.code` is "pool_full"
- **AND** `bench1` is online on `shop@20261201T020000000Z` with its data unchanged, and `sqlbranch status` lists no reset leftovers

#### Scenario: Cannot stage latest
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and a fault interrupts cloning the files for `sqlbranch branch reset dev1 --latest` (tested with a fake runtime)
- **THEN** the command exits with code 1, `dev1` is online on its old base with its edits, and `sqlbranch status` lists no reset leftovers

### Requirement: A reset that fails after the drop marks the branch broken
If attaching the new files fails after the old database was dropped, `branch reset` SHALL keep the branch's record, exit with code 1, and `branch list` SHALL show the branch as `broken`. On a pool that uses format 2 the record MUST keep the old base until the attach and the record write both succeed, and `image prune` SHALL keep that base.

#### Scenario: Attach fails during reset
- **WHEN** the clone mode is `thin`, the old database of `pr-142` is dropped, and attaching the new files fails
- **THEN** the command exits with code 1
- **AND** `sqlbranch branch list` shows `pr-142` as `broken`

#### Scenario: Attach fails after drop during a latest reset
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, the current version is `shop@20261202T020000000Z`, no other branch uses shop, and attaching fails during `sqlbranch branch reset dev1 --latest` (tested with a fault injected into the attach step)
- **THEN** the command exits with code 1, and `sqlbranch branch list --format json` shows `dev1` with `state` "broken" and `imageVersion` "shop@20261201T020000000Z"
- **AND** `sqlbranch image prune --keep 1 --format json` exits 0 with `removed` []

### Requirement: A broken branch can be reset again
Running `branch reset` on a `broken` branch SHALL retry the reset, with the same removed-base and unknown-base checks as for an online branch. A plain reset SHALL restore the base recorded before the failed reset; `branch reset <name> --latest` SHALL restore the image's current version.

#### Scenario: Retry after a failed reset
- **WHEN** the clone mode is `thin`, branch `pr-142` is `broken`, and the user runs `sqlbranch branch reset pr-142`
- **THEN** the command exits with code 0 and `sqlbranch branch list` shows `pr-142` as `online`

#### Scenario: Plain retry keeps the old base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, the current version is `shop@20261202T020000000Z`, `dev1` became `broken` when attaching failed during `sqlbranch branch reset dev1 --latest`, and the fault is removed
- **THEN** `sqlbranch branch reset dev1 --format json` exits 0, `branch.imageVersion` is "shop@20261201T020000000Z", and `dev1` holds that version's rows

#### Scenario: Latest retry moves to the current version
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, the current version is `shop@20261202T020000000Z`, `dev1` became `broken` when attaching failed during a plain `sqlbranch branch reset dev1`, and the fault is removed
- **THEN** `sqlbranch branch reset dev1 --latest --format json` exits 0, `branch.imageVersion` is "shop@20261202T020000000Z", and `dev1` holds that version's rows

### Requirement: Plain reset refuses a removed or unknown base
On a pool that uses format 2, when the version a branch was created from was removed, or its base is unknown, `branch reset <name>` MUST exit 1 with `error.code` "image_not_found" before closing any connection, leave the branch unchanged, say that the version it was created from no longer exists, and name both fixes: `sqlbranch branch reset <name> --latest`, and `sqlbranch branch rm` plus `sqlbranch branch create`.

#### Scenario: Base removed and name reused
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T090000000Z`, shop was removed with `--force`, `sqlbranch image build shop --from-bak shop.bak` then published `shop@20261203T020000000Z`, and `dev1` has local writes and an open connection
- **THEN** `sqlbranch branch reset dev1` exits with code 1, `error.code` is "image_not_found", the message names `sqlbranch branch reset dev1 --latest`, `sqlbranch branch rm` and `sqlbranch branch create`, and `dev1` keeps its writes and its connection can commit a row

#### Scenario: Unknown base after the upgrade
- **WHEN** the clone mode is `thin` or `copy`, branch `old1` got an unknown base from `sqlbranch pool upgrade --yes`, and has local writes
- **THEN** `sqlbranch branch reset old1` exits with code 1, `error.code` is "image_not_found", the message names `old1`, `sqlbranch branch reset old1 --latest`, `sqlbranch branch rm` and `sqlbranch branch create`, and `old1` keeps its writes

## ADDED Requirements

### Requirement: Explicit reset to latest
On a pool that uses format 2, `branch reset <name> --latest` SHALL return the branch to the image's current version and record that version as its new base, keeping its name, connection details, explicit copy policy, labels and expiry. It SHALL also work when the old base was removed or is unknown and the name has a current version again.

#### Scenario: Name reused after forced removal
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` lost its base `shop@20261201T020000000Z` to a forced removal, `sqlbranch image import shop.sbimg` then published `shop@20261203T020000000Z`, and `dev1` has local writes
- **THEN** `sqlbranch branch reset dev1 --latest` exits with code 0, `dev1` holds the archive's rows, and `sqlbranch branch list --format json` shows `dev1` with `imageVersion` "shop@20261203T020000000Z" and `outdated` false

#### Scenario: Latest keeps the copy policy and labels
- **WHEN** the clone mode is `thin`, the pool uses format 2, `bench1` was created with `--copy --label team=red`, and the user runs `sqlbranch branch reset bench1 --latest`
- **THEN** the command exits with code 0 and `sqlbranch branch list --format json` shows `bench1` as a full copy with label `team` "red", `ephemeral` false and `expiresAt` null, as before the reset

### Requirement: Latest needs a current version
When the image name has no current version, `branch reset <name> --latest` MUST exit 1 with `error.code` "image_not_found" before closing any connection, and leave the branch online with its data and no staged reset files.

#### Scenario: Import fails after forced removal
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop was removed with `--force`, a new `sqlbranch image import shop.sbimg` failed, and `dev1` has local edits
- **THEN** `sqlbranch branch reset dev1 --latest` exits with code 1, `error.code` is "image_not_found", `dev1` is online with its edits, and `sqlbranch status` lists no reset leftovers

### Requirement: Reset input is checked before any action
`branch reset` MUST exit 2 before any Docker command when the branch name is missing, invalid or reserved, or when `--latest` is repeated or given a value.

#### Scenario: Invalid branch name
- **WHEN** the user runs `sqlbranch branch reset master --latest`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", it names the reserved name `master`, and no Docker command runs

#### Scenario: Missing branch name
- **WHEN** the user runs `sqlbranch branch reset --latest`
- **THEN** the command exits with code 2, `error.code` is "usage_error", and no Docker command runs

#### Scenario: Value on latest
- **WHEN** the user runs, in turn, `sqlbranch branch reset dev1 --latest=yes`, `sqlbranch branch reset dev1 --latest true` and `sqlbranch branch reset dev1 --latest --latest`
- **THEN** each exits with code 2, `error.code` is "usage_error", names `--latest` or the unexpected argument, and no Docker command runs

### Requirement: Create and reset retry a brief catalog hold
On a pool that uses format 2, when a `branch create` or `branch reset` finds the image's catalog held exclusively by a publication, an `image rm` or an `image prune`, it SHALL retry without queueing for up to 30 seconds. If the hold lasts longer it MUST exit 1 with `error.code` "catalog_busy", name the image, and change nothing.

#### Scenario: Hold ends within the retry
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T020000000Z`, a publication of shop holds its catalog exclusively for 2 seconds and makes `shop@20261202T020000000Z` current (tested with a fake runtime and a fake clock), and the user runs `sqlbranch branch create dev9 --from shop --format json` during the hold
- **THEN** the command exits with code 0 and `branch.imageVersion` is "shop@20261202T020000000Z"

#### Scenario: Hold outlasts the retry
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, an `image rm shop --force` holds shop's catalog exclusively for 31 seconds (tested with a fake runtime and a fake clock), and the user runs `sqlbranch branch reset dev1` during the hold
- **THEN** the command exits with code 1 at the 30-second mark, `error.code` is "catalog_busy", the message names shop, and `dev1` is online with its data unchanged

### Requirement: A running build does not block creates and resets
On a pool that uses format 2, a `branch create` or `branch reset` of an image name SHALL NOT wait for, or fail because of, a replacement build or import of that name that has not reached publication.

#### Scenario: Create during a nightly restore
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T020000000Z`, and `sqlbranch image build shop --from-bak next.bak --replace` is restoring
- **THEN** `sqlbranch branch create dev2 --from shop --format json` exits 0 with `branch.imageVersion` "shop@20261201T020000000Z", and `sqlbranch branch reset dev2` exits 0

### Requirement: Behind marker
Each `branch list` row SHALL add `outdated`. On a pool that uses format 2 it SHALL be true when the base is a retained version that is not current, false when the base is the current version, and null when the base was removed, is unknown, or was not recorded yet. On a pool that uses format 1 it SHALL be null. Text output SHALL mark a true value as behind.

#### Scenario: Branch created before an upgrade, after the first refresh
- **WHEN** the clone mode is `thin` or `copy`, `dev1` was created from shop on a format-1 pool after shop was last built, `sqlbranch pool upgrade --yes` then pinned `dev1` to `shop@20261201T090000000Z`, and a refresh published `shop@20261202T020000000Z`
- **THEN** `dev1` still reads its local edits, and `sqlbranch branch list --format json` shows `dev1` with `state` "online", `imageVersion` "shop@20261201T090000000Z" and `outdated` true
- **AND** a branch `dev2` created after the refresh shows `imageVersion` "shop@20261202T020000000Z" and `outdated` false

#### Scenario: Behind marker for a removed base
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T090000000Z`, shop was removed with `--force`, and `sqlbranch image build shop --from-bak shop.bak` then published `shop@20261203T020000000Z`
- **THEN** `sqlbranch branch list --format json` exits 0 and the `dev1` row has `imageRemoved` true and `outdated` null

#### Scenario: Behind marker on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1, and `dev1` was created from shop
- **THEN** `sqlbranch branch list --format json` exits 0 and the `dev1` row has `outdated` null

### Requirement: Legacy branches keep the first version after a refresh
On a pool that uses format 2, a branch record written by an older client after the upgrade SHALL be bound, when a command first needs its base, to the image's first version (the one the upgrade or adoption gave the files at the top of the image directory) by the upgrade's binding rule, while that version is retained, and never to a newer version.

#### Scenario: Reset of a legacy branch after a refresh
- **WHEN** the clone mode is `thin` or `copy`, the pool was upgraded at 2026-12-01T09:00:00.000Z giving shop `shop@20261201T090000000Z`, branch `dev8` of shop was written in the 0.2.2 layout at 2026-12-01T10:00:00Z (tested by writing its record directly), and a refresh then published `shop@20261202T020000000Z`
- **THEN** `sqlbranch branch reset dev8 --format json` exits with code 0, `branch.imageVersion` is "shop@20261201T090000000Z", and `dev8` holds that version's rows
