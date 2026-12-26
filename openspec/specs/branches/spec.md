# branches Specification

## Purpose
Creates and manages branches: writable SQL Server databases cloned from an
image, isolated from the image and from each other, that can be reset or
removed at any time.

## Requirements

### Requirement: Create a branch
`sqlbranch branch create <name> --from <image>` SHALL create a writable database named `<name>` on the engine holding the image's data, and SHALL report the clone mode used and how to connect.

#### Scenario: Successful create
- **WHEN** the clone mode is `thin` or `copy`, image `shop` exists, and the user runs `sqlbranch branch create pr-142 --from shop`
- **THEN** the command exits with code 0
- **AND** the output shows the clone mode and how to get the connection string for database `pr-142`
- **AND** a query through the string printed by `sqlbranch branch conn pr-142` returns the image's rows

#### Scenario: Unknown image
- **WHEN** the user runs `sqlbranch branch create pr-142 --from missing`
- **THEN** the command exits with code 1, `error.code` is "image_not_found", and the message says image `missing` does not exist

### Requirement: Failed creates leave nothing behind
When `branch create` fails after it has started creating files or attaching the database, SqlBranch SHALL detach and drop any database it attached and delete the branch folder before exiting with code 1.

#### Scenario: Attach fails after the clone
- **WHEN** the clone mode is `thin` or `copy`, the files of branch `pr-142` are cloned, and attaching the database fails
- **THEN** the command exits with code 1
- **AND** no database `pr-142` is attached and no folder for `pr-142` remains in the pool
- **AND** `sqlbranch status` reports no mismatches

#### Scenario: Pool fills up during a copy
- **WHEN** the clone mode is `copy` and the pool runs out of space while the files of branch `dev1` are being copied
- **THEN** the command exits with code 1 and no folder for `dev1` remains in the pool

### Requirement: Thin branches use almost no extra space
In `thin` mode, creating a branch MUST NOT copy the image's data: pool used space SHALL grow by less than 16 MiB per branch, whatever the image size.

#### Scenario: Three branches from a 1 GiB image
- **WHEN** the clone mode is `thin`, an image of 1 GiB exists, and three branches are created from it
- **THEN** each create exits with code 0
- **AND** pool used space has grown by less than 48 MiB in total

### Requirement: Copy mode makes full copies
In `copy` mode, creating a branch SHALL make full copies of the image files and SHALL report the branch's clone mode as `copy`.

#### Scenario: Create in copy mode
- **WHEN** the clone mode is `copy` and the user creates branch `dev1` from image `shop`
- **THEN** the command exits with code 0 and reports clone mode `copy`
- **AND** the branch is readable and writable

### Requirement: Copy mode checks free space first
Before copying files, a create or reset that copies files SHALL check that free pool space is at least the image's total file size, and MUST fail with exit code 1 before creating any file when it is not.

#### Scenario: Not enough space in copy mode
- **WHEN** the clone mode is `copy`, image `shop` is 10 GiB, free pool space is 4 GiB, and the user runs `sqlbranch branch create dev1 --from shop`
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message names 10 GiB needed and 4 GiB available
- **AND** no folder for `dev1` exists in the pool

### Requirement: Full copy on request
`sqlbranch branch create <name> --from <image> --copy` SHALL make full copies of the image files even when the clone mode is `thin`, and SHALL report the branch's clone mode as `copy`.

#### Scenario: Benchmark branch on a thin pool
- **WHEN** the clone mode is `thin`, an image of 1 GiB exists, and the user runs `sqlbranch branch create bench1 --from shop --copy`
- **THEN** the command exits with code 0 and reports clone mode `copy`
- **AND** pool used space has grown by at least 900 MiB

### Requirement: Explicit copies bypass requireThin
`branch create --copy` SHALL be allowed when `requireThin` is on, because the user asked for a full copy.

#### Scenario: Explicit copy with thin required
- **WHEN** `requireThin` is on, the clone mode is `thin`, and the user runs `sqlbranch branch create bench1 --from shop --copy`
- **THEN** the command exits with code 0 and reports clone mode `copy`

#### Scenario: Explicit copy on a copy-mode pool with thin required
- **WHEN** `requireThin` is on, the clone mode is `copy`, and the user runs `sqlbranch branch create bench1 --from shop --copy`
- **THEN** the command exits with code 0 and reports clone mode `copy`

### Requirement: A copy branch stays a copy
Resetting a branch that was created with `--copy` SHALL recreate it as a full copy.

#### Scenario: Reset a benchmark branch
- **WHEN** the clone mode is `thin`, branch `bench1` was created with `--copy`, and the user runs `sqlbranch branch reset bench1`
- **THEN** the command exits with code 0
- **AND** `sqlbranch branch list` still shows `bench1` with clone mode `copy`

### Requirement: Branches are isolated
Changes made in one branch MUST NOT be visible in the image or in any other branch.

#### Scenario: Two branches from one image
- **WHEN** the clone mode is `thin` or `copy`, branches `a` and `b` are created from image `shop`, and a row is inserted into a table in `a`
- **THEN** both creates exit with code 0
- **AND** the same table in `b` does not contain that row
- **AND** a branch created from `shop` afterwards does not contain that row

