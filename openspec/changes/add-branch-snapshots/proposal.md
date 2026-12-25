# Proposal

## Why

A branch can only start from an image today. A developer who has prepared data in a branch cannot save that state, and cannot give a colleague or a second test run a branch that starts there.

## What Changes

- `sqlbranch branch snapshot <branch> --as <image>` seals the current state of a branch as a new image.
- `sqlbranch branch create <name> --from-branch <branch>` creates a branch with the current data of another branch. No image is made, so there is nothing extra to clean up.
- The source branch stays online. Its connections and open transactions survive. Its writes pause for well under a second on a thin pool, and for the whole copy in copy mode.
- The manifest of a snapshot records its parent: the branch, and the image and version that branch came from. `image list`, `image export` and `image import` carry it.

## Release and prerequisites

Release 0.3 (0.3.0) in `docs/roadmap.md`, row F6 of the feature queue. It needs "0.1 archived", met on 2026-11-17. There is no spike gate.

Two points differ from the draft:

| Draft | This change | Reason |
|---|---|---|
| The branch is detached and attached again | Its writes are paused with SQL Server's snapshot backup command | Detach ends all connections, and a client that dies halfway leaves the branch without a database |
| `--from-branch` is a snapshot plus a create | The files are cloned directly | A hidden image would stay behind, or need rules for who removes it |

Facts, sources and measurements: [facts note](../../../docs/research/2026-12-25-branch-snapshot-facts.md), checked 2026-12-25. The pause needs SQL Server 2022 or later ([Microsoft](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/create-a-transact-sql-snapshot-backup)). The default engine is 2022.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `branches`: `branch snapshot`, `branch create --from-branch`, and the base of a branch made from a branch.
- `images`: the parent in the manifest, the list, and archives.
- `configuration`: `defaultImage` is not used with `--from-branch`.

## Compatibility

- Both pool formats work. On format 1 a snapshot is an ordinary image that 0.2.x can list and branch from; it shows `-` as the source.
- JSON changes only add fields: `parent` for images, `sourceBranch` in `branch create`. There are no new error codes, exit codes or `status` kinds.
- SQL Server 2019 engines get `unsupported_feature`.

## Out of scope

- `--replace` for a snapshot. An existing image name is refused.
- `--copy` together with `--from-branch`.
- Running scripts, such as masking, on a snapshot.
- Resetting a branch to the branch it was made from. Take a snapshot for that.
- Snapshot methods in SqlBranch.Testing and inputs in the GitHub Action.
- Read-only and offline branches, and SQL Server 2019.
- A tree view of parents.

## Not verified yet

| Fact | Settled by |
|---|---|
| Native Linux, and a 50 GB branch | Tasks 4.1 and 4.2 |
| Copy-mode pools, and the log rebuild on SQL Server 2025 | Task 1.5 |
| TDE, change data capture and full-text indexes | Not tested; the documentation says so |
