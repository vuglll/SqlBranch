## MODIFIED Requirements

### Requirement: Image names are unique
A build or import with the name of an existing image MUST fail without changing the pool. On a pool that uses format 2, a name exists when the image catalog lists a current version of it, or when an image of that name written by an older client is present. The only exception is a backup, backup URL or scripts build, or an import, with `--replace` on a pool that uses format 2.

#### Scenario: Name already used
- **WHEN** image `shop` exists and the user runs `sqlbranch image build shop --from-bak other.bak`
- **THEN** the command exits with code 1 and says the image already exists
- **AND** the existing image is unchanged

#### Scenario: Name already used on a format-2 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has version `shop@20261201T090000000Z`, and the user runs `sqlbranch image build shop --from-scripts db`
- **THEN** the command exits with code 1, `error.code` is "image_exists", and `sqlbranch image list --format json` shows shop with `version` "shop@20261201T090000000Z"

#### Scenario: Name used by an image an older client wrote
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and image `crm` was written in the 0.2.2 layout after the upgrade (tested by writing its files directly)
- **THEN** `sqlbranch image build crm --from-bak crm.bak` exits with code 1, `error.code` is "image_exists", and crm's files are unchanged

#### Scenario: Publish a replacement
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has one version `shop@20261201T020000000Z`, and `sqlbranch image build shop --from-bak next.bak --replace --format json` publishes at 2026-12-02T02:00:00.000Z (tested with a fake clock)
- **THEN** the command exits with code 0 and `image.version` is "shop@20261202T020000000Z"
- **AND** `sqlbranch image list --versions --format json` lists both versions, with only `shop@20261202T020000000Z` having `current` true

### Requirement: Failed builds leave nothing behind
When a build fails at any step, from a backup or from scripts, SqlBranch SHALL remove the temporary database, the build's login and all files the build created, except files a script placed outside the build folder, which it SHALL leave in place and name. A replacement that fails before publication MUST leave the previously current version current and its branches intact.

#### Scenario: Restore fails halfway
- **WHEN** the clone mode is `thin` or `copy` and a build fails during restore because the pool runs out of space
- **THEN** the command exits with code 1
- **AND** `sqlbranch image list` does not show the image
- **AND** `sqlbranch status` exits with code 0 and reports no mismatches

#### Scenario: Pool fills up during a script build
- **WHEN** the clone mode is `copy` and the pool runs out of space while `002_seed.sql` of `sqlbranch image build shopdev --from-scripts db` inserts rows
- **THEN** the command exits with code 1 and names `002_seed.sql`
- **AND** `sqlbranch image list` does not show `shopdev`
- **AND** `sqlbranch status` exits with code 0 and reports no mismatches

#### Scenario: Masking fails before publication
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, branch `dev1` was created from `shop@20261201T020000000Z`, and `sqlbranch image build shop --from-bak next.bak --replace --post-script mask.sql` fails in `mask.sql`
- **THEN** the command exits with code 1 and `error.code` is "script_failed"
- **AND** `sqlbranch image list --versions` lists only `shop@20261201T020000000Z`, `dev1` can commit a row, and `sqlbranch status` exits with code 0

### Requirement: Remove an image
`sqlbranch image rm <name>` SHALL remove the image's files and manifest, and MUST NOT delete or change any branch file. On a pool that uses format 2 it SHALL remove the name, with every retained version, from the image catalog, and its JSON `image.versions` SHALL list the removed version IDs, newest first. On a pool that uses format 1, and for an image written in the format-1 layout that no command has adopted yet, `image.versions` SHALL be [].

#### Scenario: Unused image
- **WHEN** the clone mode is `thin` or `copy`, image `crm` has no branches, and the user runs `sqlbranch image rm crm`
- **THEN** the command exits with code 0 and `sqlbranch image list` no longer shows `crm`

#### Scenario: Unknown image for rm
- **WHEN** the user runs `sqlbranch image rm nope`
- **THEN** the command exits with code 1 and `error.code` is "image_not_found"

#### Scenario: Remove on a format-2 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm has version `crm@20261201T090000000Z` and no branches, and the user runs `sqlbranch image rm crm --format json`
- **THEN** the command exits with code 0, `image.versions` is ["crm@20261201T090000000Z"], and `sqlbranch image list` no longer shows crm

#### Scenario: Remove on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1, crm has no branches, and the user runs `sqlbranch image rm crm --format json`
- **THEN** the command exits with code 0 and `image.versions` is []

#### Scenario: Remove an image not adopted yet
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, image `crm` was written in the 0.2.2 layout after the upgrade (tested by writing its files directly) and has no branches, and the user runs `sqlbranch image rm crm --format json`
- **THEN** the command exits with code 0, `image.versions` is [], and `sqlbranch image list` no longer shows crm

#### Scenario: Unused image with two versions
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has versions `shop@20261201T020000000Z` and `shop@20261202T020000000Z` and no branches, and the user runs `sqlbranch image rm shop --format json`
- **THEN** the command exits with code 0 and `image.versions` is ["shop@20261202T020000000Z", "shop@20261201T020000000Z"]
- **AND** `sqlbranch image list` no longer shows shop

#### Scenario: Branch on an older version blocks removal
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has two versions and only `dev1`, created from the older one, uses shop, and the user runs `sqlbranch image rm shop`
- **THEN** the command exits with code 1, `error.code` is "image_in_use", the message names `dev1` and `--force`, and `sqlbranch image list --versions` still lists both versions

### Requirement: Imported image names are unique
`image import` without `--replace` MUST NOT replace an existing image. When the target name is taken, it SHALL exit with code 1 and `error.code` "image_exists" before writing any file, naming `--as` and `--replace`; on a pool that uses format 1 it SHALL say that `--replace` needs `sqlbranch pool upgrade --yes` first. An import and a build or another import of the same name at the same time SHALL leave exactly one of them succeeding.