### Requirement: Branch name rules
Branch names MUST be 1 to 63 characters of lowercase letters, digits, hyphen and underscore, starting with a letter or digit, MUST NOT be `master`, `model`, `msdb` or `tempdb`, and MUST NOT start with `sqlbranch_`.

#### Scenario: Reserved name
- **WHEN** the user runs `sqlbranch branch create master --from shop`
- **THEN** the command exits with code 2 and says the name is reserved

#### Scenario: Reserved prefix
- **WHEN** the user runs `sqlbranch branch create sqlbranch_build_x --from shop`
- **THEN** the command exits with code 2 and says the `sqlbranch_` prefix is reserved

### Requirement: Names are checked before any action
Every command that takes a branch name (`create`, `snapshot`, `conn`, `reset`, `rm`) MUST apply the branch name rules and exit with code 2 before running any SQL or touching any file when the name breaks them.

#### Scenario: Path in a branch name
- **WHEN** the user runs `sqlbranch branch rm ../images/shop`
- **THEN** the command exits with code 2 and states the naming rule
- **AND** no database is dropped and no file in the pool is changed

#### Scenario: Path in the name of the branch to snapshot
- **WHEN** the user runs `sqlbranch branch snapshot ../images/shop --as base1`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs

### Requirement: Branch commands act only on branches
`branch rm`, `branch reset` and `branch prune` MUST act only on a branch that SqlBranch created, and MUST NOT drop or change any other database, including system databases, image build databases and databases created by users.

#### Scenario: Database a user created
- **WHEN** a user created database `scratch` through the engine connection and runs `sqlbranch branch rm scratch`
- **THEN** the command exits with code 1 and says `scratch` is not a branch
- **AND** database `scratch` still exists

#### Scenario: Prune with a user database present
- **WHEN** a user created database `scratch` through the engine connection, expired short-lived branch `t-old` exists, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0 and database `scratch` still exists

### Requirement: Duplicate branch names are refused
Creating a branch whose name is already in use MUST fail without changing the existing branch.

#### Scenario: Name already used
- **WHEN** branch `pr-142` exists and the user runs `sqlbranch branch create pr-142 --from shop`
- **THEN** the command exits with code 1 and says the branch already exists
- **AND** data previously written to `pr-142` is still present

#### Scenario: Name used by a user database
- **WHEN** a user created database `scratch` through the engine connection and runs `sqlbranch branch create scratch --from shop`
- **THEN** the command exits with code 1 and says a database named `scratch` already exists
- **AND** database `scratch` is unchanged

### Requirement: Concurrent creates are safe
When two `branch create` commands run at the same time, both SHALL succeed if their names differ, and exactly one SHALL succeed if their names are the same.

#### Scenario: Same name at the same time
- **WHEN** the clone mode is `thin` or `copy` and two processes run `sqlbranch branch create pr-9 --from shop` at the same moment
- **THEN** one exits with code 0 and the other with code 1
- **AND** `sqlbranch status` exits with code 0 and reports no mismatches

### Requirement: List branches
`sqlbranch branch list` SHALL show each branch's name, source image, clone mode, creation time, state, the space its own changed data uses, whether it is short-lived, its expiry time, whether it has expired, and its labels. The state SHALL be one of `online`, `offline` or `broken`. Expiry is a separate flag, not a state.

#### Scenario: Branch whose image was removed
- **WHEN** the clone mode is `thin` or `copy`, branch `pr-142` was created from image `shop`, and the image was removed with `--force`
- **THEN** `sqlbranch branch list` exits with code 0
- **AND** the list shows `pr-142` with image `shop` marked as removed and state `online`

#### Scenario: Ordinary and short-lived branches in JSON
- **WHEN** ordinary branch `dev1` and short-lived branch `tmp1` that expired at 2026-12-01T10:30:00Z exist, the time is 2026-12-01T11:00:00Z (tested with a fake clock), and the user runs `sqlbranch branch list --format json`
- **THEN** `dev1` has `ephemeral` false, `expiresAt` null, `expired` false and `labels` {}
- **AND** `tmp1` has `ephemeral` true, `expiresAt` "2026-12-01T10:30:00Z", `expired` true and state `online`

### Requirement: Connection information
`sqlbranch branch conn <name>` SHALL print a connection string, including the engine password, that works from the machine running the CLI, in text output and as `connectionString` in JSON output.

#### Scenario: Connect with the printed string
- **WHEN** branch `pr-142` exists and the user runs `sqlbranch branch conn pr-142`
- **THEN** the command exits with code 0
- **AND** a connection opened with the printed string is in database `pr-142`

#### Scenario: Unknown branch for conn
- **WHEN** the user runs `sqlbranch branch conn nope`
- **THEN** the command exits with code 1 and `error.code` is "branch_not_found"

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

### Requirement: Remove a branch
`sqlbranch branch rm <name>` SHALL close open connections, remove the database and delete the branch's files.

#### Scenario: Remove with an open connection
- **WHEN** the clone mode is `thin` or `copy`, a client holds an open connection to branch `pr-142`, and the user runs `sqlbranch branch rm pr-142`
- **THEN** the command exits with code 0
- **AND** `sqlbranch branch list` no longer shows `pr-142`
- **AND** the pool has no files for `pr-142`

