# Credentials file integrity, 2026-12-24

**Observed in the supplied spike.** In a throwaway SQL Server 2022 CU28 container a database owner could direct a database backup over an existing UID 10001 file at mode 0600, including the stored credentials, damage another branch's record and create files under the writable pool. A root-owned 0600 file and a 0440 file resisted the overwrite. This demonstrates sabotage. The spike did not recover the password.

A non-owner with db_ddladmin, db_datareader, db_datawriter and EXECUTE was denied backup, restore, add-file and rename operations and did not become owner in the cases tried. Coverage of legitimate build SQL under those grants is unknown.

**Checked in the local source.** EngineCredentials uses a UID 0 work container for the initial read and an engine exec with fallback for the later read. Both writers currently give the file to 10001:0. DirectoryPool recursively grants that owner to the pool. EngineInitializer mounts the engine directory a second time as SQL Server's home. Script and post-build paths use the build database owner. Branch records, catalogs and version IDs publish by rename. ImageSealer already sets sealed manifests to 0444. At tag v0.2.2 the reader uses PoolWork and expects a top-level password.

**Still to measure.** The spike did not test the proposed directory layout, alternate mount path, engine startup across supported images, mount permission enforcement on both backends, patched command timings, or old binaries on a hardened pool. Task 1.1 specifies the Docker gate. No new container experiment was run for this note.
