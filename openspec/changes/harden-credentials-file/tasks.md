# Tasks

## 1. Verify the platform assumptions before implementation

- [ ] 1.1 Run a Docker spike on disposable, labeled SqlBranch engines with SQLBRANCH_IT=1. On loop-xfs thin and plain copy pools, record image tag, UID/groups, mount type and effective modes on both paths. Test the proposed layout on CU28 and each supported engine-image family: identify every writable home child needed for first boot, login, system database recovery and restart. Verify sticky parent replacement denial, private temp and live permissions, read-only published metadata and writable database data using benign access checks and disposable fixtures. Verify the same directory lock excludes a second worker across mounts and releases on worker death. Exercise UID 0 exec and read-only work-container fallback. Record baseline and hardened create/reset exec counts and latency on the same pool. Try the v0.2.2 CLI and Testing package on both formats, including format-1 conn, reset and reprovision. Record outcomes in the facts note without passwords. If a mandatory property fails, revise the design before implementation.

## 2. Secure credential publication, repair and reads

- [ ] 2.1 Replace recursive pool ownership and implement targeted engine-home setup, safe path inspection, locked atomic writes and precise rollback in first/repeat init and format upgrade. Include credential temp cleanup and read-only status visibility. Unit-test wrong-password and foreign-pool refusals, concurrent fresh init, stopped or removed engine, both formats, stale temp, link rejection, unsupported format, ENOSPC and failures before/after rename. Verify existing data, credential bytes and upgrade state after retries.
- [ ] 2.2 Implement the narrow root exec reader with the read-only fallback, carry authoritative format into image listing and preserve post-lock reads. Test managed-engine identity, stopped engine, permission errors, absent/malformed/unsupported content, empty format-2 listings and a format change at the lock barrier. Assert one exec and zero additional work containers on successful hot re-reads. Check recordings and diagnostics for raw and encoded secrets.
- [ ] 2.3 Add gated integration tests for cold/repeat init, missing-engine reuse, upgrade from legacy ownership without prior repair, and both mount aliases. Run script and post-build fixtures with database-owner DDL and confirm valid publication and subsequent branch access. Document the required patched init and old-tool restrictions in the pool setup and upgrade instructions. Verify examples on thin and copy pools.

## 3. Seal published metadata

- [ ] 3.1 Update the branch record, catalog and per-name ID publishers and check every manifest publication path. Test first write, update, kill after chmod, retry, import, refresh and reset. Assert mode 0444 and expected contents after each successful publication.
- [ ] 3.2 Repair recognized records under their existing branch or image locks, including retained manifests and IDs whose image name was removed. Test concurrent create, reset, prune and remove, plus repeat repair, unrelated files and link rejection. Verify no change to database files, version IDs or branch bases. Document the direct-write guarantee, remaining writable directories, staging risks and disk exhaustion in the build-script guidance.

## 4. Integration gate

- [ ] 4.1 Run thin and copy integration scenarios on formats 1 and 2 with client and worker kills, overlapping init and upgrade, and read/write checks from task 1.1. Include status during and after an interrupted upgrade, clone-mode probing, image listing/export and teardown. Compare hot-path counts and timings to the baseline. Record platform-specific failures or skips explicitly.
- [ ] 4.2 Run a clean warnings-as-errors build, the unit suite, the full integration suite with SQLBRANCH_IT=1, the thin-pool benchmark and `openspec validate harden-credentials-file --strict`. Record results and tick only verified tasks.