#### Scenario: Unknown branch
- **WHEN** the user runs `sqlbranch branch rm nope`
- **THEN** the command exits with code 1 and `error.code` is "branch_not_found"

### Requirement: Remove reports a folder it could not delete
If the database is dropped but the branch folder cannot be deleted, `branch rm` SHALL exit with code 1 and name the folder, and `status` SHALL then report the folder as a mismatch.

#### Scenario: Folder delete fails
- **WHEN** the database of `pr-142` is dropped and deleting `/pool/branches/pr-142` fails
- **THEN** the command exits with code 1 and names `/pool/branches/pr-142`
- **AND** `sqlbranch status` exits with code 1 and lists `pr-142` as a folder with no database

### Requirement: Short-lived branches
`sqlbranch branch create` SHALL accept `--ephemeral` with an optional `--ttl <duration>`, and SHALL record the branch as short-lived with an expiry time equal to the creation time plus the time limit. The default time limit SHALL be 1 hour. A duration is a whole number followed by `m`, `h` or `d`.

#### Scenario: Branch with a 30-minute limit
- **WHEN** the clone mode is `thin` or `copy` and the user runs `sqlbranch branch create tmp1 --from shop --ephemeral --ttl 30m` at 2026-12-01T10:00:00Z (tested with a fake clock)
- **THEN** the command exits with code 0
- **AND** `sqlbranch branch list --format json` shows `tmp1` with `ephemeral` true and `expiresAt` "2026-12-01T10:30:00Z"

#### Scenario: Default time limit
- **WHEN** the user runs `sqlbranch branch create tmp2 --from shop --ephemeral` at 2026-12-01T10:00:00Z (tested with a fake clock)
- **THEN** `sqlbranch branch list --format json` shows `tmp2` with `expiresAt` "2026-12-01T11:00:00Z"

### Requirement: Time limit values are checked
`branch create` MUST exit with code 2 and `error.code` "usage_error", before running any SQL or touching any file, when `--ttl` is not a positive whole number followed by `m`, `h` or `d`, when it is longer than 365d, or when `--ttl` is given without `--ephemeral`.

#### Scenario: Unknown unit
- **WHEN** the user runs `sqlbranch branch create tmp1 --from shop --ephemeral --ttl 30x`
- **THEN** the command exits with code 2, names `--ttl` and no branch `tmp1` exists

#### Scenario: Zero limit
- **WHEN** the user runs `sqlbranch branch create tmp1 --from shop --ephemeral --ttl 0`
- **THEN** the command exits with code 2 and names `--ttl`

#### Scenario: Negative limit
- **WHEN** the user runs `sqlbranch branch create tmp1 --from shop --ephemeral --ttl -5m`
- **THEN** the command exits with code 2 and names `--ttl`

#### Scenario: Limit above a year
- **WHEN** the user runs `sqlbranch branch create tmp1 --from shop --ephemeral --ttl 366d`
- **THEN** the command exits with code 2 and names `--ttl` and the 365d maximum

#### Scenario: Limit without ephemeral
- **WHEN** the user runs `sqlbranch branch create tmp1 --from shop --ttl 30m`
- **THEN** the command exits with code 2 and names `--ephemeral`

### Requirement: Labels on create
`sqlbranch branch create` SHALL accept `--label key=value`, which may be given several times, and SHALL store the labels with the branch. A later `--label` with the same key SHALL replace the earlier value.

#### Scenario: Two labels
- **WHEN** the user runs `sqlbranch branch create a --from shop --label run=17 --label team=web`
- **THEN** the command exits with code 0
- **AND** `sqlbranch branch list --format json` shows `a` with `labels` {"run": "17", "team": "web"}

### Requirement: Label values are checked
A label key MUST be 1 to 63 characters of lowercase letters, digits, `.`, `-` and `_`, starting with a letter or digit. A value MUST be at most 256 characters with no control characters. When setting labels with `branch create`, a key MUST NOT start with `sqlbranch.`, which is reserved for SqlBranch. A bad `--label` MUST exit with code 2 and `error.code` "usage_error" before any action.

#### Scenario: No equals sign
- **WHEN** the user runs `sqlbranch branch create a --from shop --label run17`
- **THEN** the command exits with code 2, names `--label` and no branch `a` exists

#### Scenario: Bad key
- **WHEN** the user runs `sqlbranch branch create a --from shop --label "Run Id=17"`
- **THEN** the command exits with code 2 and states the label key rule

#### Scenario: Reserved key prefix
- **WHEN** the user runs `sqlbranch branch create a --from shop --label sqlbranch.owner=testing`
- **THEN** the command exits with code 2 and says the `sqlbranch.` prefix is reserved

### Requirement: Filter the list by label
`sqlbranch branch list` SHALL accept `--label key=value`, which may be given several times, and SHALL then show only branches that carry every given label with exactly that value. Keys starting with `sqlbranch.` SHALL be allowed in the filter. A `--label` that breaks the key or value rules MUST exit with code 2.

#### Scenario: Filter by label
- **WHEN** branches `a` with label `run=17` and `b` with label `run=18` exist and the user runs `sqlbranch branch list --label run=17`
- **THEN** the command exits with code 0 and only `a` is listed

