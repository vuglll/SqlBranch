# Command output, error codes and exit codes

Every `sqlbranch` command prints readable text by default and one JSON
document with `--format json`. Scripts, CI jobs and AI agents should use JSON
and the exit code.

## Streams

- **Standard output** holds the result only: the text lines, or the JSON
  document.
- **Standard error** holds progress messages, warnings (`warning: ...`) and,
  in text format, the error (`error: ...`).

With `--format json`, standard output always parses as one JSON document,
even when the command fails or prints warnings.

## Global options

| Option | Meaning |
|---|---|
| `--format text\|json` | Output format. Default `text`. Case does not matter. |
| `--quiet`, `-q` | In text format, print only the essential result, such as the connection string alone (`branch conn`). |
| `--config <file>` | Use this file instead of the repository's `.sqlbranch.yml`. |
| `--version` | Print the version and exit 0. Always plain text; `--format` does not apply. |
| `--help`, `-h` | Print help and exit 0. Always plain text; `--format` does not apply. |

No command ever waits for input. A command that needs a decision fails and
names the flag that supplies it, for example `--force`.

## The JSON document

```json
{
  "schemaVersion": 1,
  "command": "branch create",
  "ok": true,
  "elapsedMs": 812,
  "branch": { "name": "pr-142", "image": "shop", "cloneMode": "thin", "server": "127.0.0.1,14330", "database": "pr-142", "user": "sa", "ephemeral": false, "expiresAt": null, "labels": {} }
}
```

| Field | Always present | Meaning |
|---|---|---|
| `schemaVersion` | yes | Version of this contract. It is `1`, and changes only when a field is removed or changes meaning. |
| `command` | yes | The command path, for example `branch create`, or `sqlbranch` when no command was recognised. |
| `ok` | yes | `true` on success. |
| `elapsedMs` | yes | Time the command took, in milliseconds. |
| `error` | on failure | An object with `code` (stable, from the table below) and `message` (for people; may change). |
| other fields | per command | The command's result, documented with each command. |

Fields added by the pool format 2 change (`poolFormat`, `version`, `imageVersion`, `imageRemoved` and the like, documented with each command) are additive under `schemaVersion` 1: nothing is removed and no meaning changes. On a format-1 pool they are `null` or `[]`.

On failure:

```json
{
  "schemaVersion": 1,
  "command": "branch create",
  "ok": false,
  "elapsedMs": 35,
  "error": { "code": "image_not_found", "message": "Image 'missing' does not exist." }
}
```

Error messages, warnings and any command line or log text shown in them
never contain the engine password: it is replaced by `***`. The only output
that contains the password is the result of `sqlbranch branch conn`, which
exists to print it (`connectionString` in JSON, the string itself in text and
with `--quiet`).

## Branch expiry and pruning in JSON

| Command | Result fields |
|---|---|
| `branch create` | The `branch` object includes `ephemeral` (boolean), `expiresAt` (UTC timestamp or null), and `labels` (object of string values). |
| `branch list` | Each item in `branches` includes the same three fields and `expired` (boolean). An expired branch can still have `state` equal to `online`. |
| `status` | For a running engine, `branches` counts all branches and `expiredBranches` lists the names past their expiry time. |
| `branch prune` | `removed` and `skipped` list names. `failed` lists objects with `name`, `path` and `message`. All three arrays are present even when empty. |

A prune that removes one expired branch and skips another branch held by a reset produces a document like this:

```json
{
  "schemaVersion": 1,
  "command": "branch prune",
  "ok": true,
  "elapsedMs": 250,
  "removed": ["run17"],
  "skipped": ["run18"],
  "failed": []
}
```

A held lock alone leaves the exit code at 0. If a removal fails, the document
includes the same result arrays alongside `ok: false` and
`error.code: "operation_failed"`. The command exits 1.

`image prune` (pool format 2) always returns `removed` and `skipped`:

| Field | Meaning |
|---|---|
| `removed` | Version IDs prune unlisted, names in ordinal order and oldest first within a name. An ID is listed once it is unlisted, even when deleting its files failed. |
| `skipped` | Objects with `image`, `version` and `reason`. `export_in_progress` names the version; `image_busy`, `catalog_busy` and `catalog_unreadable` appear once per name with `version` null. |

```json
{
  "schemaVersion": 1,
  "command": "image prune",
  "ok": true,
  "elapsedMs": 1200,
  "removed": ["crm@20261201T020000000Z"],
  "skipped": [{ "image": "shop", "version": null, "reason": "image_busy" }]
}
```

Skips leave the exit code at 0. An unreadable branch record, a first-version manifest
that names a file outside `data/`, a failed unlisting or a failed deletion exits 1
`operation_failed`; the document then holds `error` together with the `removed` and
`skipped` collected so far. A stopped engine or an uninitialized pool exits 3
(`engine_stopped`, `not_initialized`) and a format-1 pool exits 3 `pool_upgrade_required`.

For `image build` and `image list`, each image reports `sourceType`, `sourceDatabase`,
`scripts` and `postScripts` (ordered objects with `name` and `sha256`), `ddlTriggers`
and `serviceBroker`, and `backupUrl`, the `https://` or `s3://` URL of a URL build
(null for a file or script build and for images built before 0.3; the URL never
holds a secret). A URL build has `backupFile` set to the last segment of the URL
and a null `backupSha256`. Script images have null `backupFile`, `backupUrl` and
`backupSha256`. A URL build can fail with `backup_unreachable`,
`credential_conflict` or `unsupported_source` (exit 1).
Older manifests default to source type `backup`, empty script and trigger lists,
and null for the unrecorded broker state.

