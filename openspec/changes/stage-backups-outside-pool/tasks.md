# Tasks

## 1. Stage outside the pool, and fail early

- [x] 1.1 Add a small class for the staging folder of design D1: create it, list it and delete one file as root, and choose the place (D3). Verify: unit tests with the fake runtime for owner, mode, the name pattern, a refused bad id, and every row of the table in D3 at the exact limit and one byte below.
- [x] 1.2 Read the first 1 MiB on its own connection (design D2). Verify: unit tests that an engine error, a lost connection and a failed `docker exec` all let the build go on with the same final error as without the read, that a cancel stops it, that `--backup-set 2` skips it, and that the head file is deleted.
- [x] 1.3 Add the lock `sqlbranch:staging` around `df` and the copy (design D4). Verify: unit tests for the wait with one progress line, release after the copy and after a failed copy, an engine error and a cancel while waiting, and no lock for URL, script and import-folder builds.
- [x] 1.4 Use all of it in `BuildBackupSourceAsync`. Delete the copy right after the restore, before the triggers are read, and in the cleanup. Remove the delete before publishing a replacement. Verify: unit tests for every scenario of "Build checks space before staging" and "Build checks space before restoring", for the order (restore, delete, read triggers, first script), and for a failure and a cancel at each step up to the restore. Update `ImageBuildIntegrationTests` lines 405 and 429, which look for `backup.bak` in the pool.
- [x] 1.5 Add integration tests for "Staged copy after a build", "Staged copy during a post-script" (also with `--replace` on a format-2 pool), "Script writes over another build's backup" and "Script looks for another build's backup". For both places, a build login tries `BACKUP` over the copy and `RESTORE ... WITH REPLACE, MOVE` onto it. On the engine's disk it also tries `xp_delete_file`. Verify: green with `SQLBRANCH_IT=1` on a thin and a copy pool, and the copy's SHA-256 is unchanged.
- [x] 1.6 Add integration tests on a small `loop-xfs` pool: a backup that fits only without its copy builds with exit code 0, and one that does not fit exits 1 with no `docker cp` of the backup. Verify: green with `SQLBRANCH_IT=1`; the first test fails on the code before this change.
- [x] 1.7 Update the build steps and "Space" in `docs/images.md`, the disk space line in `README.md` (the pool needs about the size of the data files, often several times the compressed backup; Docker's disk needs room for the backup too), the pool layout in `docs/engine.md`, and `CHANGELOG.md`. Verify: the paths and sizes match the code.

## 2. A pool size that fits

- [x] 2.1 Add the `poolSize` hint (design D5) to the check for restored files, for local and URL builds. Verify: unit tests for the 80 GiB example giving `100GB` in both places of the message, for a `plain` pool without the hint, and for a copy in the pool, where the size includes the backup.
- [x] 2.2 Update the `pool_full` row in `docs/cli-output.md` and the message in `docs/images.md`. Verify: the message in the docs is the same as in the code.

## 3. Leftovers

- [x] 3.1 Remove dead copies at the start of `image build` (design D7). Verify: unit tests for a dead build, a running build, the current build's own id, a file with another name, and a failed delete that only warns. Name the head file `/tmp/sqlbranch-head-<build id>-<token>.bak` and remove it in the same sweep under the same build-lock test. A cancel also reports leftovers it could not remove and then does not say that everything was removed, and a failure caused by Ctrl+C is shown as a cancel only when the token is cancelled, the build did not succeed and no version was published (design D9). Verify also: unit tests for the head file of a dead and of a running build, a cancel with a failed delete, and a `SqlException` and a failed `docker cp` after a cancel.
- [x] 3.2 List them in `status` as `staged_backup`. Verify: unit tests for the text and JSON output, a running build, a missing folder, a failed listing (`operation_failed`), and no token in the output.
- [x] 3.3 Add a SIGINT integration test for `--from-bak`: one SIGINT during the copy and one during `RESTORE`; assert the cancel message and that no copy, database or build folder is left. Tests wait on observed state, not on tight times. Extend `KilledBuildIntegrationTests`: kill the client during the copy, look for a `docker cp` process that is still running, check `status`, stop and start the engine, run another build, check `status` again. After that build, assert that no `staged_backup` entry is left, not exit code 0, because the dead build's `build_folder` entry stays. Tests that count mismatches after a kill during the restore expect one more. Verify: green with `SQLBRANCH_IT=1`, and the result for `docker cp` is in the facts note. If it survives, the test waits for it to end before the second build.
- [x] 3.4 Document the new kind in `docs/engine.md` and `docs/cli-output.md`. Verify: the JSON example matches real output.

## 4. Integration checks

- [ ] 4.1 Run the full suite with `SQLBRANCH_IT=1` on native Linux with `loop-xfs` and with `plain`, and on Docker Desktop. In one run on each, build with an engine created by 0.2.2. Verify: green, with skips listed, and `df` of `/` and `/pool` for each host added to the facts note.
- [ ] 4.2 Run the 0.1 bench again (StackOverflow2013, 14.8 GB backup, 50.78 GiB of files) with the default 60 GB pool, on a machine that shows at least 70 GiB free on Docker's disk after `init`. Verify: exit code 0, and the time and lowest free pool space are in the facts note.
- [ ] 4.3 Clean build with warnings as errors, all unit tests green, and `openspec validate stage-backups-outside-pool --strict` passes. Verify: commands and results recorded.