#### Scenario: Filter on the fixture's owner label
- **WHEN** fixture branch `t-1a2b3c4d`, created by the testing library, and ordinary branch `dev1` exist, and the user runs `sqlbranch branch list --label sqlbranch.owner=testing`
- **THEN** the command exits with code 0 and only `t-1a2b3c4d` is listed

#### Scenario: No match
- **WHEN** no branch carries label `run=99` and the user runs `sqlbranch branch list --label run=99 --format json`
- **THEN** the command exits with code 0 and `branches` is an empty list

### Requirement: Expired branches keep working until pruned
An expired short-lived branch SHALL stay usable until it is pruned or removed, and `sqlbranch branch list` SHALL show it with `expired` true.

#### Scenario: Expired but not pruned
- **WHEN** the clone mode is `thin` or `copy`, branch `tmp1` expired at 10:30 UTC, the time is 10:31 UTC (tested with a fake clock) and no prune has run
- **THEN** a query against `tmp1` still succeeds
- **AND** `sqlbranch branch list --format json` shows `tmp1` with state `online` and `expired` true

### Requirement: Reset keeps the expiry
`sqlbranch branch reset` SHALL NOT change whether a branch is short-lived, its expiry time or its labels.

#### Scenario: Reset of a short-lived branch
- **WHEN** the clone mode is `thin` or `copy`, branch `tmp1` was created with `--ephemeral --ttl 30m` at 10:00 UTC, and the user runs `sqlbranch branch reset tmp1` at 10:20 UTC (tested with a fake clock)
- **THEN** the command exits with code 0
- **AND** `sqlbranch branch list --format json` still shows `tmp1` with `ephemeral` true and `expiresAt` at 10:30 UTC

### Requirement: Prune expired branches
`sqlbranch branch prune` SHALL remove every branch whose record has `ephemeral` true and an expiry time in the past, whatever its state, in the same way as `branch rm`: it closes open connections, removes the database and deletes the branch's files. It SHALL report the names removed.

#### Scenario: Mixed branches
- **WHEN** the clone mode is `thin` or `copy`, expired short-lived branch `t-old`, unexpired short-lived branch `t-new` and ordinary branch `dev1` exist, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0 and reports `t-old` as removed
- **AND** `sqlbranch branch list` shows `t-new` and `dev1` and not `t-old`

#### Scenario: Expired branch with an open connection
- **WHEN** the clone mode is `thin` or `copy`, a client holds an open connection to expired short-lived branch `t-old`, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0 and the pool has no files for `t-old`

#### Scenario: Expired branch that is broken
- **WHEN** the clone mode is `thin`, expired short-lived branch `t-old` is `broken` after a failed reset, and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0, reports `t-old` as removed and `sqlbranch status` reports no mismatches

### Requirement: Prune touches nothing else
`branch prune` MUST NOT remove or change ordinary branches, unexpired short-lived branches, images, image build databases or user databases. It MUST skip a branch whose create, reset or removal is running at that moment, and SHALL list it as skipped.

#### Scenario: User database and image left alone
- **WHEN** image `shop`, user database `scratch` and no expired branch exist and the user runs `sqlbranch branch prune`
- **THEN** the command exits with code 0
- **AND** `sqlbranch image list` still shows `shop` and database `scratch` still exists

#### Scenario: Branch being reset
- **WHEN** the clone mode is `thin` or `copy`, expired short-lived branch `t-old` is being reset by another process, and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 0, `removed` does not contain `t-old` and `skipped` contains `t-old`
- **AND** the reset in the other process exits with code 0

### Requirement: Prune continues after a failure
When one removal fails, `branch prune` SHALL go on with the other expired branches, and SHALL then exit with code 1 and name each leftover, as `branch rm` does for a folder it could not delete.

#### Scenario: One folder cannot be deleted
- **WHEN** the clone mode is `thin` or `copy`, expired short-lived branches `t-a` and `t-b` exist, and deleting `/pool/branches/t-a` fails
- **THEN** the command exits with code 1 and names `/pool/branches/t-a`
- **AND** `t-b` is removed
- **AND** `sqlbranch status` exits with code 1 and lists `t-a` as a folder with no database

### Requirement: Prune output
With nothing expired, `branch prune` SHALL exit with code 0 and report that nothing was removed. Its JSON document SHALL contain `removed` (names), `skipped` (names) and `failed` (objects with `name`, `path` and `message`), each an empty list when there is nothing to report.

#### Scenario: Nothing to prune
- **WHEN** no expired short-lived branch exists and the user runs `sqlbranch branch prune --format json`
- **THEN** the command exits with code 0 and `removed`, `skipped` and `failed` are empty lists

### Requirement: Track the branch base
On a pool that uses format 2, `branch create` SHALL record the ID of the image's current version as the branch's base. The base stays recorded, whatever the branch's state, until a reset changes it.

