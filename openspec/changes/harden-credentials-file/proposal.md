# Proposal

## Why

A repository's build or post-build SQL runs as the owner of its build database. On SQL Server 2022 CU28 that authority was enough to overwrite the file containing the engine administrator password. The observed consequence is loss of access to the pool. The spike did not demonstrate password disclosure. See [the December 24 facts note](../../../docs/research/2026-12-24-credentials-file-facts.md).

This is a maintenance fix for released 0.2.x functionality on the 0.3 development line. It has no feature-queue row or feature prerequisite. The archived 0.2 script-build and 0.3 pool-format changes supply the behavior to preserve.

## What Changes

- Secure the credential path at first init, repair it on repeat init, and preserve it through pool upgrade. Operators run the patched init before allowing repository SQL on an existing pool.
- Make published branch records, image catalogs and per-name version-ID records read-only to ordinary file writes. Preserve the same property on sealed manifests.
- Keep both credential formats, database-owner build permissions, and current CLI contracts. Document the remaining write access in shared data and staging directories. Disk quotas and isolation of individual SQL Server processes are outside this change.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `engine` governs credential storage, permission repair, reads during concurrent operations and protection of published pool metadata.

## Impact

Pool provisioning, init, credential reads and writes, format checks, upgrade cleanup and metadata publication in Core are affected. CLI and Testing share these paths. Existing pools need a maintenance init with patched tooling. Release guidance must cover old-client reprovisioning and the separate format-2 compatibility fence.