#### Scenario: Name already used on import
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, image `shop` exists, and the user runs `sqlbranch image import shop.sbimg`
- **THEN** the command exits with code 1, `error.code` is "image_exists", the message names `--as` and `--replace`, and image `shop` is unchanged

#### Scenario: Name already used on import on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1, image `shop` exists, and the user runs `sqlbranch image import shop.sbimg`
- **THEN** the command exits with code 1, `error.code` is "image_exists", the message names `--as` and says that `--replace` needs `sqlbranch pool upgrade --yes` first, and image `shop` is unchanged

#### Scenario: Import and build of one name at once
- **WHEN** the clone mode is `copy` and `sqlbranch image import shop.sbimg --as crm` and `sqlbranch image build crm --from-bak crm.bak` run at the same moment
- **THEN** one exits with code 0 and the other with code 1, and `sqlbranch status` exits with code 0

### Requirement: Builds and imports publish versions on a format-2 pool
On a pool that uses format 2, every `image build` source (backup file, backup URL, scripts, BACPAC) and `image import` for a name that has no version SHALL publish the new image as the first version of its name, with a version ID, and only after the image is sealed. A backup, backup URL or scripts build or an import with `--replace` SHALL publish it as the name's new current version. A failed build or import MUST NOT add a version.

#### Scenario: Script build on a format-2 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and `sqlbranch image build shopdev --from-scripts db` publishes at 2026-12-02T02:00:00.000Z (tested with a fake clock)
- **THEN** the command exits with code 0, `sqlbranch image list --format json` shows shopdev with `version` "shopdev@20261202T020000000Z", and `sqlbranch branch create d1 --from shopdev` exits 0

#### Scenario: BACPAC build and import on a format-2 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and the user runs `sqlbranch image build sales --from-bacpac sales.bacpac` and `sqlbranch image import shop.sbimg --as shop3`
- **THEN** both exit with code 0 and `sqlbranch image list --format json` shows sales and shop3, each with a non-null `version`

#### Scenario: Failed build on a format-2 pool
- **WHEN** the clone mode is `copy`, the pool uses format 2, and `sqlbranch image build shopdev --from-scripts db` fails in `002_seed.sql`
- **THEN** the command exits with code 1, `sqlbranch image list` does not show shopdev, and `sqlbranch status` exits with code 0

#### Scenario: Replacement from each source
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, images `a`, `b` and `c` each have one version, and the user runs `sqlbranch image build a --from-bak a2.bak --replace`, `sqlbranch image build b --from-scripts db2 --replace` and `sqlbranch image import c2.sbimg --as c --replace`
- **THEN** each exits with code 0, and `sqlbranch image list --versions --format json` lists two versions of each name, with the newer one current and holding the new source's rows

### Requirement: Unreadable image catalog
On a pool that uses format 2, an image whose `catalog.json` cannot be parsed SHALL still be listed, with `version` null and `catalogReadable` false, and `status` SHALL report it as a mismatch. `image rm` SHALL remove it and keep the name's high-water mark. `image prune` SHALL skip it (`catalog_unreadable`, exit 0); `image list --versions` SHALL list it. Every other command that uses the name MUST exit 1 with `error.code` "operation_failed", name `sqlbranch image rm <name>`, and change nothing.

#### Scenario: Catalog flag on readable catalogs
- **WHEN** the pool uses format 2 with readable catalogs, or uses format 1, and the user runs `sqlbranch image list --format json`
- **THEN** every row has `catalogReadable` true on format 2 and null on format 1

#### Scenario: List an image with an unreadable catalog
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and the `catalog.json` of image crm holds invalid JSON (tested by writing it directly)
- **THEN** `sqlbranch image list --format json` exits with code 0 and shows crm with `version` null and `catalogReadable` false, the text output marks crm "catalog unreadable", and `sqlbranch status` exits with code 1 and names `sqlbranch image rm crm`

#### Scenario: Remove an image with an unreadable catalog
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm has an unreadable catalog and no branches, and the user runs `sqlbranch image rm crm --format json`
- **THEN** the command exits with code 0, `image.versions` is [], `sqlbranch image list` no longer shows crm, and a later build of crm gets a version ID above crm's high-water mark

#### Scenario: Use an image with an unreadable catalog
- **WHEN** the pool uses format 2, crm has an unreadable catalog, and the user runs `sqlbranch branch create d1 --from crm` or `sqlbranch image export crm --to crm.sbimg`
- **THEN** each command exits with code 1, `error.code` is "operation_failed", the message names `sqlbranch image rm crm`, and no file in the pool changes


#### Scenario: Version list shows an unreadable catalog
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm has an unreadable catalog, and the user runs `sqlbranch image list --versions --format json`
- **THEN** the command exits 0 and `versions` contains one crm row with `version` null, `current` false and `catalogReadable` false

#### Scenario: Prune skips an unreadable catalog
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm is the only image and has an unreadable catalog, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits 0, `removed` is [], `skipped` is [{"image":"crm","version":null,"reason":"catalog_unreadable"}], and crm's files are unchanged

## ADDED Requirements

### Requirement: Replace creates the name when it is absent
On a pool that uses format 2, a backup, backup URL or scripts build, or an import, with `--replace` for a name that does not exist SHALL publish the name's first version, the same as without `--replace`.

#### Scenario: First night
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, no image `shop` exists, and `sqlbranch image build shop --from-scripts db --replace` runs at 2026-12-01T02:00:00.000Z (tested with a fake clock)
- **THEN** the command exits with code 0
- **AND** `sqlbranch image list --versions --format json` lists one version, `shop@20261201T020000000Z`, with `current` true and `branches` 0

### Requirement: Replace an image written by an older client
On a pool that uses format 2, a replacement of a name whose image an older client wrote after the upgrade SHALL first keep that image as the name's first version, then publish the new version as current.

