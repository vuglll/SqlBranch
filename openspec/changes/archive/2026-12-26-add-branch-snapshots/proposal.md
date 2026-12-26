# Proposal

## Why

A branch can only start from an image today. A developer who has prepared data in a branch cannot save that state, and cannot give a colleague or a second test run a branch that starts there.

## What Changes

- `sqlbranch branch snapshot <branch> --as <image>` seals the current state of a branch as a new image.
- The source branch stays online. Its connections and open transactions survive the command itself. Its writes pause while the files are cloned: under a second in our runs on a thin pool, and for the whole copy in copy mode.
- The engine ends the pause itself after a limit, also when the client hangs or loses its network. One rare case remains, with a DDL trigger or event notification that someone adds at that very moment while the client hangs or dies: then someone has to stop and start the engine or end the pause with `KILL`. See design D2.
- The manifest of a snapshot records its parent: the branch, and the image and version that branch came from. `image list`, `image export` and `image import` carry it.

What a pause can still do to a client of the branch:

- A write waits. If it waits longer than the client's own timeout, often 30 s, the client gets an error.
- A read goes on as usual. It waits when it has to write, or needs a row that a waiting write has locked.

To branch from a branch, take a snapshot and create from it. The documentation shows the two commands.

## Release and prerequisites

Release 0.3 (0.3.0) in `docs/roadmap.md`, row F6 of the feature queue. It needs "0.1 archived", met on 2026-11-17. There is no spike gate.

Two points differ from the draft:

| Draft | This change | Reason |
|---|---|---|
| The branch is detached and attached again | Its writes are paused with SQL Server's snapshot backup command | Detach ends all connections, and a client that dies halfway leaves the branch without a database |
| `branch create --from-branch` | Moved to its own draft, `add-branch-from-branch` | A snapshot and an ordinary create give the same result. The direct way needs its own rules for the base, `branch reset` and cleanup |

Facts, sources and measurements: [facts note](../../../docs/research/2026-12-25-branch-snapshot-facts.md), checked 2026-12-25. The pause needs SQL Server 2022 or later ([Microsoft](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/create-a-transact-sql-snapshot-backup)). The default engine is 2022.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `branches`: `branch snapshot`.
- `images`: what a snapshot seals, and the parent in the manifest, the list and archives.

## Compatibility

- Both pool formats work. On format 1 a snapshot is an ordinary image that 0.2.x can list and branch from; it shows `-` as the source.
- JSON changes only add the field `parent` to images. There are no new error codes, exit codes or `status` kinds.
- SQL Server 2019 engines get `unsupported_feature`.

## Out of scope

- `branch create --from-branch`.
- `--replace` for a snapshot. An existing image name is refused.
- Running scripts, such as masking, on a snapshot.
- Snapshot methods in SqlBranch.Testing and inputs in the GitHub Action.
- Branches that are read-only, offline or not in MULTI_USER mode, that use TDE, FILESTREAM or memory-optimized data, and SQL Server 2019.
- A tree view of parents.

## Not verified yet

| Fact | Settled by |
|---|---|
| Native Linux, and a 50 GB branch | Tasks 4.1 and 4.2 |
| The limit during a real copy | Task 1.7 |
| A pool that fills up while the clone is attached | Task 2.7 |
| Change data capture and full-text indexes | Not tested; the documentation says so |