#### Scenario: Create records the current version
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T090000000Z`, and the user runs `sqlbranch branch create dev2 --from shop --format json`
- **THEN** the command exits with code 0 and `branch.imageVersion` is "shop@20261201T090000000Z"

### Requirement: Plain reset refuses a removed or unknown base
On a pool that uses format 2, when the version a branch was created from was removed, or its base is unknown, `branch reset <name>` MUST exit 1 with `error.code` "image_not_found" before closing any connection, leave the branch unchanged, say that the version it was created from no longer exists, and name both fixes: `sqlbranch branch reset <name> --latest`, and `sqlbranch branch rm` plus `sqlbranch branch create`.

#### Scenario: Base removed and name reused
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T090000000Z`, shop was removed with `--force`, `sqlbranch image build shop --from-bak shop.bak` then published `shop@20261203T020000000Z`, and `dev1` has local writes and an open connection
- **THEN** `sqlbranch branch reset dev1` exits with code 1, `error.code` is "image_not_found", the message names `sqlbranch branch reset dev1 --latest`, `sqlbranch branch rm` and `sqlbranch branch create`, and `dev1` keeps its writes and its connection can commit a row

#### Scenario: Unknown base after the upgrade
- **WHEN** the clone mode is `thin` or `copy`, branch `old1` got an unknown base from `sqlbranch pool upgrade --yes`, and has local writes
- **THEN** `sqlbranch branch reset old1` exits with code 1, `error.code` is "image_not_found", the message names `old1`, `sqlbranch branch reset old1 --latest`, `sqlbranch branch rm` and `sqlbranch branch create`, and `old1` keeps its writes

### Requirement: Branch version output
`branch create` and `branch reset` SHALL add `imageVersion` to their JSON `branch` object, and each `branch list` row SHALL add `imageVersion`: the base version ID on a pool that uses format 2; null for an unknown base, a base removed before the upgrade, or a pool that uses format 1. On format 2, `imageRemoved` SHALL be true when the base version no longer exists, also after the name was used again. Text output SHALL show the same.

#### Scenario: Removed base in JSON
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261119T020000000Z`, shop was then removed with `--force`, and no reset has occurred
- **THEN** `sqlbranch branch list --format json` exits 0 and the `dev1` row has `imageVersion` "shop@20261119T020000000Z", `imageRemoved` true and `state` "online"

#### Scenario: Removed base after the name was reused
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T090000000Z`, shop was removed with `--force`, and `sqlbranch image build shop --from-bak shop.bak` then published `shop@20261203T020000000Z`
- **THEN** `sqlbranch branch list --format json` exits 0 and the `dev1` row has `imageVersion` "shop@20261201T090000000Z" and `imageRemoved` true

#### Scenario: Image removed before the upgrade and name reused
- **WHEN** the clone mode is `thin` or `copy`, branch `pr-9` was created from crm on a format-1 pool, crm was removed with `--force`, `sqlbranch pool upgrade --yes` reported `pr-9` in `branches.removedBase`, and `sqlbranch image build crm --from-bak crm.bak` then published a new version
- **THEN** `sqlbranch branch list --format json` shows `pr-9` with `imageVersion` null and `imageRemoved` true, and `sqlbranch branch reset pr-9` exits with code 1 and `error.code` "image_not_found"

#### Scenario: List on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1, and `dev1` was created from shop
- **THEN** `sqlbranch branch list --format json` exits 0 and the `dev1` row has `imageVersion` null and `imageRemoved` false
- **AND** `sqlbranch branch create dev3 --from shop --format json` reports `branch.imageVersion` null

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

### Requirement: Snapshot a branch
`sqlbranch branch snapshot <branch> --as <image>` SHALL seal the data of the branch as a new image with the given name, and SHALL leave the branch online with its data. Later changes in the branch MUST NOT change the image.

#### Scenario: Save a state and branch from it
- **WHEN** the clone mode is `thin` or `copy`, branch `dev1` of image `shop` got a new table `dbo.extra` with 3 rows, and the user runs `sqlbranch branch snapshot dev1 --as shop-extra`
- **THEN** the command exits with code 0 and `sqlbranch image list` shows `shop-extra`
- **AND** after the 3 rows are deleted in `dev1`, a branch created with `sqlbranch branch create dev2 --from shop-extra` has 3 rows in `dbo.extra`, and `DBCC CHECKDB` on `dev2` reports no errors