#### Scenario: Replace a legacy image
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, image `crm` was written in the 0.2.2 layout after the upgrade (tested by writing its files directly), branch `c1` was created from it, and `sqlbranch image build crm --from-bak crm2.bak --replace` publishes at 2026-12-02T02:00:00.000Z (tested with a fake clock)
- **THEN** the command exits with code 0, `sqlbranch image list --versions --format json` lists two versions of crm with `crm@20261202T020000000Z` current, and `sqlbranch branch reset c1` exits 0 with the rows of the older version

### Requirement: Replace an image on import
On a pool that uses format 2, `image import <archive> --replace` SHALL verify the archive with every existing import check and then publish it as a new current version of the target name. Existing versions and their branches MUST stay unchanged. A failed replacement import MUST leave the previously current version current.

#### Scenario: Replace an occupied import name
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, and the user runs `sqlbranch image import nightly.sbimg --as shop --replace --format json` at 2026-12-02T07:00:00.000Z with a valid archive (tested with a fake clock)
- **THEN** the command exits with code 0 and `image.version` is "shop@20261202T070000000Z"
- **AND** a new branch of shop reads the archive's rows, and `sqlbranch branch reset dev1` exits 0 and restores the rows of `shop@20261201T020000000Z`

#### Scenario: Replacement archive fails verification
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has only `shop@20261201T020000000Z`, and a file in `nightly.sbimg` fails its SHA-256 check during `sqlbranch image import nightly.sbimg --as shop --replace`
- **THEN** the command exits with code 1 and `error.code` is "archive_corrupt"
- **AND** `sqlbranch image list --versions` lists only `shop@20261201T020000000Z`, and `sqlbranch status` exits with code 0

#### Scenario: Same archive imported twice
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and `sqlbranch image import nightly.sbimg --as shop --replace` runs twice
- **THEN** both exit with code 0 and `sqlbranch image list --versions` lists two more versions of shop than before

### Requirement: The current version stays usable during a replacement
While a replacement build or import runs, the previously current version SHALL stay current and usable for new branches until the new version is published. Branches already attached MUST keep reading and committing throughout.

#### Scenario: Branch in use during masking
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` holds an open connection, and a replacement of shop is paused inside its post-build script (tested with a barrier in the script)
- **THEN** `dev1` can read and commit a row during the pause
- **AND** `sqlbranch branch create dev2 --from shop` during the pause exits 0 and `dev2` reads the old rows

### Requirement: Publication switches versions in one step
A replacement SHALL make the new version current only after restore, every script, sealing and build cleanup have succeeded, and in one step: no command SHALL ever see a mix of old and new files under one version. Existing branches MUST stay on the versions they were created from. Versions SHALL be ordered by publication time, the order of their IDs.

#### Scenario: Create after publication
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `dev1` was created from `shop@20261201T020000000Z`, and `sqlbranch image build shop --from-bak next.bak --replace` exits 0 with version `shop@20261202T020000000Z`
- **THEN** `sqlbranch branch create dev2 --from shop` exits 0 and `dev2` reads only the rows of `next.bak`
- **AND** `dev1` still reads its own rows and `sqlbranch branch list --format json` shows it with `imageVersion` "shop@20261201T020000000Z"

### Requirement: Failed publication keeps the previous version
When a replacement fails or is cancelled after sealing and before publication, it MUST exit with a non-zero code, remove its unpublished version and leave the previous version current. If removing it fails, the command SHALL name the leftover path and `status` SHALL list it.

#### Scenario: Publication fails
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and writing the catalog that publishes a sealed second version of shop fails (tested with a fake runtime)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", `sqlbranch status` exits with code 0, and a new branch of shop reads the first version's rows

#### Scenario: Crash leaves a sealed build
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T020000000Z`, and the replacement client is killed after sealing in build `b42` but before moving the sealed files
- **THEN** `sqlbranch branch create dev2 --from shop --format json` exits 0 with `branch.imageVersion` "shop@20261201T020000000Z", and `sqlbranch status` exits 1 and lists build leftover `/pool/build/b42`

#### Scenario: Crash leaves an unpublished version
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T020000000Z`, and the replacement client is killed after moving `shop@20261202T020000000Z` into its version folder but before the catalog rename
- **THEN** `sqlbranch branch create dev2 --from shop --format json` exits 0 with `branch.imageVersion` "shop@20261201T020000000Z", and `sqlbranch status --format json` exits 1 and lists an `unpublished_version` mismatch naming shop and `/pool/images/shop/versions/shop@20261202T020000000Z`

### Requirement: A failure after publication keeps the new version
When a replacement fails after the new version was published, for example while removing its build folder, it MUST exit 1 with `error.code` "operation_failed", name the published version ID and the leftover, and keep the new version current. `status` SHALL list the leftover.

#### Scenario: Cleanup fails after publication
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and removing the build folder fails after `sqlbranch image build shop --from-bak next.bak --replace` published `shop@20261202T020000000Z` (tested with a fake runtime)
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the message names `shop@20261202T020000000Z` and the leftover path, `sqlbranch image list --format json` shows shop with `version` "shop@20261202T020000000Z", and `sqlbranch status` exits with code 1 and lists the leftover

### Requirement: Overlapping replacements of one name
When two replacement builds or imports of the same name overlap, exactly one SHALL publish and exit 0. The other MUST exit 1 with `error.code` "image_exists", say that another build or import of the name is running, publish nothing and remove what it created.

#### Scenario: Overlapping replacements
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has 1 version, and two `sqlbranch image build shop --from-bak next.bak --replace` commands overlap before either publishes
- **THEN** one exits with code 0 and the other with code 1 and `error.code` "image_exists"
- **AND** `sqlbranch image list --versions` lists 2 versions of shop, and `sqlbranch status` exits with code 0

### Requirement: Publication waits for branch operations
Before publishing, a replacement build or import SHALL wait for creates and resets of the same name that are already running, for at most the `publishWait` setting (default 10 minutes), counted from the start of this wait. While it waits it SHALL print a progress line on standard error that names the image.

#### Scenario: A reset finishes within the wait
- **WHEN** the clone mode is `copy`, the pool uses format 2, `publishWait` is `10m`, and a reset of `dev1` from shop is still running for 2 minutes after a replacement of shop is ready to publish (tested with a fake clock)
- **THEN** standard error says the build is waiting for operations on image shop, and the build exits 0 after the reset finishes

### Requirement: A waiting publication does not block new branch operations
While a replacement build or import waits to publish, a `branch create` or `branch reset` of the same name that starts SHALL NOT wait for the publication: it SHALL use the version that is current when it starts and run to completion.

#### Scenario: Create arrives while a publisher waits
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T020000000Z`, a reset of `dev1` holds shop, and a replacement of shop is waiting to publish
- **THEN** `sqlbranch branch create dev9 --from shop --format json` started during the wait exits 0 without waiting for the publication, with `branch.imageVersion` "shop@20261201T020000000Z"
- **AND** the replacement publishes after the reset and the create both finish

