# Proposal

## Why

`image build --from-bak` copies a local backup into the pool and then restores it there, so the pool must hold the backup and the restored files at once. In the 0.1 bench a 14.8 GB backup of a 50.78 GiB database failed on the default 60 GB pool, although the restored files alone would have fit. The error also came late, after the whole copy.

## What Changes

- The copy goes to the engine container's own disk instead of the pool. This works in existing engines, with no new mount and no new `init`.
- The build reads the size of the restored files from the first 1 MiB of the backup. A pool that is too small now fails in seconds, not after the copy.
- The copy still goes into the pool, as today, when the engine's disk has too little room. A managed pool grows on the host's disk, so there the restored files count too.
- Builds copy one backup at a time, so two builds cannot both count on the same free space. The second one waits.
- `pool_full` names the space needed and, on a managed pool, a `poolSize` that fits.
- The copy is deleted right after the restore, before any script runs. A copy left by a killed build is listed by `status` and removed by the next `image build`.
- A build script cannot overwrite another build's copy, and cannot find its path.

## Release and prerequisites

Release 0.3 (0.3.0) in `docs/roadmap.md`. This is a follow-up fix with a draft in `docs/feature-drafts.md`, not a row of the feature queue. Its "Needs first" is 0.1 archived, met on 2026-11-17. It also builds on `harden-credentials-file` (archived 2026-12-25) for commands that run as root in the engine.

The draft suggested `/var/opt/mssql/staging`. That path is the pool's own `engine` folder, so it would not help. Facts, sources and measurements: [facts note](../../../docs/research/2026-12-25-backup-staging-facts.md), checked 2026-12-25.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `images`: where a local backup is staged, the space checks, the `pool_full` message, and protection and removal of the copy.
- `engine`: `status` lists a leftover copy.

## What stays the same

| Path | Change |
|---|---|
| Local `.bak`, with or without `--replace`, pool format 1 or 2 | New place, earlier check |
| `.bak` under `<pool>/import/` | Only the `pool_full` message. Still used in place and kept |
| Backup URL | Only the `pool_full` message |
| SQL scripts | Only removes leftover copies at the start |
| BACPAC, `image import` | None |
| Protection of the password file | None |

Exit codes, error codes and pool formats do not change. `status --format json` gets one new mismatch kind, `staged_backup`.

## Out of scope

- Resizing a pool.
- Restoring without any copy from a path outside the pool.
- Reserving disk space for a restore. Two builds that restore at the same time can still fill the host's disk.
- Removing the `/pool/build/<id>` folder of a killed build. `status` lists it, as today; a draft is in `docs/feature-drafts.md`.

## Not verified yet

| Fact | Settled by |
|---|---|
| The 50 GB bench passes on the default 60 GB pool | Task 4.2 |
| Reading the file list from 1 MiB on other SQL Server versions. Microsoft does not document it | No test needed: if the read fails, a managed pool stages in the pool, as today |
| Staging and `df` on native Linux with a `loop-xfs` pool | Task 4.1 |
