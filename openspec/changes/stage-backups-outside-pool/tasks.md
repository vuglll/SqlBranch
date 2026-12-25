# Tasks

## 1. Stage outside the pool

- [ ] 1.1 Add a small class for the staging folder of design D1: create, list and delete as root, and choose the place (D2). Verify: unit tests with the fake runtime for owner, mode, the name pattern, a refused bad id, and the place at exactly backup size + 1 GiB and one byte below.
- [ ] 1.2 Use it in `BuildBackupSourceAsync`, for both places. Delete the copy right after the restore and in the cleanup, and remove the delete before publishing a replacement. Verify: unit tests for the order (restore, delete, first script) and for a failure and a cancel at each step up to the restore; existing tests for URL, script, BACPAC and import-folder builds pass, changed only where they name the old path.
- [ ] 1.3 Add integration tests for "Staged copy after a build", "Staged copy during a post-script" (also with `--replace` on a format-2 pool), "Script writes over another build's backup" and "Script looks for another build's backup". Run the overwrite test for both places, and also with `RESTORE ... WITH REPLACE, MOVE` onto the copy. Verify: green with `SQLBRANCH_IT=1` on a thin and a copy pool.
- [ ] 1.4 Update the build steps in `docs/images.md`, the disk space line in `README.md` (the pool needs about the size of the data files, often several times the compressed backup; Docker's disk needs the size of the backup), the pool layout in `docs/engine.md`, and `CHANGELOG.md`. Verify: the paths and sizes match the code.

## 2. Fail early, with a size that fits

- [ ] 2.1 Read the first 1 MiB and check the space before the copy (design D3, D4). Inspect an import-folder backup before hashing it. Verify: unit tests for every scenario of "Build checks space before staging" and "Build checks space before restoring", for `--backup-set 2`, and that a failed early read never changes the final error.
- [ ] 2.2 Add the `poolSize` hint (design D5) to the check for restored files, for local and URL builds. Verify: unit tests for the 80 GiB example giving `100GB`, for a `plain` pool without the hint, and for a copy that had to go to the pool.
- [ ] 2.3 Add integration tests on a small `loop-xfs` pool: a backup that fits only without its copy builds with exit code 0, and one that does not fit exits 1 with no `docker cp` of the backup. Verify: green with `SQLBRANCH_IT=1`; the first test fails on the code before this change.
- [ ] 2.4 Update "Space" in `docs/images.md` and the `pool_full` row in `docs/cli-output.md`. Verify: the message in the docs is the same as in the code.

## 3. Leftovers

- [ ] 3.1 Remove dead copies at the start of `image build` (design D7). Verify: unit tests for a dead build, a running build, a file with another name, and a failed delete that only warns.
- [ ] 3.2 List them in `status` as `staged_backup`. Verify: unit tests for the text and JSON output, a running build, a missing folder, and no token in the output.
- [ ] 3.3 Extend `KilledBuildIntegrationTests`: kill the client during the copy, check `status`, stop and start the engine, run another build, check `status` again. Verify: green with `SQLBRANCH_IT=1`.
- [ ] 3.4 Document the new kind in `docs/engine.md` and `docs/cli-output.md`. Verify: the JSON example matches real output.

## 4. Integration checks

- [ ] 4.1 Run the full suite with `SQLBRANCH_IT=1` on native Linux with `loop-xfs` and with `plain`, and on Docker Desktop. In one run on each, build with an engine created by 0.2.2. Verify: green, with skips listed, and `df` of `/` and `/pool` for each host added to the facts note.
- [ ] 4.2 Run the 0.1 bench again (StackOverflow2013, 14.8 GB backup, 50.78 GiB of files) with the default 60 GB pool, on a machine with room for it. Verify: exit code 0, and the time and lowest free pool space are in the facts note.
- [ ] 4.3 Clean build with warnings as errors, all unit tests green, and `openspec validate stage-backups-outside-pool --strict` passes. Verify: commands and results recorded.
