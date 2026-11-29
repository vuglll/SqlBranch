# Design

## Context

Revised 2026-11-28 against what `add-pool-format-upgrade` (F4a) shipped. F4a is archived at `openspec/changes/archive/2026-11-28-add-pool-format-upgrade/`; its requirements are in `openspec/specs/`. The open questions and the code comparison this revision answers are in [the 2026-11-28 note](../../../docs/research/2026-11-28-image-refresh-open-questions.md); each point used here was checked against the code and the main specs on 2026-11-28.

**What F4a already provides, and F4 reuses unchanged** (F4a design references in brackets):

- Pool format 2 behind the credentials fence, `pool upgrade --yes`, the unfinished-upgrade fence (`PoolUpgradeGuard.RequireWritableAsync`), the post-lock re-read of the format and the error order `docker_unavailable`, `not_initialized`, `engine_stopped`, `pool_upgrade_required` [D2, D6, D8].
- The per-name catalog `/pool/images/<name>/catalog.json` (`{"format":1,"name","current","versions":[{"id","dir"}]}`), written by temp file, flush and rename (`ImageVersions.CatalogScript`). The first version's files stay at the top of the image directory (`dir` "."); later versions live in `versions/<id>/`. The reader already accepts only `dir` "." or `versions/<id>` and already reads the manifest of a nested current version (`ImageCatalog.ListAsync`, `TryParseCatalog`) [D3].
- Version IDs `<name>@<yyyyMMddTHHmmssfffZ>`, allocated as max(clock, last + 1 ms) from the per-name high-water mark `/pool/images/.ids/<name>`, which survives removal (`ImageVersions.AllocateAsync`) [D4].
- `imageVersion` and `baseKnown` in `branch.json`; pinned create; plain and fixture reset to the recorded base; refusal of a removed or unknown base before any connection is closed (`BranchResetter.ReadBaseAsync`) [D5].
- Adoption of images and branches an older client wrote after the upgrade, by writing commands only, with the image lock tried exclusively without waiting (`ImageAdoption`) [D3a, D7].
- `publishWait` (`SQLBRANCH_PUBLISH_WAIT`, default `10m`, `1m`-`1440m` or `1h`-`24h`) and the error codes `catalog_busy` (exit 1) and `pool_upgrade_required` (exit 3) [D9].
- The corruption rules recorded under F4a design D3: unreadable catalog (D11), unreadable credentials with format-2 content (D12), `image rm` of an unreadable catalog during a dead upgrade only (D13, the narrower rule the code implements in `ImageRemover`), unreadable branch records left untouched by the upgrade (D14).
- Whole-name `image rm` on format 2: exclusive image lock, rename of the image directory to `.removing-<name>`, delete, `image.versions` from the catalog (`ImageRemover.RemoveAsync`).

**What F4a does not provide, and F4 adds:** a second version of a name (staging, publication, failure rules), a lock scheme that lets creates and resets run during an overnight build, waits for publication and removal, retention (`image prune`), version listing, `outdated`, `branch reset --latest`, export protection, and the nightly docs.

**Code facts that shape the design** (checked 2026-11-28):

- `ImageBuilder` takes the exclusive image lock `sqlbranch:image:<name>` at its start and holds it for the whole build (`ImageBuilder.cs` near line 235). `BranchCreator` and `BranchResetter` take it shared, non-waiting (`BranchResetter.cs` line 73). Every acquisition uses `@LockTimeout = 0` (`EngineLocks.TakeSql`, `TakeSharedSql`). Reused unchanged, a refresh would block every create and reset for the whole restore.
- `ImageSealer` creates `/pool/images/<name>` with `mkdir` and fails if it exists; it is first-version machinery (`ImageSealer.cs` line 34). `ImageVersions.FirstCatalog` writes a one-entry catalog. Neither can publish a second version unchanged.
- `ImageExporter` streams without any image lock, so a removal can race an export today.
- `ImageCatalog.BranchesOf` counts branches by image name, across all versions, from the record's `image` field.
- `BranchResetter.ReadBaseAsync` binds an unadopted legacy record against the **current** version and refuses unless its `dir` is "." (lines 209-214). After a refresh the current version is nested, so this binding would refuse a branch whose base still exists.
- `BranchResetter` prepares `next/`, drops, marks the record broken with the old base, moves and attaches, and only then writes the new base (lines 142-184).

## Goals / Non-Goals

Publish image versions without disturbing attached branches or blocking new creates for hours. Keep every base a branch can reset to. Every new option needs a finished format 2. The scheduler, storage secrets and masking SQL belong to the team. No new service, setting, error code or external dependency.

