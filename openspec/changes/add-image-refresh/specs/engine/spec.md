## MODIFIED Requirements

### Requirement: Adoption does not wait
A command that must adopt an image written in the format-1 layout SHALL try the image's lock exclusively without waiting. When another operation holds it, except for `image prune`, the command MUST exit 1 with `error.code` "catalog_busy", name the image, and change nothing. Prune MUST instead skip that name without waiting with reason "image_busy" and `version` null, leave it unchanged, and exit 0 if nothing else failed.

#### Scenario: Image busy during adoption
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, image `crm` was written in the 0.2.2 layout after the upgrade, `sqlbranch image rm crm` holds crm's lock in another process (tested with a fake runtime), and the user runs `sqlbranch branch create dev7 --from crm`
- **THEN** the command exits with code 1, `error.code` is "catalog_busy", the message names crm, and no branch `dev7` exists

#### Scenario: Prune meets a busy legacy image
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, crm is a legacy image needing adoption, another operation holds its image lock (tested with a fake runtime), and the user runs `sqlbranch image prune --keep 1 --format json`
- **THEN** prune skips crm without waiting, leaves its files unchanged, continues with other names, and exits 0 if nothing else failed, with `skipped` containing {"image":"crm","version":null,"reason":"image_busy"}

## ADDED Requirements

### Requirement: Status reports interrupted version work
On a pool that uses format 2, `sqlbranch status` SHALL also list as mismatches, with their kind and image name, a leftover catalog temporary file, the files of an unpublished image version and of a pruned version whose deletion did not finish, once no command working on that image name is running, and SHALL exit with code 1 when it lists any. While such a command runs, it SHALL show them as part of that command in progress.

#### Scenario: Interrupted version operations
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and an unpublished version of shop and the files of a pruned crm version remain after the commands that made them were killed
- **THEN** `sqlbranch status --format json` exits with code 1 and lists one mismatch of kind `unpublished_version` naming shop and one of kind `pruned_version` naming crm

#### Scenario: Publication still running
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, a replacement of shop is waiting to publish in another process, and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 0 and shows the build of shop as in progress

#### Scenario: Leftovers are cleaned by the next writer
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, an unpublished version of shop was left by a killed replacement, and `sqlbranch image build shop --from-bak next.bak --replace` then exits 0
- **THEN** `sqlbranch status` exits with code 0

#### Scenario: Catalog temporary file left by a publication
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, and a killed replacement of shop leaves `/pool/images/shop/catalog.json.new` before the catalog rename
- **THEN** `sqlbranch status` exits 1 and lists that temporary file by path without its contents
- **AND** the next `sqlbranch image build shop --from-bak next.bak --replace` removes that leftover before writing a catalog, exits 0, and `sqlbranch status` exits 0

#### Scenario: Leftover kind after a later publication
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 2, a failed publication left unlisted folder `shop@20261202T020000000Z`, and current is now `shop@20261203T020000000Z` (tested with a fake runtime)
- **THEN** `sqlbranch status --format json` exits 1 and lists the leftover as `pruned_version`, a best guess from its ID relative to current

### Requirement: Commands that need pool format 2
On a pool that uses format 1, `image build --replace`, `image import --replace`, `image list --versions`, `image prune` and `branch reset --latest` MUST exit 3 with `error.code` "pool_upgrade_required", change nothing, and name `sqlbranch pool upgrade --yes` and that SqlBranch 0.2.x tools cannot use an upgraded pool. Input and configuration errors and the earlier environment errors SHALL come first, in the existing order.

#### Scenario: Prune on a format-1 pool
- **WHEN** the pool uses format 1 and the user runs `sqlbranch image prune --keep 1`
- **THEN** the command exits with code 3, `error.code` is "pool_upgrade_required", the message names `sqlbranch pool upgrade --yes` and SqlBranch 0.2.x, and no file in the pool changes

#### Scenario: Bad count beats the format check
- **WHEN** the pool uses format 1 and the user runs `sqlbranch image prune --keep 0`
- **THEN** the command exits with code 2 and `error.code` is "usage_error"

#### Scenario: Stopped engine beats the format check
- **WHEN** the pool uses format 1, the engine was stopped, and the user runs `sqlbranch branch reset dev1 --latest`
- **THEN** the command exits with code 3 and `error.code` is "engine_stopped"

#### Scenario: Replacement on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1 with image shop, and the user runs `sqlbranch image build shop --from-bak next.bak --replace`
- **THEN** the command exits with code 3, `error.code` is "pool_upgrade_required", no restore runs, and `sqlbranch status --format json` still reports `poolFormat` 1

#### Scenario: Import replacement on a format-1 pool
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1 with image shop, and the user runs `sqlbranch image import shop.sbimg --replace`
- **THEN** the command exits 3 with `error.code` "pool_upgrade_required", names `sqlbranch pool upgrade --yes`, and changes no pool file

#### Scenario: Versions on a format-1 pool
- **WHEN** the pool uses format 1 and the user runs `sqlbranch image list --versions`
- **THEN** the command exits with code 3 and `error.code` is "pool_upgrade_required"

### Requirement: Refresh options during an unfinished upgrade
While a pool upgrade has not finished, `image build --replace`, `image import --replace`, `image prune` and `branch reset --latest` MUST exit 3 with `error.code` "pool_upgrade_required" like every other command that changes images or branches. `image list --versions` is a read and SHALL keep working, showing an image not catalogued yet with `version` null.

#### Scenario: Versions during an unfinished upgrade
- **WHEN** `sqlbranch pool upgrade --yes` was killed after it recorded `crm@20261201T090000000Z` and before it recorded shop, and the user runs `sqlbranch image list --versions --format json` and then `sqlbranch image prune --keep 1`
- **THEN** the list exits with code 0 and shows crm with `crm@20261201T090000000Z` and shop with `version` null
- **AND** the prune exits with code 3, `error.code` is "pool_upgrade_required", and the message names `sqlbranch pool upgrade --yes`

#### Scenario: Replacement and latest during an unfinished upgrade
- **WHEN** the clone mode is `thin` or `copy`, the upgrade is unfinished at the initial check or post-lock recheck, and the user runs, in turn, `sqlbranch image build shop --from-bak next.bak --replace`, `sqlbranch image import shop.sbimg --replace` and `sqlbranch branch reset dev1 --latest` (tested with a fake runtime)
- **THEN** each exits 3 with `error.code` "pool_upgrade_required", names `sqlbranch pool upgrade --yes`, and changes no image or branch file

#### Scenario: Export during an unfinished upgrade
- **WHEN** the clone mode is `thin` or `copy`, the upgrade was killed before cataloguing shop, shop's top-level image is complete, and the user runs `sqlbranch image export shop --to shop.sbimg` (tested with a fake runtime)
- **THEN** the export exits 0, the archive contains shop's rows, and no catalog or export lock is requested