### Requirement: Publication wait timeout
When the `publishWait` time runs out before running creates and resets of the name finish, a replacement build or import MUST exit 1 with `error.code` "catalog_busy", publish nothing, remove its unpublished version and leave the previous version current.

#### Scenario: Reset holds the image through the deadline
- **WHEN** the clone mode is `copy`, the pool uses format 2, `publishWait` is `10m`, and a reset of `dev1` keeps running for 11 minutes after a replacement of shop is ready to publish (tested with a fake clock)
- **THEN** the build exits with code 1 at the 10-minute mark and `error.code` is "catalog_busy"
- **AND** `sqlbranch image list --versions` lists only the previous version, and `sqlbranch status` exits 0 once the reset ends

### Requirement: Space checks on refresh
A replacement SHALL use first-build space checks, counting retained versions as used. A failed pool-space check MUST exit 1 `pool_full` with available and known required bytes. Outer-disk exhaustion during loop-xfs restore MUST exit 1 `operation_failed` with the engine write error. Post-script growth that fills the pool MUST exit 1 `script_failed`. Each failure MUST remove staged files and preserve retained versions and the current ID. No command SHALL prune to make room.

#### Scenario: Too little space for the restore
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop exists, the pool has 40 GiB free, and `sqlbranch image build shop --from-bak shop.bak --replace` stages a 20 GiB local backup whose database needs 50 GiB
- **THEN** the command exits with code 1, `error.code` is "pool_full", and the message names 50 GiB needed and 20 GiB available
- **AND** the staged backup is removed and `sqlbranch image list --versions` lists only the previous version

#### Scenario: Outer disk fills during restore
- **WHEN** shop has two retained versions on a format-2 loop-xfs pool, the pool-space check passes, and the backing disk fills during restore by `sqlbranch image build shop --from-bak next.bak --replace --format json`
- **THEN** the build exits 1 with `error.code` "operation_failed" and the engine's write error
- **AND** after backing space is freed, both versions have their original checksums, the same version is current, a branch of shop reads its rows and `sqlbranch status` exits 0

### Requirement: Replace and versions flags take no value
`--replace` on `image build` and `image import`, and `--versions` on `image list`, MUST be given without a value and at most once. A value such as `--replace=yes` or `--replace true`, or a repeated flag, MUST exit 2 with `error.code` "usage_error" before any Docker command.

#### Scenario: Value on replace
- **WHEN** the user runs, in turn, `sqlbranch image build shop --from-scripts db --replace=yes`, `sqlbranch image import shop.sbimg --replace true` and `sqlbranch image build shop --from-scripts db --replace --replace`
- **THEN** each exits with code 2, `error.code` is "usage_error", it names `--replace`, and no Docker command runs

#### Scenario: Value on versions
- **WHEN** the user runs `sqlbranch image list --versions=yes`
- **THEN** the command exits with code 2, `error.code` is "usage_error", it names `--versions`, and no Docker command runs

### Requirement: Replacement builds keep every build input check
A build or import with `--replace` MUST apply every input check of the same command without `--replace`, with the same exit codes and error codes, before any Docker command.

#### Scenario: Invalid replacement name
- **WHEN** the user runs `sqlbranch image build "Shop DB" --from-scripts db --replace`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs

#### Scenario: Missing replacement source
- **WHEN** the user runs `sqlbranch image build shop --replace`
- **THEN** the command exits with code 2, `error.code` is "usage_error", and no Docker command runs

#### Scenario: Conflicting replacement sources
- **WHEN** the user runs `sqlbranch image build shop --replace --from-scripts db --from-bak shop.bak`
- **THEN** the command exits with code 2, `error.code` is "usage_error", and no Docker command runs

#### Scenario: Version ID as replacement target
- **WHEN** the user runs `sqlbranch image import shop.sbimg --as shop@20261201T020000000Z --replace`
- **THEN** the command exits with code 2, `error.code` is "invalid_name", and no Docker command runs

### Requirement: BACPAC builds cannot replace
`image build --from-bacpac` with `--replace` MUST exit 2 with `error.code` "usage_error" before any Docker command, download or SqlPackage run, and the message SHALL say that BACPAC builds cannot replace an image.

#### Scenario: BACPAC replacement is unsupported
- **WHEN** the user runs `sqlbranch image build shop --from-bacpac shop.bacpac --replace`
- **THEN** the command exits with code 2 and `error.code` is "usage_error", with zero Docker commands, downloads and SqlPackage runs

### Requirement: Refresh keeps secrets private
Replacement builds and imports, prune and the documented scheduler examples MUST keep the engine password, the build login password and storage secrets out of text and JSON output, errors, manifests, logs and the arguments of every process SqlBranch starts. URL builds SHALL take secrets only from the existing secret sources.

#### Scenario: Pasted signed URL
- **WHEN** the user runs `sqlbranch image build shop --replace --from-bak "https://acme.blob.core.windows.net/backups/shop.bak?sv=2024&sig=sentinel"`
- **THEN** the command exits with code 2 before any Docker command and neither output stream contains `sentinel`