Non-goals: arbitrary version selection (`--version`, `name@id` operands for create, export or rm), a fixture API for latest, BACPAC replacement, automatic prune, dry-run or name filters for prune, performance guarantees, changing `init` or the credentials format.

## Decisions

### D1. Plain resets stay pinned

CLI and fixture resets restore the recorded base, as F4a already does. Only `branch reset --latest` moves a branch to the current version. The refusal for a removed or unknown base now names both fixes: `sqlbranch branch reset <name> --latest`, and `branch rm` plus `branch create` (maintainer decision D2, 2026-11-24).

Alternatives: reset to current by default (changes 0.2 behavior and makes fixture data depend on refresh timing); a `--version <id>` option (out of scope).

### D2. The new surface needs a finished format 2 (note question 1)

`--replace` (build and import), `image list --versions`, `image prune` and `branch reset --latest` work only on a finished format-2 pool. On a format-1 pool each exits 3 `pool_upgrade_required` naming `sqlbranch pool upgrade --yes` and that SqlBranch 0.2.x tools cannot use an upgraded pool. During an unfinished upgrade the write options exit 3 through F4a's existing fence; `image list --versions` is a read and keeps working, like `image list`. Order: exit-2 input and configuration checks, then `docker_unavailable`, `not_initialized`, `engine_stopped`, then `pool_upgrade_required` (F4a D8). Nothing here upgrades a pool, `init` keeps creating format 1, and every 0.2.2 command and option keeps its format-1 behavior.

The format-1 check is new code: F4a's guard only refuses an unfinished upgrade, not format 1 (`PoolUpgradeGuard.cs` line 10). Replacement uses F4a's pre-publication re-read only to confirm format 2: a finished format 2 never returns to an unfinished state, so the fallback that lets an in-flight first build publish the format-1 layout during an upgrade (`PublishesThroughCatalogAsync`, F4a D6 step 2) never applies to a replacement, and a replacement never overwrites anything through it.

Alternatives: upgrade implicitly on the first `--replace` (an irreversible step hidden in a nightly line; rejected by F4a D1); allow `--versions` on format 1 with one null row per image (a format-1 pool has no versions to show; the gate is clearer).

### D3. `--replace` is an upsert; plain commands still refuse (note question 2)

With `--replace` on a finished format-2 pool:

- **Name absent** (never built, removed, or removed with `--force`): build or import publishes the first version, exactly as without `--replace`, so the first night and later nights run the same command. The ID follows F4a's high-water mark, so a reused name keeps increasing.
- **Name present with a readable catalog**: seal with the final image name and publish a new current version (D5).
- **Name present as a legacy image** (top-level `manifest.json`, no catalog, written by an older client after the upgrade): adopt it first under the writer reservation, as every writing command does (F4a D7), so its files become the first version; then publish the new version.
- **Unreadable catalog** (F4a D11): exit 1 `operation_failed` naming `sqlbranch image rm <name>`, before staging anything.

Without `--replace`, build and import keep F4a's refusal of an existing name (`image_exists`, `ImageBuilder.cs` line 291, `ImageImporter.cs` line 247). Plain import's message now names `--as` and `--replace`; on format 1 it says `--replace` needs `sqlbranch pool upgrade --yes` first.

Alternatives: `--replace` requires an existing image (the first nightly run would need a different command, and a job after a forced removal would fail); a separate `image refresh` command (duplicates every build option).

### D4. Sources that can replace (note question 3)

Backup file, backup URL (Azure Blob, S3), scripts, and archive import. Every input check, post-script, recovery-model option, `--as`, `--backup-set` rule and storage-secret source of the same command without `--replace` applies unchanged and runs before Docker. `--from-bacpac` with `--replace` exits 2 `usage_error` before any Docker command, download or SqlPackage run (BACPAC replacement is the follow-up `add-bacpac-replacement`; F2 creating first versions on format 2 is not permission to replace them). `--replace` and `--versions` take no value: `--replace=yes` exits 2. System.CommandLine 3.0.0 accepts `--force=true` and a repeated boolean (F4a research note, point 6), so these flags reuse the raw-token check F4a added for `pool upgrade --yes`.

### D5. Staging and the commit point (note questions 4 and 12)

A replacement builds with the existing build ID, build lock and stale-build tracking. It seals into its own build folder, not into the image directory: `ImageSealer` gains a target directory, and the replacement seals into `/pool/build/<buildId>/sealed/` (files mode 444, then `manifest.json`). When restore, scripts, login and credential cleanup, staged-backup cleanup and sealing have all succeeded, publication runs under the writer reservation (D6) and, at the end, under the exclusive catalog hold:

1. Re-read the catalog. Allocate the ID with `ImageVersions.AllocateAsync`, which writes the high-water mark.
2. The sealed manifest's `name` MUST match the final image name before the move. With a different name, 0.2.2 `image list` hides the moved version. [Research note, spike environment](../../../docs/research/2026-11-19-image-refresh-facts.md#platform-spikes-task-group-1-run-2026-11-28). Use `mv -T` to move the sealed folder to `/pool/images/<name>/versions/<id>/` (same pool, so a rename), then flush it.
3. Write the catalog with the new entry appended and `current` set to the new ID, with F4a's `CatalogScript` (temp file, flush, rename, directory flush).

**The commit point is the catalog rename.** Before it, every failure (including cancellation and `publishWait` expiry) exits non-zero, removes `versions/<id>/` if step 2 ran and the build folder, and leaves the previous version current; the allocated ID stays a gap in the high-water mark, which F4a allows. A failed cleanup names the leftover path, and `status` lists it. After the rename the version is published and is never rolled back, because another create may already use it: a later failure (removing the build folder, a lost acknowledgement) exits 1 `operation_failed`, names the published ID and the leftover, and `status` lists the leftover. When the result of the rename is unknown (the exec failed without a clear answer), the writer re-reads the catalog under the reservation it still holds: listed means published, not listed means a pre-commit failure.

**Newest means publication order**, which is ID order. It is not the backup's age, the archive's `builtAt` (import keeps the producer's build time, `ImageImporter.cs` line 283) or the build start. Importing the same archive twice publishes two versions; there is no deduplication.

**Unlisted version folders.** A `versions/<id>/` folder that the catalog does not list is a leftover once no writer holds the name's reservation: either an unpublished version (its ID is above the catalog's current one) or a pruned version whose deletion did not finish (below it). The kind is a best guess from the ID relative to current: a failed publication's leftover reads as `pruned_version` once a later publication succeeds. The catalog is the record of what is published, so no separate journal is kept. The next replacement or prune of the name, holding the reservation and after releasing the exclusive catalog lock, deletes such folders; `status` lists them, with the kind, while no writer holds the reservation and shows them as part of a running build while one does. Only folders named `<name>@<stamp>` under `versions/` qualify; nothing else in the image directory is deleted on this rule.

`catalog.json.new` left by a crash before the catalog rename is also listed by `status` once the writer is gone. The next writer of that name removes exactly that temporary file under its reservation, before writing a new catalog, as in F4a D11. While the writer runs, status shows it as part of that operation. Replacement cleanup of build folders, unpublished versions and other leftovers runs after releasing the exclusive catalog lock and while still holding the writer reservation.

Alternatives: seal straight into `versions/<id>/` with the ID allocated at the start (the ID would not be the publication time the main spec promises); swap data files in place (exposes a mixed image); a symlink switch (0.2.2 readers and `docker cp` link handling unverified, and import refuses links); a journal file per operation (a second record that can disagree with the catalog). Spike 1.3 exercised these steps with a simulated writer on directory and loop-xfs pools across process kills and engine restarts. Power loss and the product publication code remain unverified.

### D6. Locks (note questions 5 and 6)

The scheme was confirmed in the 2026-11-24 review (maintainer decisions 2-6 and D1-D5); this revision maps it onto F4a's code.