#### Scenario: Snapshot on each pool format
- **WHEN** the clone mode is `thin` or `copy` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`, once on a pool that uses format 1 and once on one that uses format 2, publishing at 2026-12-26T10:00:00.000Z (tested with a fake clock)
- **THEN** both exit with code 0, and `image.version` is null on format 1 and "base1@20261226T100000000Z" on format 2

### Requirement: A snapshot holds one moment in time
A snapshot SHALL hold every transaction of the branch whose commit was durable before the pause, and nothing of a transaction that was open. It may miss commits made with delayed durability shortly before the pause.

#### Scenario: Durable commit and open transaction
- **WHEN** the clone mode is `thin` or `copy`, row 6 of `dbo.t` in `dev1` was committed with full durability, a client inserted row 7 and has not committed, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, and a branch created from `base1` has row 6 and not row 7
- **AND** the client can then commit, and `dev1` has rows 6 and 7

#### Scenario: Snapshot under load
- **WHEN** the clone mode is `thin` or `copy`, 8 connections with no command timeout each insert the same id into `dbo.pair1` and `dbo.pair2` of `dev1`, on two data files, in one transaction in a loop, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, and a branch created from `base1` has the same ids in both tables and `DBCC CHECKDB` on it reports no errors

#### Scenario: Large open transaction
- **WHEN** the clone mode is `thin` or `copy`, an open transaction in `dev1` has written at least 300 MB of log, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0, nothing of that transaction is in a branch created from `base1`, and the transaction can then commit in `dev1`

### Requirement: The source branch stays in use
`branch snapshot` MUST NOT close connections to the branch or roll back its transactions. It SHALL pause writes only while files are cloned. Reads SHALL keep SQL Server's normal isolation and locking: they go on, except one that has to write or that needs a row a waiting write has locked.

#### Scenario: Connections survive
- **WHEN** the clone mode is `thin` or `copy`, 8 connections with no command timeout write to `dev1` in a loop, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0 and all 8 connections go on without an error

#### Scenario: Reads during the pause
- **WHEN** the clone mode is `copy`, `dev1` has READ_COMMITTED_SNAPSHOT off and is paused, an update of row 5 of `dbo.t` waits and `sys.dm_tran_locks` shows its exclusive lock on that row only, and two other connections read row 5 and row 6 under READ COMMITTED
- **THEN** the read of row 6 returns before the pause ends, and the read of row 5 returns after it

#### Scenario: Backups of the branch
- **WHEN** the clone mode is `thin` or `copy`, `dev1` is in FULL recovery, a full backup of it was made, and `sqlbranch branch snapshot dev1 --as base1` exits with code 0
- **THEN** `msdb.dbo.backupset` has no new row for `dev1`, `dev1` is still in FULL recovery, and a differential backup made afterwards restores on top of the full backup

### Requirement: The pause has a limit
Without help from the client, the engine SHALL end the pause when it has lasted the limit after `ALTER DATABASE` returned: 30 s for a `thin` clone; in `copy` mode the file size at 10 MiB/s, at least 60 s. A trigger enabled, or a notification created, after the check can delay that statement, so this is no absolute maximum. At the limit the command MUST discard the copy and exit 1 with "operation_failed". The message SHALL name size and limit, and in `copy` mode the thin pool as a way out.

#### Scenario: Client stopped
- **WHEN** the clone mode is `copy`, the files of `dev1` are 100 MiB, and the client of `sqlbranch branch snapshot dev1 --as base1` is stopped with SIGSTOP during the pause while a write waits
- **THEN** the write finishes at most 70 seconds after the pause began
- **AND** while the client is stopped, `sqlbranch branch reset dev1` exits with code 1, and `sqlbranch status` shows the build as in progress
- **AND** after SIGCONT the command exits with code 1, `sqlbranch image list` does not show `base1`, and `sqlbranch branch reset dev1` exits with code 0

#### Scenario: Limits
- **WHEN** the limit is computed (tested with a fake connector) for a thin clone of 500 GiB, a copy of 100 MiB and a copy of 10 GiB
- **THEN** the batch sent to the engine has the limits 30, 60 and 1024 seconds

#### Scenario: Client goes on after the limit
- **WHEN** the client is stopped before it saw that `dev1` is paused, and goes on after the limit has passed (tested with a fake connector)
- **THEN** the command stops waiting, exits with code 1 with `error.code` "operation_failed", copies no file, and `sqlbranch branch reset dev1` exits with code 0 afterwards

### Requirement: A stalled pause is ended by the client
The command SHALL end its own pausing session when it has not ended 10 s after its release, or 10 s after the limit counted from just before the pause was requested, whichever is first. It MUST check session id and login time first and MUST NOT end a session with another login time. It MUST then discard the copy, exit 1 with "operation_failed", and MUST NOT name a trigger as the certain cause.

#### Scenario: Trigger enabled after the check
- **WHEN** the clone mode is `thin`, a server trigger for `ALTER_DATABASE` that writes to a table in `dev1` is enabled after the first check and before the pause (tested with a step injected there), the client keeps running, and a write to `dev1` waits
- **THEN** the write finishes at most 45 seconds after the pause was requested, the command exits with code 1 with `error.code` "operation_failed", and `base1` is not created

#### Scenario: Trigger enabled after the check, and the client stopped
- **WHEN** the same trigger is enabled after the first check, and the client is stopped with SIGSTOP before the limit
- **THEN** writes to `dev1` stay blocked while the client is stopped, and `sys.dm_server_suspend_status` names the pausing session
- **AND** a write works after `KILL` of that session, after `sqlbranch engine stop` and `sqlbranch engine start`, or after SIGCONT, when the command ends the session and exits with code 1
- **AND** disabling the trigger alone does not let a write through

#### Scenario: Session id used again
- **WHEN** the pausing session is gone and its id belongs to a session with another login time (tested with a fake connector)
- **THEN** no session is ended, and the command exits with code 1

### Requirement: The pause of another session is left alone
`branch snapshot` MUST NOT end a pause that another session made. When the branch is already paused, a backup of it runs, or its own pause was ended by another session, it MUST discard any copy and exit 1 with `error.code` "operation_failed".

#### Scenario: Already paused, or a backup runs
- **WHEN** another session holds a pause of `dev1`, or runs a `BACKUP` of it, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "operation_failed", and the command does not wait for the limit
- **AND** for a pause, the message names the pausing session and says to check that it is a stuck SqlBranch snapshot and not a backup before `KILL`
- **AND** for a backup, the message is "SQL Server refused to pause branch dev1 (error 5069). A backup or another ALTER DATABASE of it is probably running."
- **AND** the other pause or backup goes on

#### Scenario: Pause replaced by another session
- **WHEN** the clone mode is `thin` or `copy`, and during the copy another session ends the pause of `dev1` and starts its own (tested with a fault injected during the copy)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the other session still holds its pause, and `base1` is not created

#### Scenario: Reply lost
- **WHEN** the connection that paused `dev1` is lost before the command got its answer (tested with a fake connector)
- **THEN** the command exits with code 1, no statement that ends a pause was sent, and `base1` is not created

### Requirement: Changes at the start of a snapshot are noticed
`branch snapshot` SHALL read the files, filegroups, state and identity of the database again during the pause, and MUST exit 1 with `error.code` "operation_failed" when they differ from its first check. It MUST NOT attach, change or delete a file outside its own build folder.

#### Scenario: Data file added in between
- **WHEN** the clone mode is `thin` or `copy`, and `ALTER DATABASE dev1 ADD FILE` adds `late.ndf` after the first check and before the pause (tested with a step injected there)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the message says that `dev1` changed and to run the command again, and `base1` is not created
- **AND** `dev1` is online and `late.ndf` is still in its data folder

#### Scenario: Attached path outside the build folder
- **WHEN** the temporary database reports a file in `/pool/branches/dev1/data` after its attach (tested with a fake connector)
- **THEN** the command exits with code 1, the temporary database is detached and not dropped, and no file in that folder is deleted

### Requirement: Copy mode says that writes wait
When files are copied in full, `branch snapshot` SHALL say on standard error, before the pause: the size, that writes to the branch wait, the copy limit in seconds, and that clients with a shorter command timeout, often 30 seconds, can fail. It MUST NOT present the copy limit as the longest possible pause.

#### Scenario: Notice in copy mode
- **WHEN** the clone mode is `copy`, the files of `dev1` are 10 GiB, and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`
- **THEN** standard error contains "dev1", "10 GiB", "copy limit", "1024 s" and "30 s", and standard output is one JSON document
- **AND** in clone mode `thin` standard error has no such notice