#### Scenario: Authenticated restore fails
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `SQLBRANCH_S3_SECRET_ACCESS_KEY` is `sentinel-s3`, and a replacement from an `s3://` URL fails during restore
- **THEN** the command exits with code 1 and no output stream, log, error, manifest or recorded child argument contains `sentinel-s3`

### Requirement: List image versions
On a pool that uses format 2, `sqlbranch image list --versions` SHALL list every retained version, names in ordinal order and newest first within a name, with its ID, whether it is current, its size in bytes (the sum of its sealed file lengths) and the number of branches whose recorded base it is, broken and expired branches included. It SHALL change nothing in the pool.

#### Scenario: Two versions of shop
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, one branch was created from `shop@20261201T020000000Z` and two from the current `shop@20261202T020000000Z`, and the user runs `sqlbranch image list --versions`
- **THEN** the command exits with code 0 and lists `shop@20261202T020000000Z` current with 2 branches, then `shop@20261201T020000000Z` with 1 branch

#### Scenario: Images without a readable version list
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, image `crm` was written in the 0.2.2 layout after the upgrade, and the catalog of image `old` holds invalid JSON (both tested by writing files directly), and the user runs `sqlbranch image list --versions --format json`
- **THEN** the command exits with code 0, crm has one row with `version` null and `current` true, old has one row with `version` null, `current` false and `catalogReadable` false, and no file in the pool changes

### Requirement: Version list JSON
With `--format json`, `image list --versions` SHALL return `versions`, an array of objects with `name`, `version` (null for an image not catalogued yet or with an unreadable catalog), `current` (boolean), `sizeBytes` (integer), `branches` (integer) and `catalogReadable` (boolean), in the listed order, with `schemaVersion` 1.

#### Scenario: List the first version in JSON
- **WHEN** the clone mode is `copy`, the pool uses format 2, shop was published at 2026-11-19T02:00:00.000Z with 8192 bytes of sealed files and no branches, and the user runs `sqlbranch image list --versions --format json`
- **THEN** the command exits 0 with `schemaVersion` 1 and `versions` equal to `[{"name":"shop","version":"shop@20261119T020000000Z","current":true,"sizeBytes":8192,"branches":0,"catalogReadable":true}]`

### Requirement: Ordinary list counts all versions
On a pool that uses format 2, `sqlbranch image list` SHALL show one row per image name, describing its current version, with a branch count summed across all its retained versions. `status` SHALL count image names, not versions.

#### Scenario: Ordinary list after a refresh
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, one branch was created from `shop@20261201T020000000Z` and two from the current `shop@20261202T020000000Z`
- **THEN** `sqlbranch image list` exits with code 0 and shows shop once with 3 branches, and `sqlbranch status --format json` reports `images` 1

### Requirement: Export reads the version current when it starts
On a pool that uses format 2, `image export <name>` SHALL write the version that is current when the export starts, even if a newer version is published or prune runs while it reads, and the archive MUST hold only that version's files. When it starts during a brief exclusive catalog hold it SHALL retry for up to 30 seconds, then exit 1 with `error.code` "catalog_busy" naming the image.

#### Scenario: Publication during an export
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop's current version is `shop@20261201T020000000Z`, `sqlbranch image export shop --to shop.sbimg` is paused after it started reading (tested with a barrier), and a replacement of shop then publishes `shop@20261202T020000000Z`
- **THEN** the export exits with code 0 and `sqlbranch image import shop.sbimg --as old1` then exits 0 with the rows of `shop@20261201T020000000Z`

#### Scenario: Export meets a brief catalog hold
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, a publication of shop holds its catalog exclusively for 2 seconds and makes `shop@20261202T020000000Z` current (tested with a fake runtime and a fake clock), and the user runs `sqlbranch image export shop --to shop.sbimg` during the hold
- **THEN** the export exits with code 0 and the archive holds the files of `shop@20261202T020000000Z`

#### Scenario: Export meets a long catalog hold
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `sqlbranch image rm shop --force` holds shop's catalog exclusively for 31 seconds (tested with a fake runtime and a fake clock), and the user runs `sqlbranch image export shop --to shop.sbimg` during the hold
- **THEN** the export exits with code 1 at the 30-second mark, `error.code` is "catalog_busy", the message names shop, and no file `shop.sbimg` is written

### Requirement: Prune keeps the newest versions and every base
On a pool that uses format 2, `sqlbranch image prune --keep <n>` SHALL, for every image name, keep the newest n versions, the current one included, plus every older version that is the recorded base of any branch (online, offline, broken or expired), with no cap. It SHALL remove every other version. Running it again with nothing to remove SHALL exit 0 with `removed` [].

#### Scenario: Referenced versions beyond retention
- **WHEN** the clone mode is `thin` or `copy`, shop has versions `shop@20261201T020000000Z`, `shop@20261202T020000000Z`, `shop@20261203T020000000Z` and `shop@20261204T020000000Z`, `dev1` was created from the first, crm has one version, and the user runs `sqlbranch image prune --keep 2 --format json`
- **THEN** the command exits with code 0 and `removed` is ["shop@20261202T020000000Z"], and `dev1` can still commit a row and reset to its base
- **AND** running the same command again exits with code 0 and `removed` is []

### Requirement: Branches without a known base keep no version
A branch with an unknown base, or whose image was removed before the pool upgrade, SHALL count as referencing no version: `image prune` SHALL keep nothing extra for it. Such a branch keeps its data. Prune SHALL adopt a legacy image and branch records before pruning that name, using the upgrade's binding rule against the retained first version, never a newer one.

