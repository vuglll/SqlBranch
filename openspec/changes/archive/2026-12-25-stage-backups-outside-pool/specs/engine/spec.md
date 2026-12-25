## ADDED Requirements

### Requirement: Status reports leftover staged backups
`sqlbranch status` SHALL list every staged backup on the engine's own disk whose build is not running as a mismatch of kind `staged_backup`, with the build id and the size, say that the next `sqlbranch image build` removes it, and exit with code 1. The copy of a running build SHALL NOT be a mismatch. The output MUST NOT contain the full path of the copy.

#### Scenario: Copy left by a killed build
- **WHEN** the client running `sqlbranch image build shop --from-bak shop.bak` was killed during the copy with build id `7f3a00000001`, and the user runs `sqlbranch status --format json`
- **THEN** the command exits with code 1 and `mismatches` has an entry with `kind` "staged_backup" and `name` "7f3a00000001"
- **AND** after `sqlbranch image build crm --from-bak crm.bak` exits with code 0, no `staged_backup` entry is left

#### Scenario: Build still copying
- **WHEN** `sqlbranch image build shop --from-bak shop.bak` is copying in another process and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 0 and shows the build as in progress

#### Scenario: Folder cannot be listed
- **WHEN** listing the staging folder fails (tested with a fake runtime) and the user runs `sqlbranch status`
- **THEN** the command exits with code 1 and `error.code` is "operation_failed"

#### Scenario: Engine without a staging folder
- **WHEN** no build has staged a backup in this engine container and nothing else is out of place
- **THEN** `sqlbranch status` exits with code 0