Each image in the output of `image build`, `image import`, `image list` and
`branch snapshot` has `parent`. For an image made by `branch snapshot` it is an
object with `branch`, `image` and `imageVersion` (null when the version is not
known, and for a snapshot made on a format-1 pool); for every other image it is null. See
[images.md](images.md#images-from-a-branch).

For `image build --from-bacpac`, `detachedUsers` lists the names of database users
converted to users without a login. `removedLogins` and `removedServerObjects`
count the server logins and other server objects removed from the package.
When no rewrite is needed, the list is empty and both counts are zero.
`sourceSizeBytes` and `image.bacpacSha256` describe the supplied package.
`phaseMilliseconds` includes `rewrite` when the rewrite phase ran.

For `image export`, `export` holds `image`, `to` (the destination as given, without any query string), `files`, `imageBytes`
(the files' total size) and `archiveBytes` (the archive's size). There is no `cloneMode`, because an export creates no pool
files. A failed export exits 1 with `image_not_found`, `destination_exists`, `storage_unreachable` (an `https://` or `s3://`
destination) or `operation_failed`; a missing or invalid storage secret exits 2 `config_error`.

For `image import`, the result holds `from` (the archive as given, without any query string), `cloneMode` and `image`, the object
of one `image list` entry with `branches` 0. A failed import exits 1 with `archive_invalid`, `archive_corrupt`, `version_mismatch`,
`image_exists`, `pool_full`, `storage_unreachable` (an `https://` or `s3://` source) or `operation_failed`; a source that cannot be read,
a bad `--as`, a misused `--s3-region` or a missing or invalid storage secret exits 2.
A newer build of the same major version is a warning on standard error and exit 0.

## Status and the pool format

`status` reports the pool format as `poolFormat` (an integer, in the JSON
document next to `images` and `branches`) and as a `Pool format` line in text. The new fields of this release are
additive under schemaVersion 1; on a format-1 pool they are null or `[]` (and `poolFormat` is 1), so that output stays
compatible with 0.2.2. Examples of a running engine, with the unchanged lines left out:

Format 1:

```text
Pool backend: loop-xfs
Pool format: 1
Clone mode: thin
Mismatches: none
```

```json
{ "schemaVersion": 1, "command": "status", "ok": true, "poolFormat": 1, "images": 2, "branches": 1,
  "inProgress": [], "mismatches": [] }
```

Format 2 (the exit code is 0):

```text
Pool format: 2
Mismatches: none
```

```json
{ "schemaVersion": 1, "command": "status", "ok": true, "poolFormat": 2, "images": 2, "branches": 1,
  "inProgress": [], "mismatches": [] }
```

Upgrade in progress. The upgrade lock is held, so `status` shows the upgrade, and its temporary credentials file, as
in progress and exits 0:

```text
Pool format: 1
In progress: pool upgrade is running
Mismatches: none
```

```json
{ "schemaVersion": 1, "command": "status", "ok": true, "poolFormat": 1,
  "inProgress": ["pool upgrade is running"], "mismatches": [] }
```

Upgrade not finished. The credentials say `running` and nobody holds the lock, or a temporary credentials file is left.
The temporary files are named by full path. The catalog, version-ID and branch-record temporary files are listed only while the
credentials say `running`, because ordinary writers use the same names.
`status` exits 1 `mismatch` and names the rerun:

```text
Pool format: 2
Mismatches: 2
  pool upgrade: The pool upgrade did not finish. Commands that change images or branches are refused until it finishes. Run 'sqlbranch pool upgrade --yes' to finish it.
  /pool/engine/credentials.json.new: The temporary file /pool/engine/credentials.json.new was left by a pool upgrade that did not finish. Run 'sqlbranch pool upgrade --yes' to remove it.
```

```json
{ "schemaVersion": 1, "command": "status", "ok": false, "poolFormat": 2,
  "mismatches": [
    { "kind": "pool_upgrade", "name": "pool upgrade", "message": "The pool upgrade did not finish. ..." },
    { "kind": "upgrade_leftover", "name": "/pool/engine/credentials.json.new", "message": "The temporary file ... was left by a pool upgrade that did not finish. ..." }
  ],
  "error": { "code": "mismatch", "message": "status found 2 mismatches: pool upgrade (pool_upgrade); /pool/engine/credentials.json.new (upgrade_leftover)" } }
```

On a format-2 pool, an image whose `catalog.json` cannot be parsed is a mismatch of kind `image_catalog`, named by the image,
and `status` exits 1 `mismatch`. The message names the repair, `sqlbranch image rm <name>`:

```text
Mismatches: 1
  crm: The catalog of the image 'crm' is not valid. Run 'sqlbranch image rm crm' to remove it.
```

```json
{ "schemaVersion": 1, "command": "status", "ok": false, "poolFormat": 2,
  "mismatches": [
    { "kind": "image_catalog", "name": "crm", "message": "The catalog of the image 'crm' is not valid. Run 'sqlbranch image rm crm' to remove it." }
  ],
  "error": { "code": "mismatch", "message": "status found 1 mismatch: crm (image_catalog)" } }
```

### Interrupted version work (pool format 2)

Once no command works on an image name, `status` also lists what a replacement or prune left behind. Each is a mismatch named by the image, and `status` exits 1. While a command holds the name, the same items appear under `inProgress` instead.

| `kind` | Meaning |
|---|---|
| `unpublished_version` | A `versions/<id>` folder that the catalog does not list, with an ID above the current one: a publication that failed or was killed after the move. The next replacement of the name deletes it. |
| `pruned_version` | An unlisted `versions/<id>` folder with an ID below the current one, or the top-level files of a first version a prune unlisted but did not finish deleting. The kind is a best guess from the ID: a failed publication's folder reads as `pruned_version` once a later publication succeeds. A replacement deletes unlisted version folders, never the first-version files; `image prune` deletes those. |
| `catalog_temporary` | `/pool/images/<name>/catalog.json.new`, left by a publication killed before the catalog rename. The message gives the path, never the contents. The next replacement of the name removes it. |

### A staged backup left by a killed build

A build that dies while it copies or restores a backup can leave the copy on the engine's own disk. `status` exits 1
`mismatch`; the `name` is the build id and the next `sqlbranch image build` removes the copy. The copy of a running build
is not listed. A killed build also leaves its build folder, listed as `build_folder`:

```json
{ "schemaVersion": 1, "command": "status", "ok": false,
  "mismatches": [
    { "kind": "build_folder", "name": "/pool/build/43e9ddd2d947", "message": "The staging folder /pool/build/43e9ddd2d947 of an image build that is not running was left behind." },
    { "kind": "staged_backup", "name": "43e9ddd2d947", "message": "A 29.12 MiB copy of a backup from build 43e9ddd2d947, which is not running, is left on the engine's own disk. The next 'sqlbranch image build' from a backup or scripts removes it." }
  ],
  "error": { "code": "mismatch", "message": "status found 2 mismatches: /pool/build/43e9ddd2d947 (build_folder); 43e9ddd2d947 (staged_backup)" } }
```

## Image list and image rm on both formats

`image list` adds `catalogReadable`: true on format 2, false for an unreadable catalog, and null on format 1. An unreadable catalog has `version` null and is marked "catalog unreadable" in text.

`image list` adds `version` to each image: the ID of the name's current version on a format-2 pool, null on a format-1
pool and for an image an older client wrote after the upgrade and no command has adopted yet. `image rm` adds
`image.versions`, the IDs removed with the name; it is `[]` on a format-1 pool and for an image with no catalog.

```json
{ "command": "image list", "ok": true,
  "images": [ { "name": "shop", "version": null, "catalogReadable": null, "branches": 1, "branchNames": ["dev1"], "...": "..." } ] }
```

```json
{ "command": "image list", "ok": true,
  "images": [ { "name": "shop", "version": "shop@20261201T090000000Z", "catalogReadable": true, "branches": 1, "branchNames": ["dev1"], "...": "..." } ] }
```

The first document is a format-1 pool and the second a format-2 pool. In text the format-2 table has a `VERSION`
column after `BRANCHES`; the format-1 table is the 0.2.2 table.

`image list --versions` needs a format-2 pool (a format-1 pool exits 3 `pool_upgrade_required`) and returns `versions`: one
object per retained version, names in ordinal order and newest first within a name. `sizeBytes` is the sum of the sealed
file lengths in the version's manifest, `branches` counts the records whose `imageVersion` is that ID in any state, and
`catalogReadable` is false for a name whose catalog cannot be parsed. An image no command has adopted yet has `version`
null and `current` true; an image with an unreadable catalog has `version` null, `current` false and `catalogReadable`
false. The listing reads one snapshot without a lock and changes nothing; during a publication it shows the old or the
new current version, never a mix. Ordinary `image list` still shows one row per name with the branch count summed across versions.

```json
{ "schemaVersion": 1, "command": "image list", "ok": true,
  "versions": [ { "name": "shop", "version": "shop@20261202T020000000Z", "current": true,  "sizeBytes": 8192, "branches": 2, "catalogReadable": true },
                { "name": "shop", "version": "shop@20261201T020000000Z", "current": false, "sizeBytes": 8192, "branches": 1, "catalogReadable": true } ] }
```

In text the table has the columns `NAME`, `VERSION`, `CURRENT`, `SIZE`, `BRANCHES` and `CATALOG`.

```json
{ "command": "image rm", "ok": true,
  "image": { "name": "crm", "removed": true, "forced": false, "branches": [], "versions": [] } }
```

```json
{ "command": "image rm", "ok": true,
  "image": { "name": "crm", "removed": true, "forced": false, "branches": [], "versions": ["crm@20261201T090000000Z"] } }
```

Again the first is a format-1 pool and the second a format-2 pool.

## Build, import and branch version fields

`image build` and `image import` add `image.version`: the version ID on a format-2 pool, null on a format-1 pool.

```json
{ "command": "image build", "ok": true,
  "image": { "name": "shop", "version": null, "cloneMode": "thin", "...": "..." } }
```

```json
{ "command": "image import", "ok": true, "from": "shop.sbimg", "cloneMode": "thin",
  "image": { "name": "shop3", "version": "shop3@20261201T090000000Z", "branches": 0, "...": "..." } }
```

The first document is a format-1 pool and the second a format-2 pool; `image build` on a format-2 pool has the same shape
with an ID, for example `"version": "shop@20261201T020000000Z"`.

`branch create` and `branch reset` add `branch.imageVersion`, and each `branch list` row adds `imageVersion`: the base version
ID on a format-2 pool, null on a format-1 pool, for an unknown base and for a base removed before the upgrade. On a format-2
pool `imageRemoved` is true when the base version is no longer in the name's catalog, also after the name was used again.

```json
{ "command": "branch create", "ok": true,
  "branch": { "name": "dev2", "image": "shop", "imageVersion": "shop@20261201T090000000Z", "cloneMode": "thin", "...": "..." } }
```

```json
{ "command": "branch reset", "ok": true,
  "branch": { "name": "dev2", "image": "shop", "imageVersion": "shop@20261201T090000000Z", "cloneMode": "thin", "...": "..." } }
```

```json
{ "command": "branch list", "ok": true,
  "branches": [ { "name": "dev1", "image": "shop", "imageVersion": "shop@20261119T020000000Z", "imageRemoved": true, "state": "online", "...": "..." },
                { "name": "dev0", "image": "shop", "imageVersion": null, "imageRemoved": false, "state": "online", "...": "..." } ] }
```

Each `branch list` row also has `outdated`: on a format-2 pool true when the base is a retained version that is not
current, false when it is the current version, and null when the base was removed, is unknown or was not recorded yet; on
a format-1 pool it is null. It does not depend on `imageRemoved`. Text output appends `(behind)` to the `IMAGE` cell when
`outdated` is true.

```json
{ "command": "branch list", "ok": true,
  "branches": [ { "name": "dev1", "image": "shop", "imageVersion": "shop@20261201T020000000Z", "imageRemoved": false, "outdated": true, "...": "..." },
                { "name": "dev2", "image": "shop", "imageVersion": "shop@20261202T020000000Z", "imageRemoved": false, "outdated": false, "...": "..." } ] }
```

In text, an `Image version:` line follows the first line of `branch create` and `branch reset`, and the `IMAGE` column of
`branch list` shows the version ID instead of the name, followed by `(removed)` when it was removed. A format-1 pool prints
the 0.2.2 text.

## Pool upgrade

`sqlbranch pool upgrade --yes` moves a format-1 pool to format 2. `pool` is the new format and `previousFormat` the one
before (2 when the pool was already upgraded, then nothing else changes and `images` is `[]`); `images` lists each image the
upgrade processed with its first version ID, by name; `branches` names the branches by the base they got in three lists: `pinned`, `unknownBase` and `removedBase`. A completed rerun reports empty lists.

```json
{ "schemaVersion": 1, "command": "pool upgrade", "ok": true,
  "pool": { "format": 2, "previousFormat": 1 },
  "images": [ { "name": "crm", "version": "crm@20261201T090000000Z" },
              { "name": "shop", "version": "shop@20261201T090000000Z" } ],
  "branches": { "pinned": ["dev1"], "unknownBase": ["old1"], "removedBase": ["pr-9"] } }
```

```json
{ "schemaVersion": 1, "command": "pool upgrade", "ok": true,
  "pool": { "format": 2, "previousFormat": 2 }, "images": [],
  "branches": { "pinned": [], "unknownBase": [], "removedBase": [] } }
```

The first document is a format-1 pool being upgraded at 2026-12-01T09:00:00.000Z and the second a rerun on a pool that is
already format 2. The text output of the first run:

```
The pool now uses format 2 (it used format 1).
Image crm: version crm@20261201T090000000Z
Image shop: version shop@20261201T090000000Z
Branches pinned to the first version: dev1
Branches with an unknown base (they cannot be reset): old1
Branches whose image was already removed (they cannot be reset): pr-9
```

and of the rerun: `The pool already uses format 2. Nothing was changed.` In text and in JSON format, an upgrade that is going to
write prints one line on standard error before its first write:

```
warning: The pool upgrade cannot be undone. SqlBranch 0.2.x tools and SqlBranch.Testing 0.2.x packages can no longer use the pool after it.
```

While locks are busy, progress goes to standard error, for example:

```text
Waiting for image 'shop', branch 'dev4' before upgrading the pool.
```

The wait is bounded by `publishWait`; a timeout names every still-busy image and branch and asks for `sqlbranch pool upgrade --yes` again.

The command exits 2 `usage_error` before any Docker command when `--yes` is missing, repeated or given a value, or when an
operand or another option is given; 3 `not_initialized` or `engine_stopped` when there is no running engine; 1
`catalog_busy` when another upgrade is running or an image or branch is still in use; 1 `pool_full` when the pool has no
room (before the first write the pool stays format 1, afterwards `sqlbranch pool upgrade --yes` finishes it).

## Doctor output

`sqlbranch doctor --format json` returns a `checks` array. Each entry contains
`id`, `title`, `status` and `detail`. Text output shows the same status in
brackets before the check title.

SqlPackage is needed only for `--from-bacpac`. When no `--sqlpackage` path is
given and doctor finds no usable SqlPackage on PATH, the `sqlpackage` check has
status `optional`. Its detail says it is missing and shows
`dotnet tool install -g microsoft.sqlpackage`. The optional check leaves the
exit code unaffected. A usable executable reports `pass` with its path and
version. An explicit path that is missing or cannot report a version reports
`fail`, names the path and exits 3 with `sqlpackage_missing`.

## Skill export

`sqlbranch skill export --dir <path> --format json` returns `written`, an array of
paths relative to the destination, including `SKILL.md` and the reference files.
The command works before initialization. An unwritable destination or parent
produces `usage_error` (exit 2). A staging or installation failure produces
`operation_failed` (exit 1).

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. |
| 1 | The operation was attempted and failed. |
| 2 | Usage or configuration error: fix the command line or the settings. |
| 3 | The environment is not ready: Docker, the engine or the pool. |

## Error codes

Match on `error.code`, not on the message. The exit code is fixed by the
error code.

When an explicit `--sqlpackage` path fails its check and Docker also fails,
`sqlbranch doctor` reports `sqlpackage_missing` and includes both failed checks.
Without an explicit path, Docker failure reports `docker_unavailable`.

| `error.code` | Exit | When |
|---|---|---|
| `usage_error` | 2 | The command line could not be parsed, an option is unknown, or no command was given. |
| `config_error` | 2 | A config file, environment variable or setting is invalid. |
| `invalid_name` | 2 | An image or branch name breaks the naming rules or is reserved. |
| `docker_unavailable` | 3 | The `docker` command is missing or its daemon is not reachable. |
| `not_initialized` | 3 | No SqlBranch engine or pool exists yet. Run `sqlbranch init`. |
| `check_failed` | 3 | A `sqlbranch doctor` check failed. The report names it. |
| `sqlpackage_missing` | 3 | A `--from-bacpac` build could not find a usable SqlPackage, or `doctor` could not read the version from an explicit `--sqlpackage` path. The report includes installation guidance. |
| `engine_not_ready` | 3 | The engine did not accept connections within 120 seconds. |
| `engine_stopped` | 3 | The engine container is not running. Run `sqlbranch engine start`. |
| `pool_not_mounted` | 3 | The managed pool is not mounted and could not be remounted. |
| `pool_unavailable` | 3 | The managed pool could not be created or mounted and `poolBackend` is `loop-xfs`, so there is no fallback to copy mode. The message names the cause. |
| `host_disk_full` | 3 | The container host has too little free space for the managed pool. |
| `thin_required` | 3 | `requireThin` is on and the clone mode is `copy`. |
| `foreign_container` | 3 | A container named `sqlbranch-engine` exists that SqlBranch did not create. |
| `init_failed` | 1 | A first `init` failed; what it created was removed. |
| `pool_full` | 1 | The pool has too little free space; the message names what is needed and available. When the restored files of an `image build` do not fit a `loop-xfs` pool, it also names a `poolSize` that would fit them; see [images.md](images.md#limits). |
| `temp_full` | 1 | Client scratch ran out of space. |
| `bacpac_invalid` | 1 | The readable file is not a valid BACPAC. |
| `image_not_found` | 1 | The named image does not exist. |
| `skill_exists` | 1 | A generated file already exists at the destination. Use `--force` to refresh it. |
| `image_exists` | 1 | An image with that name already exists. |
| `image_in_use` | 1 | The image still has branches and `--force` was not given. |
| `branch_not_found` | 1 | The named branch does not exist. |
| `branch_exists` | 1 | A branch or database with that name already exists. |
| `not_a_backup` | 1 | The engine cannot read the file as a backup. |
| `unsupported_backup_type` | 1 | The backup is not a full database backup. |
| `guest_database` | 1 | A database allows guest access or its guest permissions could not be read. |
| `script_failed` | 1 | A script failed, timed out, or left the database unusable. |
| `ddl_trigger` | 1 | An enabled ownership-change trigger prevents post-build scripts from running. The message names the trigger. |
| `unsupported_feature` | 1 | The database uses FILESTREAM or a memory-optimized filegroup. From `branch snapshot` also: an engine older than SQL Server 2022, TDE, a database file outside the branch's data folder, or a server trigger or event notification on `ALTER DATABASE`. The message names the reason. |
| `version_mismatch` | 1 | The backup, or the image in an `image import` archive, was made by a newer SQL Server version than the engine. |
| `backup_unreachable` | 1 | The engine could not reach, authenticate to, verify the certificate of, or find the backup at its URL. The message has the URL (never a secret) and the engine's reason. |
| `credential_conflict` | 1 | The engine already has a credential with the name a URL build needs and SqlBranch did not create it. Nothing was changed. |
| `unsupported_source` | 1 | The engine cannot read this kind of backup URL: an `s3://` URL needs SQL Server 2022 or later. The message names the engine version and `engineImage`. |
| `destination_exists` | 1 | `image export` found its `--to` file already there (or created by someone else during the export) and `--force` was not given. The message names the destination and `--force`. Nothing was changed. |
| `archive_invalid` | 1 | The file is not a SqlBranch image archive, uses a compression or archive format this version cannot read, or holds an entry or manifest `image import` will not accept (a link, an unlisted, repeated or out-of-order entry, a header size that differs from the manifest's, or a manifest with an unsafe file name). It is also what a machine without an engine reports for such an archive, instead of `not_initialized`. |
| `archive_corrupt` | 1 | An archive's SHA-256 or size differs from its checksum list, the checksum list is missing, or the archive ends early. The message names the file. |
| `storage_unreachable` | 1 | `image export`, `image import` or a BACPAC build could not reach the storage at its `https://` or `s3://` URL, was refused its secret, did not trust its certificate, found no object, or could not finish reading it. The message has the URL without its query and the reason (never a secret). |
| `mismatch` | 1 | `status` found state that does not match, such as a branch folder with no database. |
| `catalog_busy` | 1 | A command waited `publishWait` for running image or branch operations and gave up, or met an operation it must not wait for. The message names what is busy. |
| `pool_upgrade_required` | 3 | A pool upgrade did not finish, or the command needs pool format 2. The message names `sqlbranch pool upgrade --yes`. |
| `operation_failed` | 1 | The operation failed for a reason with no more specific code. |