#### Scenario: Legacy branch with an unknown base
- **WHEN** the clone mode is `thin` or `copy`, `pool upgrade` created `shop@20261201T090000000Z`, later refreshes added `shop@20261202T020000000Z` and `shop@20261203T020000000Z`, branch `old1` of shop has an unknown base and local writes, no other branch exists, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0 and `removed` is ["shop@20261201T090000000Z", "shop@20261202T020000000Z"]
- **AND** `sqlbranch image list --versions` lists only `shop@20261203T020000000Z`, `old1` keeps its writes, and `sqlbranch branch reset old1 --latest` exits 0 with the rows of `shop@20261203T020000000Z`

#### Scenario: Branch record written by an older client
- **WHEN** the clone mode is `thin` or `copy`, shop has the first version `shop@20261201T090000000Z` and the current `shop@20261202T020000000Z`, branch `dev8` of shop was written in the 0.2.2 layout after the upgrade with `createdAt` at or after the first manifest's `builtAt` (tested by writing its record directly), and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0, `removed` is [], and `sqlbranch image list --versions` still lists `shop@20261201T090000000Z`

#### Scenario: Prune adopts a legacy name
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm was written in the 0.2.2 layout after the upgrade, its high-water mark is absent, branch `c1` has no base fields and `createdAt` at or after crm's `builtAt`, and `sqlbranch image prune --keep 1 --format json` starts at 2026-12-02T02:00:00.000Z (tested with a fake runtime and clock)
- **THEN** the command exits 0 with `removed` [], `sqlbranch image list --versions --format json` shows crm with `version` "crm@20261202T020000000Z", and `sqlbranch branch list --format json` shows `c1` with `imageVersion` "crm@20261202T020000000Z"

### Requirement: Prune deletes only the versions it unlisted
`image prune` MUST delete only versions it unlisted in this or an earlier run; for the first version, only manifest-named files, then its manifest. It MUST preserve all other files, except for catalog entry removal, leftover `catalog.json.new` removal, and F4a D7 adoption: catalog creation, `.ids` high-water mark updates and legacy branch base fields. This protects branches, other names, kept versions, other version-ID records and build, import or reset workspaces.

#### Scenario: Branch files survive a prune
- **WHEN** the clone mode is `thin`, then `copy`, shop has versions `shop@20261201T020000000Z` (the first), `shop@20261202T020000000Z` and `shop@20261203T020000000Z`, `dev1` uses the newest with committed writes, crm has one version, a reset of `dev2`, a branch of crm, and a build of `sales` are in progress, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0, `removed` is ["shop@20261201T020000000Z", "shop@20261202T020000000Z"], the SHA-256 of every file of `dev1`, of crm, of `shop@20261203T020000000Z`, of shop's version-ID record and of the workspaces of `dev2` and `sales` is unchanged, and `sqlbranch branch create dev3 --from shop` exits 0

### Requirement: Prune validates first-version files before deletion
Before unlisting or deleting a first version, including leftovers, prune MUST check every manifest name is a plain file name under `<image>/data/` naming a regular file, not a link. A violation MUST delete nothing for that version, stop the whole run with exit 1 `error.code` "operation_failed", name the image and file, retain earlier names' removed IDs in `removed`, and remove nothing further. Only prune SHALL finish first-version leftovers; replacements MUST leave them alone.

#### Scenario: Manifest names a file outside data/
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has first version `shop@20261201T020000000Z` and current `shop@20261202T020000000Z`, no branch uses shop, its first manifest names `shop.mdf` then `../../crm/data/crm.mdf`, and the user runs `sqlbranch image prune --keep 1 --format json` (tested with a fake runtime)
- **THEN** the command exits 1, `error.code` is "operation_failed", the message names shop and `../../crm/data/crm.mdf`, `removed` is [], both versions remain listed, and no file of either image is deleted

