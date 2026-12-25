# Tasks

Groups 1 and 2 are one pull request each. Group 2 needs the pause of group 1. Group 3 needs group 1 and can run next to group 2.

## 1. Snapshot a branch

- [ ] 1.1 Add the pause of design D1 as one class: pause, run the clone, check `sys.dm_server_suspend_status`, resume. Verify: unit tests with the fake connector and runtime for the order of the statements; for resume after a failed clone, a cancel and a failed check; for closing the session when resume fails; and for error 3081 (a backup is running) giving `operation_failed`.
- [ ] 1.2 Add the checks of the source branch (D3): record, state, read-only, engine version, filegroups, files outside `data`, and the source's lock. Verify: unit tests for every scenario of "Branches that cannot be copied" and "Content that cannot be copied", each asserting that no pause was sent.
- [ ] 1.3 Add the source `Branch` to `ImageBuilder` with the steps of D3, and release the source's lock after the pause. Keep the recovery model and write `sourceType`, `sourceDatabase` and the DDL triggers. Verify: unit tests for a failure after each step, for both pool formats, a taken image name, an image being built, the space limits at the exact byte and one below, a prune and a reset during the copy, and an unfinished pool upgrade.
- [ ] 1.4 Add `branch snapshot` to the CLI with text, JSON, `--quiet`, the copy-mode notice and Ctrl+C as in `image build`. Regenerate the committed agent skill. Verify: unit tests for "Snapshot and copy output", for all exit-2 cases of `snapshot` with no Docker command, and the skill tests; an integration test fills a small pool while the clone is attached and finds the branch online and no leftovers.
- [ ] 1.5 Add integration tests on SQL Server 2022 and 2025, thin and copy: snapshot under load with `DBCC CHECKDB`, an open transaction, FULL recovery with a 256 MB log, and an added data file. Verify: green with `SQLBRANCH_IT=1`; the numbers of the pause are in the facts note.
- [ ] 1.6 Add integration tests that kill the client and the engine during a copy-mode snapshot. They wait on observed state, not on fixed times. Verify: green with `SQLBRANCH_IT=1`; afterwards the branch accepts a row and `status` lists only the build folder and database.
- [ ] 1.7 Document `branch snapshot` in `docs/branches.md` and `docs/images.md`: the pause and how long it lasts in copy mode, SQL Server 2022, how to end a pause that hangs, what to delete after a killed client, and that TDE, change data capture and full-text indexes are not tested. Add a warning that a snapshot of a branch of a masked image holds whatever was loaded into the branch, that masking scripts do not run again, and that deleted rows can still be in the files. Update the `unsupported_feature` row in `docs/cli-output.md`, `README.md` and `CHANGELOG.md`. Verify: the commands and JSON in the docs match real output, and the docs tests pass.

## 2. Branch from a branch

- [ ] 2.1 Add `baseCreatedAt` to `branch.json` (D4) and use it in all five comparisons with `builtAt`. Verify: unit tests for each of them with a copy that is newer than the image and a source that is older, and one that a record without the field works as today.
- [ ] 2.2 Let `BranchCreator` take a source branch: checks, locks (D5), pause, clone, record with the source's base, attach. Verify: unit tests for a failure after each step, a recorded, removed, unknown and missing base, a copy of a copy, `requireThin`, the copy space check, and that the source's lock is held until the record is written.
- [ ] 2.3 Add `--from-branch` to the CLI with `sourceBranch`, the text about `reset`, the copy-mode notice and Ctrl+C that removes the unfinished branch. Regenerate the agent skill. Verify: unit tests for all exit-2 cases with no Docker command, for `defaultImage`, and for `sourceBranch` null in an ordinary create.
- [ ] 2.4 Add integration tests, thin and copy: isolation, reset to the image, removal of the source, prune with a kept base on format 2, the upgrade scenario of "Older records keep their base when copied", and a client killed during the copy. Verify: green with `SQLBRANCH_IT=1` and pool formats 1 and 2.
- [ ] 2.5 Document `--from-branch` in `docs/branches.md`, with a short table that says when to use it and when a snapshot, and update `docs/cli-output.md` and `CHANGELOG.md`. Verify: the commands and JSON match real output.

## 3. The parent

- [ ] 3.1 Add `parent` to the manifest (D7), to the JSON of `image build`, `image import` and `image list`, and `branch <name>` as the source in the text list. Verify: unit tests for all image kinds, a base that is not known, and a manifest without the field.
- [ ] 3.2 Add an integration test: export a snapshot, import it on a pool without the parent, create a branch, export again. Verify: `parent` is the same each time; green with `SQLBRANCH_IT=1`.
- [ ] 3.3 Document `parent` in `docs/images.md` and `docs/cli-output.md`. Verify: the JSON example matches real output.

## 4. Integration checks

- [ ] 4.1 Run the full suite with `SQLBRANCH_IT=1` on native x86-64 Linux with `loop-xfs` and with `plain`, on pool formats 1 and 2, and on Docker Desktop. Verify: green, with skips listed in the facts note.
- [ ] 4.2 On a thin pool, snapshot a branch of the 50 GB bench image under load, and create a branch from it. Verify: the length of the pause and the total time are in the facts note; no connection was dropped.
- [ ] 4.3 List and branch from a snapshot with the released 0.2.3 tool on a format-1 pool. Verify: exit code 0, result in the facts note.
- [ ] 4.4 Clean build with warnings as errors, all unit tests green, and `openspec validate add-branch-snapshots --strict` passes. Verify: commands and results recorded.
