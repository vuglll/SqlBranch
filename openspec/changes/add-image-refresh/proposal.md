# Proposal

## Why

A team needs a fresh masked image each morning while developers finish work on yesterday's branches. This change implements feature F4 (`add-image-refresh`) of release 0.3 in `docs/roadmap.md`: a scheduled build publishes only a complete image version, and each developer chooses when to discard branch edits and move to it.

Written 2026-11-24, revised 2026-11-28 against what `add-pool-format-upgrade` (F4a) shipped; the questions and code comparison behind the revision are in [the 2026-11-28 note](../../../docs/research/2026-11-28-image-refresh-open-questions.md).

Prerequisites, checked 2026-11-28 against `docs/roadmap.md` and `openspec/changes/archive/`:

- F4's "Needs first" is "0.1 archived; F4a `add-pool-format-upgrade` archived". 0.1 was archived 2026-11-17. F4a was archived 2026-11-28 (`openspec/changes/archive/2026-11-28-add-pool-format-upgrade/`), and its requirements are in the main specs this change modifies. F4 has no spike gate of its own beyond its task group 1. F4a and F4 ship together in 0.3 (maintainer decision 1, 2026-11-24); one 0.3 `CHANGELOG.md` entry covers both.
- The nightly recipe also uses F1 (cloud restore, post-build scripts) and F3 (archive export and import), both archived 2026-11-19. F2 (BACPAC source) was archived 2026-11-20.
- BACPAC replacement stays out: `add-bacpac-replacement` in `docs/feature-drafts.md` needs F4's version publication and can start after this change is archived.

**Reused from F4a, not rebuilt here:** pool format 2 and `pool upgrade --yes`; the per-name catalog with the first version at the top of the image directory and later versions in `versions/<id>/`; the version-ID format, allocation and per-name high-water marks under `/pool/images/.ids/`; branch bases (`imageVersion`, `baseKnown`) and pinned plain and fixture resets; adoption of items older clients wrote; the format re-read after locking and the error order; `publishWait`; the error codes `catalog_busy` and `pool_upgrade_required`; and F4a's rules for unreadable catalogs, credentials and branch records.

## What Changes

The new options and commands need a finished format-2 pool. On a format-1 pool they exit 3 `pool_upgrade_required` naming `sqlbranch pool upgrade --yes`; during an unfinished upgrade the write options exit the same way through F4a's fence. Nothing here upgrades a pool.

- `--replace` on backup, backup URL and scripts builds and on `image import`: publish a new current version after every build step succeeded, or the first version when the name is absent. BACPAC builds refuse `--replace`. Plain build and import still refuse an existing name.
- A replacement stages privately and publishes with one catalog rename. A failure before it keeps the previous version current; a failure after it keeps the new version and reports the leftover.
- Creates and resets of a name are no longer blocked by a running build of it: on format 2 they take a new shared catalog lock instead of the image lock. Publication and `image rm` wait up to `publishWait` for running creates and resets without blocking new ones; brief exclusive catalog holds make a create, reset or export retry for 30 seconds.
- `image list --versions` and `image prune --keep <n>`, which keeps the newest n versions per name plus every version a branch uses, with no cap, skips busy names, and fails closed on an unreadable branch record.
- `image rm` keeps its whole-name meaning; on format 2 it reports every removed version, newest first, and follows the new waits.
- `image export` protects the version it reads from prune.
- `branch reset <name> --latest` moves a branch to the current version; plain CLI and fixture resets stay pinned. `branch list` gains `outdated`. Legacy branch records bind to the first version, not to the newest.
- `status` lists unpublished and partly pruned version folders.
- The agent skill tells agents not to run `image prune` unless the user asks, and marks `--latest` as discarding local edits.
- Docs for cron, scheduled CI, launchd and Windows Task Scheduler jobs, the nightly build-mask-export recipe and the developer import and reset steps.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `images`: replacement for each source, publication and its failure rules, waits, version listing, prune, removal across versions, import `--replace`, export version selection, nightly docs.
- `branches`: reset to latest and its recovery, the behind marker, legacy binding after a refresh, the catalog-hold retry, the `--latest` hint on a refused reset.
- `configuration`: `publishWait` is one limit per wait phase.
- `engine`: the format-2 gate for the new surface, and status of interrupted version work.
- `test-fixtures`: reset stays on the pinned base across a refresh, and the `--latest` hint.
- `agent-skill`: a guardrail for `image prune`, and reference entries for `image prune` and `branch reset --latest`.

## Impact

Core image and branch operations, lock scheme, CLI metadata, status, JSON fields and user docs change. No new error code and no new setting. On-pool metadata keeps F4a's formats; only `versions/<id>/` folders and catalog entries are added.

**Behavior changes on a format-2 pool**: creates and resets take the catalog lock instead of the image lock; `image rm` meeting a running build reports `catalog_busy` instead of `operation_failed`; a legacy branch record is bound against the first version instead of the current one.

**Older clients.** 0.2.2 `image list` and `image export` keep running on an upgraded pool while the engine runs. They see the first version while it is kept: after a refresh they list or export an older version than the current one, and after prune removes the first version they no longer list the name. F4a's proposal says they do not list images first built after the upgrade; the code puts first versions at the top of the image directory, so they do (task 9.2 rechecks it and the docs are corrected). Documented, not blocked. F3 archives keep carrying one manifest and its files.

**Not verified yet**: peak space per phase, branch workload impact, how SQL Server queues application-lock requests, and crash safety of the version move, catalog rename and prune unlink. F4a's checks covered only the credentials rename and lock release after a process kill (2026-11-24 note). Spikes 1.1-1.3 settle the rest as the first task group after approval. Real scheduler runs are spike 1.4; launchd and Task Scheduler examples may ship marked "not verified". The real Azure Blob and S3 release gates in `docs/roadmap.md` stay open. See [the dated research note](../../../docs/research/2026-11-19-image-refresh-facts.md).

## Out of scope

Built-in scheduling, automatic branch resets, arbitrary version selection (`--version`, `name@id` for create, export or rm), a fixture API for latest, archive history, incremental builds, automatic prune, prune dry-run or name filters, deduplication of identical imports, BACPAC replacement (`add-bacpac-replacement`), performance guarantees, detecting running 0.2.x processes, and everything F4a owns: pool formats, the upgrade, the catalog format, version-ID allocation, the branch base fields, `publishWait` and `init` creating format-2 pools.

## Decisions for the maintainer

Four questions remain, each with the default the implementer will take: see "Questions for the maintainer" in `design.md`.