#### Scenario: Manifest names a link or non-regular file
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has an unused first version and a newer current version, and its first manifest names `shop.mdf`, tested in turn as a symbolic link and a directory, during `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits 1, `error.code` is "operation_failed", the message names shop and `shop.mdf`, `removed` is [], and no file of the first version is deleted

#### Scenario: Manifest violation after an earlier name was pruned
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, prune has removed `crm@20261201T020000000Z`, shop's first manifest names `../../crm/data/crm.mdf`, and a later name also has an unused older version (tested with a fake runtime)
- **THEN** prune stops the whole run with exit 1 and `error.code` "operation_failed", names shop and the offending file, keeps `removed` ["crm@20261201T020000000Z"], leaves shop's first version listed and intact, and removes nothing from later names

#### Scenario: Replacement leaves first-version leftovers for prune
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, an interrupted prune left shop's top-level manifest and data files after unlisting its first version, and `sqlbranch image build shop --from-bak next.bak --replace` runs (tested with a fake runtime)
- **THEN** the replacement leaves those first-version leftovers unchanged, and `sqlbranch status` exits 1 and lists them as `pruned_version`
- **AND** the next `sqlbranch image prune --keep 1` exits 0 and deletes only the files the leftover manifest names

### Requirement: Prune skips versions being exported
When an `image export` is reading a version that prune would remove, prune SHALL leave that version in place and list it in `skipped` with reason "export_in_progress", continue with other versions, and exit 0 if nothing else failed.

#### Scenario: Export still reading an older version
- **WHEN** the clone mode is `copy`, the pool uses format 2, an export of shop started while `shop@20261201T020000000Z` was current and is still streaming, `shop@20261202T020000000Z` has since been published, no branch uses either, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0, `removed` is [] and `skipped` is [{"image":"shop","version":"shop@20261201T020000000Z","reason":"export_in_progress"}]
- **AND** the finished archive holds the rows of `shop@20261201T020000000Z`, and a later prune removes that version

### Requirement: Prune skips busy names
`image prune` SHALL remove no version of a busy or unreadable name and list it once in `skipped` with `version` null and a reason: "image_busy" while a build, import, removal or another prune of it runs or a branch lock needed for adoption is busy, "catalog_busy" while a create or reset of it runs, "catalog_unreadable" when its catalog cannot be read. Prune SHALL go on with other names without waiting and exit 0 if nothing else failed.

#### Scenario: Nightly build running during prune
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, a replacement build of shop is restoring, crm has versions `crm@20261201T020000000Z` and `crm@20261202T020000000Z` with no branches, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0, `removed` is ["crm@20261201T020000000Z"] and `skipped` is [{"image":"shop","version":null,"reason":"image_busy"}]

#### Scenario: Reset running during prune
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has unused older version `shop@20261201T020000000Z` and current `shop@20261202T020000000Z`, a reset of `dev1` to `shop@20261202T020000000Z` is running, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0 without waiting, `removed` is [] and `skipped` is [{"image":"shop","version":null,"reason":"catalog_busy"}]
- **AND** after the reset ends, the same command exits 0 with `removed` ["shop@20261201T020000000Z"]

#### Scenario: Unreadable catalog during prune
- **WHEN** the pool uses format 2, the catalog of crm holds invalid JSON (tested by writing it directly), and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0, `skipped` contains {"image":"crm","version":null,"reason":"catalog_unreadable"}, and crm's files are unchanged

### Requirement: Prune fails closed on unreadable branch records
On format 2, prune MUST read all branch records in one batch before the first name and again in one batch under each catalog hold. An unreadable record MUST stop prune with exit 1, `error.code` "operation_failed", naming the record and `sqlbranch branch rm`. An initial failure MUST delete nothing for any name and report `removed` []; a later failure MUST keep IDs already removed in `removed` and remove nothing further.

#### Scenario: Unknown reference
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, the record of branch `x1` is not valid JSON, shop and crm each have an unused older version, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 1, `error.code` is "operation_failed", the message names the record of `x1` and `sqlbranch branch rm x1`, and `removed` is []
- **AND** both older versions are still listed by `sqlbranch image list --versions`

#### Scenario: Branch record becomes unreadable during prune
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm and shop each have unused versions dated December 1 and current versions dated December 2, all records pass the initial scan, and `x1` becomes unreadable after prune removes `crm@20261201T020000000Z` but before its reference recheck under shop's catalog hold (tested with a fake runtime)
- **THEN** `sqlbranch image prune --keep 1 --format json` exits 1, `error.code` is "operation_failed", the message names the record of `x1` and `sqlbranch branch rm x1`, and `removed` is ["crm@20261201T020000000Z"]
- **AND** shop still lists `shop@20261201T020000000Z` and `shop@20261202T020000000Z` with their files unchanged

### Requirement: Prune needs a running engine
`image prune` MUST exit with code 3 and change nothing when the engine is stopped (`error.code` "engine_stopped") or SqlBranch was never initialized (`error.code` "not_initialized").

#### Scenario: Prune with the engine stopped
- **WHEN** the engine was stopped with `sqlbranch engine stop` and the user runs `sqlbranch image prune --keep 1`
- **THEN** the command exits with code 3, `error.code` is "engine_stopped", and the message names `sqlbranch engine start`

#### Scenario: Prune before init
- **WHEN** no pool and no engine exist and the user runs `sqlbranch image prune --keep 1`
- **THEN** the command exits with code 3 and `error.code` is "not_initialized"

### Requirement: Prune unlists before it deletes
Prune MUST make a version unlisted and unusable for new branches before deleting its files. If unlisting fails, prune MUST exit 1, keep that version listed and intact, and stop.

#### Scenario: Retirement fails before deletion
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has versions `shop@20261201T020000000Z`, `shop@20261202T020000000Z` and current `shop@20261203T020000000Z`, no branch uses shop, and unlisting fails during `sqlbranch image prune --keep 1 --format json` (tested with a fake runtime)
- **THEN** the command exits with code 1, `removed` is [], and `sqlbranch image list --versions` still lists all three versions with `shop@20261203T020000000Z` current and their files unchanged

### Requirement: Prune deletion failures can be retried
When deleting an unlisted version's files fails, prune MUST exit 1, still list its ID in `removed`, and name the leftover path. `status` SHALL list the path. Running prune again after the fault is fixed SHALL delete only those leftovers and exit 0.

#### Scenario: Deletion fails after retirement
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, shop has versions `shop@20261201T020000000Z` (the first) and `shop@20261203T020000000Z`, the latter current, `dev1` uses `shop@20261203T020000000Z`, and deleting the files of `shop@20261201T020000000Z` fails during `sqlbranch image prune --keep 1 --format json` (tested with a fake runtime)
- **THEN** the command exits with code 1, `removed` is ["shop@20261201T020000000Z"], and `sqlbranch status` exits with code 1 and names the leftover path
- **AND** `sqlbranch image list --versions` lists only `shop@20261203T020000000Z`, current
- **AND** after the fault is fixed, `sqlbranch image prune --keep 1` exits 0, `sqlbranch status` exits 0, and `dev1` is unchanged

### Requirement: Prune count is checked before any action
`image prune` MUST take `--keep` exactly once, with a value of ASCII digits `0`-`9` only, leading zeros allowed, between 1 and 2147483647. Any other value, a missing or repeated `--keep`, an image operand or an unknown option MUST exit 2 with `error.code` "usage_error", name the input and run no Docker command.

#### Scenario: Prune input table
- **WHEN** the user runs `sqlbranch image prune` with each of these arguments: (none), `--keep`, `--keep 0`, `--keep -1`, `--keep +1`, `--keep 1.5`, `--keep abc`, `--keep ２` (full-width digit), `--keep 2147483648`, `--keep 1 --keep 2`, `shop --keep 2`, `--force --keep 1`
- **THEN** each exits with code 2 and `error.code` "usage_error", names `--keep` or the unexpected argument, and runs no Docker command

#### Scenario: Leading zeros are accepted
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and the user runs `sqlbranch image prune --keep 007`
- **THEN** the command keeps the newest 7 versions of each name, the same as `--keep 7`, and exits with code 0

### Requirement: Prune JSON
With `--format json`, `image prune` SHALL return `removed` (version IDs, names in ordinal order and oldest first within a name) and `skipped` (objects with `image`, `version` and `reason`: "export_in_progress" with the version ID, or "image_busy", "catalog_busy" or "catalog_unreadable" once per name with `version` null), both always present. On exit 1 the document SHALL hold `error` together with `removed` and `skipped`.

#### Scenario: Nothing to prune
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, every image has one version, and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** the command exits with code 0, `schemaVersion` is 1, `removed` is [] and `skipped` is []

### Requirement: A replacement waits for a running prune
When a replacement build or import of a name starts while a prune of that name runs, it SHALL wait for the prune before it stages anything, for at most `publishWait`, printing a progress line on standard error that names the image. When the wait runs out it MUST exit 1 with `error.code` "catalog_busy", say that a prune of the name is running, create no build folder and stage nothing.

#### Scenario: Prune finishes within the wait
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `publishWait` is `10m`, and `sqlbranch image build shop --from-bak next.bak --replace` starts while `sqlbranch image prune --keep 1` is deleting files of shop, and the prune runs for 2 more minutes (tested with a fake clock)
- **THEN** standard error says the build is waiting for a prune of image shop, the build stages nothing until the prune finishes, and the build then exits 0

#### Scenario: Prune holds the name through the deadline
- **WHEN** the clone mode is `copy`, the pool uses format 2, `publishWait` is `10m`, and `sqlbranch image import nightly.sbimg --as shop --replace` starts while prune of shop is deleting files, and the prune keeps running for 11 minutes (tested with a fake clock)
- **THEN** the import exits with code 1 at the 10-minute mark, `error.code` is "catalog_busy", the message says a prune of shop is running, the import creates no build folder and stages nothing, and `sqlbranch image list --versions` lists no new version

### Requirement: A replacement does not wait for a removal
When a replacement build or import of a name starts while an `image rm` of that name runs, it MUST exit 1 with `error.code` "catalog_busy" without waiting, say that a removal of the name is running, create no build folder and stage nothing.

#### Scenario: Removal running during a replacement
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `sqlbranch image rm shop --force` is waiting for a reset of `dev1`, and `sqlbranch image build shop --from-bak next.bak --replace` starts (tested with a fake runtime)
- **THEN** the build exits with code 1, `error.code` is "catalog_busy", the message says a removal of shop is running, and the build creates no build folder and stages nothing

### Requirement: Removal does not wait for a writer
On a pool that uses format 2, when a build, import, prune, or another `image rm` of the name is running, `image rm <name>` MUST exit 1 with `error.code` "catalog_busy" without waiting, name the running operation's kind (build, import, prune or removal), and leave every version listed.

#### Scenario: Removal during a nightly build
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `sqlbranch image build shop --from-bak next.bak --replace` is restoring, and the user runs `sqlbranch image rm shop --force`
- **THEN** the command exits with code 1, `error.code` is "catalog_busy", the message says a build of shop is running, and every version of shop is still listed

#### Scenario: Removal during a prune
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `sqlbranch image prune --keep 1` is deleting files of shop (tested with a barrier), and the user runs `sqlbranch image rm shop`
- **THEN** the command exits with code 1, `error.code` is "catalog_busy", and the message says a prune of shop is running

#### Scenario: Two removals at once
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `sqlbranch image rm shop --force` is waiting for a reset of `dev1`, and the user runs `sqlbranch image rm shop --force` again
- **THEN** the second command exits with code 1 without waiting, `error.code` is "catalog_busy", the message says a removal of shop is running, and every version of shop is still listed

### Requirement: Removal waits for running branch operations
On a pool that uses format 2, when a `branch create` or `branch reset` of the name is running, `image rm <name>` SHALL wait for it for at most `publishWait`, then check branches and unlist the name in one step, so a branch created during the wait counts. When the wait runs out it MUST exit 1 with `error.code` "catalog_busy", name the image, and leave every version listed and intact.

#### Scenario: Reset holds the image during removal
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `publishWait` is `10m`, and a reset of `dev1` from shop keeps running for 11 minutes after `sqlbranch image rm shop --force` starts (tested with a fake clock)
- **THEN** the removal exits with code 1 at the 10-minute mark, `error.code` is "catalog_busy", and `sqlbranch image list --versions` still lists every version of shop

#### Scenario: Create finishes during the wait of a protected removal
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, `publishWait` is `10m`, crm has no branches, and a create of `tmp1` from crm finishes 1 minute after `sqlbranch image rm crm` (without `--force`) starts (tested with a fake clock)
- **THEN** the removal exits with code 1, `error.code` is "image_in_use", the message names `tmp1` and `--force`, and every version of crm is still listed

### Requirement: Nightly job examples
The image guide SHALL give a copy-paste nightly job for cron, a scheduled CI job, launchd and Windows Task Scheduler around one fail-fast job body that builds with `--replace` and masking, then exports. Examples not yet run on their platform SHALL be marked "not verified". The guide SHALL say the pool is upgraded once with `sqlbranch pool upgrade --yes` before the first job, outside the job.

#### Scenario: Masking script exits unsuccessfully in the nightly job
- **WHEN** the documented job body runs against a recording CLI whose `image build` exits 1
- **THEN** the job exits non-zero and the recording shows zero `image export`, `image rm`, `image prune`, `pool upgrade` and `branch reset` calls

### Requirement: Developer import instructions
The image guide SHALL tell a developer to take the nightly archive into a pool with `image import --replace`, which works whether or not the name exists, and SHALL state that `branch reset <name> --latest` discards the branch's local edits and that plain `branch reset` keeps the branch's own version.

#### Scenario: Guide covers the developer steps
- **WHEN** a reviewer reads the nightly section of `docs/images.md`
- **THEN** it shows `sqlbranch image import shop.sbimg --replace` and `sqlbranch branch reset dev1 --latest`, says that the reset discards local edits, and says that a plain reset keeps the branch's version
