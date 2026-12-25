# Tasks

Group 1 is the first pull request. It has no command yet. Groups 2 and 3 are the second one, so no image is published without its parent. Group 4 closes the change.

## 1. The pause

- [ ] 1.1 Add the pause session to the engine connector: `Pooling = false`, `ConnectRetryCount = 0`, no command timeout. Return the message of an error that ended the session. Verify: unit tests for the settings and for `held`, `limit`, `lost`, `failed` and a lost connection.
- [ ] 1.2 Add the pause of design D2 as one class: the batch, the application lock, the poll, and the four conditions for success. Verify: unit tests for the order of the calls; for each outcome; for a failed copy, a failed release and a cancel; that the running batch is never cancelled; and that no `SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` is ever sent.
- [ ] 1.3 Compute the limit. Verify: unit tests for thin, for copy at 1,200 MiB and one byte above, and for 10 GiB.
- [ ] 1.4 Refuse enabled server triggers for `ALTER_DATABASE`. Verify: unit tests, and an integration test with a trigger on `DDL_SERVER_LEVEL_EVENTS`, enabled and disabled.
- [ ] 1.5 Add integration tests of the class on SQL Server 2022 and 2025: a pause that exists already, one ended and replaced by another session, a running backup, and a killed client. Verify: green with `SQLBRANCH_IT=1`; the other session keeps its pause.
- [ ] 1.6 Add integration tests on 2022 and 2025 with a writer that waits from inside the container: SIGSTOP of the client, and the engine's network cut, both during a real copy. Only the test's own labeled engine is touched. Verify: the write finishes within the limit plus 10 s; times are in the facts note.
- [ ] 1.7 Document in `docs/engine.md` what the pause is, its limit, and the lines it leaves in the engine's error log. Verify: the lines are copied from a real log.

## 2. Snapshot a branch

- [ ] 2.1 Add the checks of the source (D3, D4) as one class that runs before and during the pause. Verify: unit tests for every refusal, with no pause sent, and for a change of each compared value between the two runs; a changed size is not a change.
- [ ] 2.2 Add the copy: `timeout`, process id, stop and wait on cancel, and the space check. Verify: unit tests for the space limits at the exact byte and one below, a failed copy, a cancel, and a copy that fails after a cancel and counts as cancelled.
- [ ] 2.3 Add the first attach with every file named, the check of the attached paths, and the cleanup that detaches. Verify: unit tests for a path outside the folder, a missing file, two logs, and that no drop is sent for an outside path.
- [ ] 2.4 Add the source `Branch` to `ImageBuilder`: locks, step order, recovery model, `sourceType`, and the early release of the source's lock. Verify: unit tests for a failure after each step, both pool formats, a taken image name, an image being built, an unfinished pool upgrade, and a lock conflict in both orders.
- [ ] 2.5 Add `branch snapshot` to the CLI with text, JSON, `--quiet`, the copy-mode notice, `ImageCommands.Describe` for this source, and Ctrl+C as in `image build`. Regenerate the committed agent skill. Verify: unit tests for "Snapshot output" and "Copy mode says that writes wait", for the exit-2 cases with no Docker command, that the text of the other sources is unchanged, and the skill tests.
- [ ] 2.6 Add integration tests on 2022 and 2025, thin and copy, for the scenarios of "A snapshot holds one moment in time", "The source branch stays in use" and "What a snapshot seals", and for a data file added between check and pause. Verify: green with `SQLBRANCH_IT=1`, with the first attach (all logs) and the log rebuild on both versions.
- [ ] 2.7 Add integration tests for a killed client, `engine stop` and a killed engine during the copy, Ctrl+C, and a full pool during the copy and during the attach. They wait on observed state, not on fixed times. Verify: green with `SQLBRANCH_IT=1`; afterwards the branch accepts a row.
- [ ] 2.8 Document `branch snapshot` in `docs/branches.md` and `docs/images.md`: how to branch from a branch with a snapshot and a create, waiting writes and reads, copy mode, SQL Server 2022, what is refused, what to delete after a killed client, delayed durability, and that change data capture and full-text indexes are not tested. Add the two lists of D7 with a warning about unmasked data before an export. Update the `unsupported_feature` row in `docs/cli-output.md`, `README.md` and `CHANGELOG.md`. Verify: the commands and JSON match real output, and the docs tests pass.

## 3. The parent

- [ ] 3.1 Add `parent` to the manifest (D8), to the JSON of `image build`, `image import` and `image list`, and `branch <name>` as the source in the text list. Verify: unit tests for all image kinds, a base that is not known, and a manifest without the field.
- [ ] 3.2 Add an integration test: export a snapshot, import it on a pool without the parent, create a branch, export again. Verify: `parent` is the same each time; green with `SQLBRANCH_IT=1`.
- [ ] 3.3 Document `parent` in `docs/images.md` and `docs/cli-output.md`. Verify: the JSON example matches real output.

## 4. Integration checks

- [ ] 4.1 Run the full suite with `SQLBRANCH_IT=1` on native x86-64 Linux with `loop-xfs` and with `plain`, on pool formats 1 and 2, and on Docker Desktop. Verify: green, with skips listed in the facts note.
- [ ] 4.2 On a thin pool, snapshot a branch of the 50 GB bench image under load. Verify: the length of the pause and the total time are in the facts note, the pause is below half of its limit, and no connection was dropped.
- [ ] 4.3 List and branch from a snapshot with the released 0.2.3 tool on a format-1 pool. Verify: exit code 0, result in the facts note.
- [ ] 4.4 Clean build with warnings as errors, all unit tests green, and `openspec validate add-branch-snapshots --strict` passes. Verify: commands and results recorded.
