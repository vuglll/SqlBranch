# Proposal

## Why

SQL in a build script runs as the owner of its temporary database, and a database owner may run `BACKUP DATABASE`. SQL Server writes the backup as its own Linux user. The engine password file, `credentials.json`, belongs to that same user, so one `BACKUP` in a script can overwrite it. After that no SqlBranch command can log in to the engine, and the pool is lost.

A spike showed this on SQL Server 2022 CU28: the backup replaced the stored password file, and a root-owned file next to it was not harmed. The spike did not show that a script can read the password. Details and sources: [facts note](../../../docs/research/2026-12-24-credentials-file-facts.md).

## What Changes

- The password file belongs to root, and SQL Server's user cannot write, delete, rename or replace it.
- `init` sets this up on a new pool and repairs an existing one. A build that runs repository SQL (scripts, post-scripts or a BACPAC) repairs the pool first, so nobody has to run `init` again.
- Where the storage cannot enforce file ownership, `init` and those builds print a warning and go on.
- `pool upgrade` and the commands that read the password file work with the new owner.

The password, both credentials formats, the pool format, exit codes and JSON output do not change.

## Release and prerequisites

Release 0.3 (0.3.0) in `docs/roadmap.md`. This is a safety fix, not a feature, so it has no row in the feature queue and no "Needs first" entry. It builds on two archived changes: `add-test-fixtures` (script builds) and `add-pool-format-upgrade` (the format-2 credentials file). A 0.2.x backport is a separate decision; design D8 says what it would need.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `engine`: who may write the password file, when that is repaired, and the warning when it cannot be enforced.

## Out of scope

- **Other files in the pool.** A script can still overwrite branch records and other files that SQL Server's user may write, and can fill the disk. The draft `seal-pool-records` in `docs/feature-drafts.md` covers the records.
- **A build login with fewer rights.** Scripts keep owning their build database. Fewer rights would break scripts that create users or roles or change database options.
- **Recovering a password file that is already destroyed.**

## Impact

- Core: pool preparation, `init`, credentials reads and writes, `image list`, `pool upgrade`, and the two image builders. The CLI and SqlBranch.Testing get it through Core.
- Existing pools: no action needed. By reading its code, released 0.2.2 keeps working on a format-1 pool; task 1.1 checks that.
- Docs: `docs/engine.md`, `docs/images.md`, `CHANGELOG.md`.