### Requirement: A failed snapshot leaves the branch working
When `branch snapshot` fails or is cancelled after it began to create the image, writes to the branch SHALL resume, durable commits SHALL be kept, and the command SHALL remove only what it created itself and exit 1. If it cannot remove something, the message SHALL name it and `status` SHALL list it as `build_folder` or `build_database` and exit 1.

#### Scenario: Pool fills up
- **WHEN** the pool runs out of space, once while the files of `dev1` are copied (clone mode `copy`) and once while the copy is attached (clone mode `thin`)
- **THEN** each command exits with code 1, `dev1` is online and not paused, `base1` does not exist, and `sqlbranch status` reports no mismatches
- **AND** once there is free space, a row can be inserted into `dev1`

#### Scenario: Cancelled with Ctrl+C
- **WHEN** the clone mode is `copy` and the user presses Ctrl+C while the files of `dev1` are copied
- **THEN** the command exits with code 1, its message says that it was cancelled, a row can be inserted into `dev1`, `base1` does not exist, and `sqlbranch status` reports no mismatches

#### Scenario: Cancelled between two files
- **WHEN** the user presses Ctrl+C after the first of two files is copied, and the copy still ends with exit code 0 (tested with a fake runtime)
- **THEN** the command exits with code 1, its message says that it was cancelled, the pause ends before the copy is stopped, and `base1` does not exist

#### Scenario: Cleanup fails too
- **WHEN** the copy fails and its build folder `/pool/build/7f3a` cannot be deleted (tested with a fake runtime)
- **THEN** the command exits with code 1, the message names the first failure and `/pool/build/7f3a`, and `sqlbranch status` exits with code 1 and lists it as `build_folder`

### Requirement: A killed client or engine needs no repair of the branch
When the client of `branch snapshot` is killed, or the engine is stopped or killed, the branch SHALL be online and writable with no repair command (after `engine start` in the second case) and SHALL keep its durable commits. The one exception is a pause blocked by a server trigger or event notification that appeared after the check: then the engine has to be stopped and started, or the pausing session ended with `KILL`. `status` SHALL list what the command left, as for a killed build.

#### Scenario: Client killed during the copy
- **WHEN** the clone mode is `copy` and the client is killed while the files of `dev1` are copied
- **THEN** a row can be inserted into `dev1` within 10 seconds
- **AND** `sqlbranch image list` does not show `base1`, and `sqlbranch status` exits with code 1 and lists the build folder

#### Scenario: Engine stopped or killed during the copy
- **WHEN** the clone mode is `copy`, a row was committed in `dev1` with full durability, and during the copy the engine is stopped with `sqlbranch engine stop`, or its container is killed
- **THEN** after `sqlbranch engine start`, `dev1` is online, is not paused, has that row and accepts another one

### Requirement: Branches that cannot be snapshotted
Before pausing any writes, `branch snapshot` MUST exit 1 with "branch_not_found" when the source is not a branch SqlBranch created, and with "operation_failed" when it is broken, read-only, not ONLINE or not in MULTI_USER mode. The message SHALL name the branch and the reason.

#### Scenario: Not a branch
- **WHEN** a user created database `scratch` through the engine connection and runs `sqlbranch branch snapshot scratch --as base1`
- **THEN** the command exits with code 1, `error.code` is "branch_not_found", and `scratch` is unchanged

