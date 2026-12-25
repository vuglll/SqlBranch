# Tasks

## 1. Docker check before any code

By hand, on throwaway containers with the SqlBranch label. Two pools: `loop-xfs`, and `plain` on a Linux disk. Inside Docker Desktop or Colima, a folder on the VM's own disk counts as Linux. A folder shared from macOS does not.

- [x] 1.1 Set up the layout of design D1 by hand and run four checks on both pools. Verify: a table in `docs/research/2026-12-24-credentials-file-facts.md` with image tag, `id` of the exec user, `id -g mssql`, the host's `fs.protected_regular`, and pass or fail for each check:
  1. SQL Server 2022 and 2025 start on an empty engine folder, accept a login, and start again after a stop.
  2. `BACKUP DATABASE` over `credentials.json` fails through `/pool/engine` and through `/var/opt/mssql`, and the file's SHA-256 does not change.
  3. The engine's user cannot delete or rename `credentials.json` or rename `/pool/engine`, but can create a folder in `/pool` and a file in `/pool/engine`.
  4. The released 0.2.2 tool runs `branch create`, `branch reset` and `init` on the format-1 pool with exit code 0.

**Stop rule.** If the engine does not start or restart with this layout, or check 2 or 3 fails, stop. Record what failed, do not start group 2, and send the design back. Do not go back to owner 10001. If only check 4 fails, stop and ask the maintainer.

## 2. Read and write a root-owned file

- [x] 2.1 Add an exec that runs as user 0 to `IContainerRuntime`, `DockerRuntime` and the two test doubles. Use it in `ReadThroughEngineAsync` and keep the work-container fallback. Verify: unit tests for the arguments (`exec --user 0`), the label check, one exec and no container on success, and the fallback on failure. In `PoolFormatRecheckIntegrationTests`, the test that reads the file as the engine's user (lines 36-43) now expects that read to fail and the root exec to work.
- [x] 2.2 Remove the credentials `grep` from the `image list` script and read the format through `ReadThroughEngineAsync` when the caller has no parsed file. Verify: unit tests for an empty format-3 pool (exit 1), a damaged file without format-2 content (exit 0, as today) and with it (exit 1). Update the fakes that print `SQLBRANCH_POOLCRED` in `ImageListRemoveTests`, `ImageExportTests` and `ImageBuildVersionTests`.
- [x] 2.3 Write the file as 0:0 through the temporary file, created with `set -C`, for the first `init` too. Delete `credentials.json.new` in the cleanup of a failed `init`. Verify: `EngineCredentialsTests` (line 150; the 0.2.2 write test at line 155, which now expects the temporary file; the step-by-step fault tests; a new test with an existing temporary file) and `EngineInitializerTests` lines 124-125. In the integration tests, expect owner 0 in `EngineInitIntegrationTests:69`, `PoolFormatRecheckIntegrationTests:39` and `PoolUpgradeIntegrationTests:179`, and write as 0:0 in `Format2BuildIntegrationTests:32`.
- [x] 2.4 Drop `credentials.json.new` from the upgrade's `CleanupScript`. Verify: `PoolUpgradeTemporaryTests` updated, and an integration test for the scenario "Leftover temporary file that belongs to root" on a thin and a copy pool.
- [x] 2.5 Update "The engine credentials file" in `docs/engine.md` (lines 274-275 and 301-303): owner root, and the same write path for both formats. Verify: the text matches `stat` output from the integration run.

## 3. Protect the folders in init and upgrade

- [x] 3.1 Add the `Harden` script and the check of design D2 and D4 as one small class that uses no format-2 types. Verify: unit tests run the real script in a temporary folder with `chown` replaced, as `EngineCredentialsTests` does: step order, stop at each step and rerun, link refused with the target unchanged, refused `chown` reported without an error.
- [x] 3.2 Replace `chown -R` in `DirectoryPool` with a `find` that skips the paths in design D3. Verify: `DirectoryPoolTests:58` updated; `DirectoryPoolIntegrationTests:67` still passes unchanged, because the marker keeps its owner.
- [x] 3.3 Call them from first `init` (repair before the engine starts, check after the password file is written), repeat `init`, and `pool upgrade` before its first write. Show the warning through the existing `init` notes. Verify: unit tests for the order of calls and for the scenarios "Plain pool that ignores ownership", "No fallback to copy mode", "Symbolic link instead of the password file" and "Damaged password file".
- [ ] 3.4 Add integration tests for "Owner and rights after init", "Normal work after init" and "Init repairs a pool made by 0.2.2", on a thin and a copy pool. Verify: green with `SQLBRANCH_IT=1`, once with `SQLBRANCH_IT_POOL_BACKEND=loop-xfs` and once with `plain` on Linux. Owed to 5.2: the `plain` run on native Linux (the local run used a Docker volume on Docker Desktop for copy mode).
- [x] 3.5 Update `docs/engine.md`: line 41 (`init` makes the engine's user the owner), the `credentials.json` item in the same list, the warning and what to do about it, and the note about creating `<pool>/import` on Linux. Verify: the warning text is the same as in the code.

## 4. Repair before builds that run SQL

- [x] 4.1 Run repair and check in `ImageBuilder` before the first script, only when the build has scripts, and in `BacpacBuilder` before SqlPackage. Print the warning through the existing progress callbacks. Verify: unit tests that the repair comes after the re-read of the format and before any user SQL, that a backup build without scripts makes no extra call, and the scenario "Build on such a pool".
- [ ] 4.2 Add integration tests for "Script backs up over the password file" and "Build repairs a pool without init", on a thin and a copy pool. Verify: green with `SQLBRANCH_IT=1`; both tests fail when the repair call is taken out. Not ticked (2026-12-25): without the build's repair call only the "without init" test fails; on a freshly initialized pool `init` has already protected the file, so the other test fails only when the whole protection is removed.
- [x] 4.3 Add "What a build script can still do" to the script section of `docs/images.md`, and an entry to `CHANGELOG.md` under 0.3.0: what changed, that existing pools repair themselves, and that `init` from 0.2.x can undo it when the engine container is missing. Verify: the limits match the list in the design.

## 5. Integration checks

- [x] 5.1 Clean build with warnings as errors, all unit tests green, and `openspec validate harden-credentials-file --strict` passes. Verify: commands and results recorded.
- [ ] 5.2 Full integration suite with `SQLBRANCH_IT=1`: `loop-xfs` and `plain` on Linux, and once on Docker Desktop for macOS with a shared folder as the plain pool. Verify: green, with skips listed. The facts note records whether Docker Desktop shows the warning.