- **Writer reservation** is F4a's exclusive image lock `sqlbranch:image:<name>`, unchanged for builds, imports, removal and adoption. A replacement takes it at its start, before it stages anything, and holds it until publication and cleanup end; prune and `image rm` take it too. Its holder also takes a shared marker lock `sqlbranch:image-holder:<name>:<kind>` (kind `build`, `import`, `prune` or `removal`); a command that cannot get the reservation tests the four markers with `APPLOCK_TEST` to name the holder kind in its message (maintainer decision D1).
- **Catalog lock** `sqlbranch:catalog:<name>` is new. On a finished format-2 pool, `branch create` and `branch reset` take it **shared instead of the shared image lock**, from version selection through attach and the record write. On format 1 and during an unfinished upgrade they keep F4a's image-lock path, so F4a's "A failed image lock is checked against the pool format" rule and the upgrade's wait are unchanged. Adoption still tries the image lock exclusively without waiting (F4a D7). Publication, `image rm` and prune take the catalog lock exclusively, only around a check and their catalog rename (publication: the catalog re-read, ID, move and rename of D5; rm and prune: the scan of branch records and the rename), never around file deletion.
- **Creates, resets and exports meeting an exclusive catalog hold** retry with `@LockTimeout = 0` every 250 ms for a fixed 30 seconds, never queueing, then exit 1 `catalog_busy` naming the image (maintainer decisions 2 and D3). Keep the exclusive hold well under this fixed retry. Any catalog-lock holder that reads branch records must read them all in one batch, never one process per record (D8).
- **Waiting without blocking readers.** A publisher or `image rm` never issues a waiting exclusive request: it polls `@LockTimeout = 0` every 250 ms, with stderr progress every 30 s, until it gets the lock or its deadline passes (D7). Because no exclusive request is queued, a create or reset that arrives meanwhile gets its shared lock at once and uses the version current when it starts. A steady stream of overlapping creates can keep a publisher out until `catalog_busy`; accepted, the nightly job is rerun, and `docs/images.md` says so (maintainer decision 6). Spike 1.2 confirmed that a waiting exclusive request queues a new shared request and a timeout-zero poller does not.
- **Export lock** `sqlbranch:export:<versionId>` on a finished format-2 pool only: export takes the catalog lock shared for a moment to select the current version, takes the export lock shared for that version before it releases the catalog lock, and holds it until the last byte is read. Prune skips a version whose export lock is held. A publication during an export does not affect it. Format 1 and an unfinished upgrade keep the existing export path without these locks; export keeps working during the upgrade. `image rm` keeps F4a behavior towards a running export: it does not wait for it, and the export fails as in F3 today.
- **Lock order** is always branch, writer reservation, catalog, export. Branch removal deletes its record last.

What happens when the writer reservation is held:

| Arriving command | Holder | Result |
|---|---|---|
| replacement build or import | build or import | exit 1 `image_exists` at once (overlapping replacements, unchanged from F4a's builds) |
| replacement build or import | prune | before staging, poll up to `publishWait`, then exit 1 `catalog_busy` naming the prune (maintainer decision 3) |
| replacement build or import | removal | exit 1 `catalog_busy` at once, naming the removal, before staging (maintainer decision D1) |
| `image rm` | build, import, prune or removal | exit 1 `catalog_busy` at once, naming the holder kind (maintainer decision D5) |
| `image prune` | any | skip the name, reason `image_busy`, `version` null (maintainer decision D5) |
| a command that must adopt a legacy image | any | exit 1 `catalog_busy` naming the image, as F4a specifies; prune skips the name without waiting with reason `image_busy`, `version` null, and exits 0 if nothing else failed |
| any combination, holder kind unknown (no marker held any more, or an adopting command, which takes no marker) | | exit 1 `catalog_busy` at once with "another operation" (maintainer decision D4); prune skips with `image_busy` |

Removal versus build or import: `image rm` used to report F4a's generic `operation_failed` text when the image lock was busy; on a finished format-2 pool it now reports `catalog_busy` with the holder kind. On format 1 the 0.2.2 message stays.

Alternatives: keep the single exclusive image lock through masking (blocks creates for hours); a blocking exclusive request for publication (may queue new creates behind it); creates waiting `publishWait` on a brief hold (a fixture would stall for minutes behind a millisecond rename); prune waiting (a nightly prune overlapping a long build would stall; maintainer decisions 3 and 5 prefer skip and exit 0). F4a measured that session locks of a killed client are free within 102 ms (research note 2026-11-24, task 1.1, `kill -9` of the client process); a dead network connection or an engine restart was not measured, and spike 1.2 measured queueing and workload interference (D14).

### D7. What `publishWait` bounds (note question 7)

`publishWait` bounds each wait phase separately, from the moment that phase starts: a replacement's wait for a running prune before staging, a replacement's wait for running creates and resets before publication, and `image rm`'s wait for running creates and resets. A replacement can therefore wait at most twice, hours apart. Prune never waits. Adoption keeps F4a's non-waiting rule. Each phase prints a progress line on stderr naming the image and what it waits for. On expiry the command exits 1 `catalog_busy`, publishes or removes nothing, and cleans its own staged files. Ctrl+C during a wait exits non-zero with the same cleanup. A conflict with another writer is decided by the D6 table, never by the wait. Tests use a fake clock; Docker tests check release of real locks.

Alternatives: one deadline per command (a long restore would eat the publication wait); no wait for prune (a nightly build that starts while a prune deletes old versions would fail every time the jobs overlap).

### D8. Retention (note questions 8, 9 and 10)

`image prune --keep <n>`: `--keep` is required, exactly once, ASCII digits only, leading zeros allowed, 1 to 2147483647. No operand, no name filter and no dry-run in this release. For every image name in ordinal order, keep the newest n versions (the current one included) plus every version that is a branch's base, with no cap; remove the rest. `removed` lists IDs name by name, oldest first; `skipped` entries are `{image, version, reason}`. Freed bytes are not reported: manifest sizes are logical sizes, and on a thin pool deleting a version may free less (shared blocks). Prune never runs automatically, and never deletes anything to make room for a build.

**What pins a version.** Before processing the first name, prune reads every branch record once, whatever its state (online, offline, broken, expired). If any is unreadable or has an invalid image name, it exits 1 `operation_failed`, names the record and `sqlbranch branch rm <name>`, and deletes nothing for any name (`removed` []). Use one batched read for the initial scan and one for each recheck under an exclusive catalog hold. With 1,000 records, one process per record held the lock for 19.1 s idle and 19.9 s under load, just 0.1 s below the 20 s review threshold. One `tail` or `tar` read took 0.08–0.17 s. [Research note, spike 1.2](../../../docs/research/2026-11-19-image-refresh-facts.md#platform-spikes-task-group-1-run-2026-11-28). If a record becomes unreadable mid-run, prune stops with the same error and keeps IDs already removed in `removed`; it removes nothing further.

After adoption, the pin rules are:

| Record | Pins |
|---|---|
| `imageVersion` ID, `baseKnown` true | that ID |
| `imageVersion` null, `baseKnown` true (removed before the upgrade) | nothing |
| `baseKnown` false (unknown base) | nothing (maintainer decision 4) |
| no base fields (written by an older client, not adopted yet) | adopt before pruning that name; pin the first version only if F4a's binding rule succeeds (D10) |
| unreadable, or an invalid image name | stop with exit 1 `operation_failed`; initial scan: `removed` []; later recheck: retain progress |

Fail closed for all names because a record names its image only inside the file. A branch with an unknown base keeps its data; its fix is `branch reset <name> --latest` or `branch rm` plus `branch create`.

**Adoption.** Before pruning a name, adopt a legacy image and its legacy branch records as an image-changing command under F4a D7. Try the name's exclusive image lock (the writer reservation) without waiting; prune skips a held reservation with `image_busy` (D6). An adopted image gets its first ID as max(command start time, last allocated ID + 1 ms). Bind a legacy branch to the retained top-level first version only when its `createdAt` is at or after that manifest's `builtAt`; a missing image gives a removed base, otherwise an unknown base. Never bind it to a newer version. Try branch locks without waiting before the reservation when writing those records (D6); if any is busy, skip the name with `image_busy` and exit 0 if nothing else failed.

**Per name**: try any branch locks needed for adoption first without waiting (held: skip the name, `image_busy`); try the writer reservation without waiting (held: skip, `image_busy`); adopt legacy items; remove a leftover `catalog.json.new` under the reservation before writing, as in F4a D11; try the catalog lock exclusively without waiting (held by a create or reset: skip, `catalog_busy`); an unreadable catalog (F4a D11): skip, `catalog_unreadable`, because `status` already reports it and `image rm` is its fix. Recheck every branch record under the hold; validate all first-version manifest names and files before unlisting; skip any candidate whose export lock is held (`export_in_progress`); rewrite the catalog without the removed entries and release the catalog lock. Only then delete leftover unlisted `versions/<id>/` folders (D5) and the pruned files, still holding the writer reservation. Release the reservation after deletion. Replacement cleanup of unlisted `versions/<id>/` folders follows the same order; it leaves first-version leftovers alone. Prune keeps the reservation through deletion so that an `image rm` cannot rename the directory under it. Skips exit 0.

**The first version** (`dir` "."): before unlisting or deleting any file of this version, validate every manifest name as a plain file name directly under `<image>/data/`, naming a regular file, not a link. Reject empty names, `.` and `..`, absolute paths and names containing `/` or `\`; reject a linked data directory or any linked or non-regular target. Pool manifest reads do not enforce this today: only archive import checks plain names, and a 0.2.2 client can write a pool manifest. On any violation, exit 1 `operation_failed` naming the image and offending file; delete nothing for that version and stop the whole run, keeping IDs removed for earlier names in `removed` and removing nothing further. Apply the same check on leftover cleanup. After validation and unlisting, prune deletes only the files the top-level `manifest.json` names, then `data/` if it is empty, then that manifest. This data deletion never touches `catalog.json` or its temporary file (temporary-file cleanup is separate, above), `versions/`, `/pool/images/.ids` or any other entry of the image directory. A top-level `manifest.json` in a directory whose catalog has no "." entry is the leftover of an interrupted first-version prune, listed by `status` and finished only by the next prune of the name. A replacement leaves these first-version leftovers alone; status may still list them. The `.ids` record stays even when a name has nothing left but its current version.

Failures: an unlisting failure exits 1, keeps that version listed and intact, and stops; a deletion failure exits 1, still lists the ID in `removed`, names the leftover, and the next run finishes it.

Alternatives: a fixed cap on pinned versions (could destroy a branch's last reset source); keep a version for unknown-base branches (no reset can use it); skip only the name with an unreadable record (the record does not say which name it pins); delete the first version's directory (it is the image directory, holding the catalog and every later version).

### D9. `image rm` keeps its whole-name meaning (note question 11)

On a finished format-2 pool `image rm <name>` still removes every version by F4a's single rename of the image directory. F4 adds only the lock behavior: take the writer reservation (held: D6 table), poll the catalog lock exclusively up to `publishWait` (D7), and under that hold check branches and rename, so a create that finished during the wait counts. Branch protection stays F4a's: any branch whose record names the image blocks a removal without `--force`, whichever version it pins, including a pin to a version that a reused name no longer lists. `--force` keeps branches online with their data, but they can no longer be reset plainly, only with `--latest` once the name has a current version again. `image.versions` lists every removed ID, newest first. A deletion failure after the rename keeps F4a's behavior: the command names `.removing-<name>`, `status` lists it, and the next `image rm` of that name says to delete that folder first. `name@id` stays invalid as an image name (F4a "Version IDs are not image names"); removing one version is prune's job.

Alternatives: per-version removal (`name@id`, deferred); a journalled automatic retry of the deletion (the earlier draft; F4a already unlists before it deletes and reports the leftover, see "Questions for the maintainer").

### D10. Reset to latest, recovery, and legacy branches (note question 13)

`branch reset <name> --latest` resolves the current version once under the shared catalog lock and keeps that lock until the record is written, so prune and publication cannot change the target meanwhile. It runs F4a's sequence unchanged: clone into `next/` with the existing free-space, `requireThin` and explicit-copy checks, drop, mark the record broken **with the old base**, move and attach, and only then write the new base. It keeps the branch name, connection details, explicit copy policy, labels and expiry. It also works when the old base was removed or is unknown, or the record has no base fields, as long as the name has a current version; with no current version it exits 1 `image_not_found` before closing any connection.

**The durable recovery target is the recorded base.** No new journal: until a successful attach and record write, the record names the old base, which keeps it pinned for prune. A plain retry of a broken branch restores the old base; `--latest` restores the version current at retry time. A crash after attach and before the record write leaves a broken record with the old base and attached new files; a plain retry resets to the old base, `--latest` to current. Before the drop every failure removes `next/` and leaves the branch online on its old base.

**Legacy branch records after a refresh.** For a record without base fields (written by an older client after the upgrade), F4a binds against the current version and refuses unless its `dir` is "." (`BranchResetter.cs` lines 209-214). After a refresh that refuses a branch whose base still exists. F4 binds such a record against the catalog entry with `dir` "." while it is listed, with F4a's `createdAt` at or after `builtAt` rule; if that entry was pruned or the rule fails, the base is unknown. It never pins such a branch to a newer version. Prune adopts such records before pruning the name and keeps the "." entry only when the binding rule succeeds (D8).

Alternatives: write the new base before the attach (a failed attach would leave a record pointing at a version the branch never held, and prune could drop the old one); bind legacy branches before every publication (a refresh would have to lock and rewrite branch records it does not own).

### D11. Listing and the behind marker (note question 14)

`image list` keeps one row per name describing the current version; its `branches` count stays F4a's per-name count, so it sums across versions. `image list --versions` lists one row per retained version, names in ordinal order, newest first within a name: `name`, `version`, `current`, `sizeBytes` (the sum of the sealed file lengths in that version's manifest, a logical size), `branches` (records whose `imageVersion` is that ID, any state; unadopted legacy records count on the "." entry by D8's rule when the binding rule succeeds) and F4a's `catalogReadable`. A legacy image not adopted yet gives one row with `version` null and `current` true; an image with an unreadable catalog gives one row with `version` null, `current` false and `catalogReadable` false. The listing reads a snapshot without locks and never adopts (F4a D3a); during a publication it shows the old or the new current, never a mix.

`branch list` adds `outdated`, independent of `imageRemoved`: on format 2, true when the base is a retained version that is not current, false when it is the current version, null when the base is removed, unknown, or the record has no base fields yet; on format 1 null, because a format-1 pool has no versions to compare. Text output shows "behind" for true.

Alternatives: report source build time per version (the ID already is the publication time; `image list` keeps `builtAt` for the current one); `outdated` false for unknown bases (hides that the branch cannot be reset plainly).

### D12. Free space (note question 16)

A replacement checks space with the rules of a first build of its source (before staging, before restoring), counting retained versions as used space because they are files in the pool. A failed pool-space check exits 1 `pool_full` with measured free bytes and known required bytes. Growth that fills the pool during a post-script exits 1 `script_failed`. If the disk backing a loop-xfs pool file fills during restore, the pool still reports free space. With no measured free or required bytes for the outer disk, the build exits 1 `operation_failed` with the engine's write error. D5 cleanup preserves the old versions, and the pool recovers when space returns. [Research note, spike 1.1](../../../docs/research/2026-11-19-image-refresh-facts.md#platform-spikes-task-group-1-run-2026-11-28). A copy-mode `--latest` reset checks the size of the target version. No command prunes pins to make room. In copy mode every retained version is a full set of files; `docs/images.md` gives the budget: current plus retained versions plus one staging copy plus branch copies.

### D13. Corrupt metadata and older clients (note questions 17, 18 and 21)

F4a's D11-D14 apply to every new command: an unreadable catalog makes replace, `--latest` and export of that name exit 1 `operation_failed` naming `sqlbranch image rm <name>`, `--versions` shows the row, prune skips it (D8), and `image rm` stays the fix (during an unfinished upgrade only when the upgrade is dead, as `ImageRemover` implements D13). An invalid `.ids` record makes publication fail before the commit point (`AllocateAsync` already refuses it); nothing resets a high-water mark. A catalog entry whose `dir` is not "." or `versions/<id>` makes the whole catalog unreadable (F4a's reader already does this). Unreadable branch records: prune fails closed (D8); create, reset and `--latest` keep F4a's refusal.

Older clients: the F4a fence is unchanged and F4 adds no new fencing. 0.2.2 `image list` and `image export` keep running on an upgraded pool while the engine runs (F4a research note, 2026-11-24 runs). They read the top-level files: after a refresh they show or export the first version while it is retained, and once prune removes it they no longer list the name and their export of it fails. F4a's proposal says old clients do not list images first built after the upgrade; the code seals first versions at the top of the image directory (`ImageSealer.cs` line 42, `dir` "."), so they do list them (inferred from the code, rechecked in task 9.2). The docs and release notes state the corrected behavior. Plain fixture resets stay pinned; SqlBranch.Testing gets no latest API, and its reset failure names the CLI `--latest`. F4 does not claim to find old processes: the docs keep F4a's advice to stop 0.2.x tools and test runs before the upgrade.

### D14. Branch workload during a refresh (note question 15)

The specs promise only what a test can assert: attached branches keep reading and committing during restore, masking and publication, and creates and resets are not blocked by a running build. They promise nothing about latency or throughput. The docs publish the thin-pool measurements in maintainer question 1 as results from one machine under emulation.

### D15. Nightly composition (note question 19)

The pool is upgraded once, as a setup step outside the scheduled job. One scheduled writer per image name, on a dedicated build pool; overlapping jobs of the same name resolve by the D6 table (the loser exits `image_exists`). With the masking script trusted and storage secrets injected by the scheduler through the existing secret environment variables, never in arguments:

```sh
set -eu
sqlbranch image build shop --replace --from-bak https://acme.blob.core.windows.net/backups/shop.bak --post-script mask.sql
sqlbranch image export shop --to https://acme.blob.core.windows.net/images/shop.sbimg --force
```

A failed build skips export, and F3 keeps the previous archive when an export fails. Export writes the version current when it starts; with one writer per name that is the version the same job just published. A developer runs `sqlbranch image import shop.sbimg --replace` (the first time and every time, D3), then opts in with `sqlbranch branch reset dev1 --latest`, which discards local edits. Retention is the team's choice: the docs show `image prune --keep 2` as an explicit separate step and say it never removes a pinned version. The verified launchd example must set `PATH` explicitly (default tool discovery exited 127) and say that secrets set in `EnvironmentVariables` appear in clear text in the plist and in `launchctl print`. Mark macOS cron (crontab installation stalled at a likely macOS privacy prompt), Linux cron, scheduled CI and Windows Task Scheduler "not verified". [Research note, spike 1.4](../../../docs/research/2026-11-19-image-refresh-facts.md#platform-spikes-task-group-1-run-2026-11-28). The real Azure Blob and S3 release gates in `docs/roadmap.md` stay open until a real run covers the recipe; local Azurite and MinIO runs do not close them.

### D16. Docs and release notes (note question 20)

F4 adds its items to the existing 0.3 `CHANGELOG.md` entry F4a wrote: the new commands and options, that they need `sqlbranch pool upgrade --yes` first, that build and import of an existing name still refuse without `--replace`, the corrected 0.2.2 `image list`/`image export` behavior (D13), and F4a's warnings, which stay (fixed 0.2.x error text, tests skipping silently on the 0.2.x availability check). Help, CLI metadata and the generated agent skill change with each option. `docs/images.md`, `docs/branches.md`, `docs/testing.md`, `docs/engine.md`, `docs/configuration.md` (what `publishWait` now bounds) and `docs/cli-output.md` change in the task group that lands the behavior.

## JSON output

The schemaVersion 1 envelope, error object, exit codes and existing fields stay. F4a's fields (`version`, `imageVersion`, `image.version`, `image.versions`, `catalogReadable`, `poolFormat`) keep their meaning. New fields only:

| Command | Change |
|---|---|
| image list | Unchanged shape. On format 2 `branches` counts branches of every version of the name (already so in F4a). |
| image list --versions | `versions`: `name`, `version` (null for a legacy or unreadable row), `current`, `sizeBytes`, `branches`, `catalogReadable`. |
| image build --replace, image import --replace | Same `image` object as without `--replace`; `image.version` is the new ID. |
| image rm | `image.versions` newest first. |
| image prune | `removed` (IDs), `skipped` (`image`, `version`, `reason`: `export_in_progress` with the ID; `image_busy`, `catalog_busy` or `catalog_unreadable` once per name with `version` null); both kept on exit 1 next to `error`. |
| branch list | `outdated` (true, false or null). |
| status | New mismatch kinds `unpublished_version` and `pruned_version` (image name and path, no content). |

## Error codes

No new codes. `pool_upgrade_required` (exit 3) for the new options on format 1 and the write options during an unfinished upgrade; `catalog_busy` (exit 1) for each case in D6 and D7; `usage_error` and `invalid_name` for bad input; `image_not_found` for a removed or unknown base (naming `--latest`) and for `--latest` with no current version; `image_exists` for an occupied name without `--replace` and for overlapping replacements; `image_in_use` for a protected removal; `pool_full`; `operation_failed` for unreadable records or catalogs, unlisting or deletion failures and post-commit failures. Build-source and engine errors are unchanged.

## Risks / Trade-offs

- **0.2.2 list and export on a format-2 pool** show or export the first version while it is retained and lose the name once it is pruned. Documented, not blocked.
- **Publisher starvation** under a continuous stream of creates ends in `catalog_busy`; accepted (maintainer decision 6). Spike 1.2 measures it.
- **Create or reset failing with `catalog_busy`** if an exclusive catalog hold lasts over 30 seconds. D8 requires a batched reference check.
- **One bad branch record blocks prune** for every name until it is removed. The message names `sqlbranch branch rm <name>`.
- **Space.** Retained versions count as used space; spike 1.1 records the phase measurements and D12 covers exhaustion.
- **Crash safety.** Spike 1.3 covered process kills and engine restarts in the simulated publication and prune sequences. Host power loss remains unverified.
- **Schedulers.** Only launchd was verified (D15).

## Questions for the maintainer

Answered 2026-11-28: the maintainer approved the specs and took the default for all four questions below.

1. **Acceptance limit for branch slowdown during a refresh.** Reported to the maintainer 2026-11-28. During restore, commit p95 rose from 2.3 to 20.7 ms (about 9×, range 15.7–23.4 ms across six runs), read p95 from 0.6 to 1.4 ms (about 2.3×), and throughput fell from 240 to 177 commits/s. The masking window was undisturbed (commit p95 2.4 ms), with zero lost writes across the workload. The approved default stands. The specs set no performance limit, and the docs publish these numbers as measurements on one machine under emulation. [Research note, spike 1.2](../../../docs/research/2026-11-19-image-refresh-facts.md#platform-spikes-task-group-1-run-2026-11-28).
2. **Retry of an interrupted `image rm`.** The reviewed 2026-11-24 design had a journal so that a second `image rm` cleaned the leftovers and stopped at a successor. F4a shipped unlist-then-delete with a named `.removing-<name>` leftover that `status` lists and that the user deletes. Default I would take: keep F4a's behavior (D9) and drop the journal from F4.
3. **`outdated` on a format-1 pool.** The reviewed draft said false when the image exists and null when it was removed. Default I would take: null on format 1 (D11), because a format-1 pool has no versions and false would read as "up to date".
4. **0.2.2 export after a refresh.** A 0.2.2 `image export` on the build pool silently exports the first, older version after a refresh while it is retained. Default I would take: a docs and release-notes warning only, no new fencing.