#### Scenario: Offline, read-only and single-user branches
- **WHEN** `dev1` was set OFFLINE, `dev2` READ_ONLY and `dev3` SINGLE_USER through the engine connection, and the user runs `sqlbranch branch snapshot` for each
- **THEN** each exits with code 1, `error.code` is "operation_failed", the message names the state, and all three keep it

### Requirement: Content that cannot be snapshotted
Before pausing any writes, `branch snapshot` MUST exit 1 with `error.code` "unsupported_feature" when the engine is older than SQL Server 2022, or when the branch has a FILESTREAM or memory-optimized filegroup, a database encryption key (TDE), or a file outside its own data folder. The message SHALL name the reason.

#### Scenario: SQL Server 2019 engine
- **WHEN** the engine runs SQL Server 2019 (tested with a fake connector) and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", and the message names SQL Server 2019 and `engineImage`

#### Scenario: Encrypted branch
- **WHEN** TDE was turned on in `dev1`, and once more after it was turned off again but the key is still there, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** each exits with code 1, `error.code` is "unsupported_feature", and the message names TDE

#### Scenario: File added elsewhere
- **WHEN** a user added the file `/var/opt/mssql/data/more.ndf` to `dev1` and runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `/var/opt/mssql/data/more.ndf`, and `/pool/build` has no new folder

### Requirement: Server triggers on ALTER DATABASE are refused
Before pausing any writes, `branch snapshot` MUST exit 1 with `error.code` "unsupported_feature" and name it when the engine has an enabled server-level DDL trigger for `ALTER_DATABASE`, or a server event notification for it that sends to a queue in the branch (its broker enabled), each also through an event group. Both can block the pause. Notifications with their queue elsewhere, or for other events, MUST NOT be refused.

#### Scenario: Audit trigger on the server
- **WHEN** a user created server trigger `audit_ddl` for `DDL_SERVER_LEVEL_EVENTS` and runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `audit_ddl`, and `dev1` was not paused
- **AND** after `DISABLE TRIGGER audit_ddl ON ALL SERVER` the same command exits with code 0

#### Scenario: Event notification with its queue in the branch
- **WHEN** server event notification `audit_events` for `DDL_SERVER_LEVEL_EVENTS` sends to a queue in `dev1`, named by the broker GUID of `dev1` or as `current database`, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 1, `error.code` is "unsupported_feature", the message names `audit_events`, and `dev1` was not paused

#### Scenario: Event notification elsewhere
- **WHEN** the server has an event notification for `ALTER_DATABASE` with its queue in another database, or one for another event with its queue in `dev1`, and no trigger as above, and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the command exits with code 0

### Requirement: Snapshot input is checked first
`branch snapshot` MUST exit 2 before any Docker command when `--as` is missing or when an image name breaks the name rules.

#### Scenario: Missing image name
- **WHEN** the user runs `sqlbranch branch snapshot dev1`
- **THEN** the command exits with code 2, `error.code` is "usage_error", it names `--as`, and no Docker command runs

#### Scenario: Version ID as the new name
- **WHEN** the user runs `sqlbranch branch snapshot dev1 --as shop@20261201T020000000Z`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs

### Requirement: One operation on a branch at a time
While `branch snapshot` clones a branch, a reset, removal or second snapshot of it MUST exit 1 with `error.code` "operation_failed" without waiting, and `branch prune` SHALL skip it. A snapshot that starts while a reset or removal of the branch runs MUST fail the same way.

#### Scenario: Reset during a snapshot
- **WHEN** the clone mode is `copy`, `sqlbranch branch snapshot dev1 --as base1` is copying files, and the user runs `sqlbranch branch reset dev1`
- **THEN** the reset exits with code 1, `error.code` is "operation_failed", and names `dev1`
- **AND** the snapshot exits with code 0

#### Scenario: Snapshot during a reset
- **WHEN** `sqlbranch branch reset dev1` holds the branch and the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** the snapshot exits with code 1, `error.code` is "operation_failed", and `dev1` was not paused

#### Scenario: Prune during a snapshot
- **WHEN** the clone mode is `copy`, short-lived branch `t-old` has expired, `sqlbranch branch snapshot t-old --as base1` is copying files, and the user runs `sqlbranch branch prune --format json`
- **THEN** the prune exits with code 0 and `skipped` contains `t-old`

### Requirement: Snapshot output
With `--format json`, `branch snapshot` SHALL print `image` with the fields of `image build`, and `branch.name` with the source. `--quiet` SHALL print the image name. The text output SHALL name branch and image, and say in one line that data added to the branch, masked or not, is now in the image and that no post-build scripts ran.

#### Scenario: Snapshot in JSON
- **WHEN** the clone mode is `thin` and the user runs `sqlbranch branch snapshot dev1 --as base1 --format json`
- **THEN** the command exits with code 0, `schemaVersion` is 1, `command` is "branch snapshot", `branch.name` is "dev1", `image.name` is "base1" and `image.cloneMode` is "thin"

#### Scenario: Snapshot as text
- **WHEN** the user runs `sqlbranch branch snapshot dev1 --as base1`
- **THEN** standard output contains "Image base1 is a snapshot of branch dev1." and one line with "masked" and "post-build scripts"
