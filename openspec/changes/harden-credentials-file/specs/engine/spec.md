## MODIFIED Requirements

### Requirement: The credentials file stays private during the upgrade
The live and temporary credentials MUST be readable and writable only by root. The engine UID MUST be unable to replace either entry or its containing directory. During upgrade the live file MUST contain the complete old or complete new credentials. The password MUST stay out of container arguments, environment variables, logs and upgrade output.

#### Scenario: Password sentinel during upgrade
- **WHEN** on thin and copy pools a recording runtime upgrades format 1 with a sentinel password and pauses before rename
- **THEN** both files have UID 0 and mode 0600, UID 10001 cannot replace either, upgrade resumes with exit 0, and the sentinel and encoded credential payload are absent from arguments, environment, diagnostic logs and CLI output

#### Scenario: Killed while rewriting the credentials
- **WHEN** on thin and copy pools with branch dev1 the upgrade client is killed at each credential write, sync and rename boundary
- **THEN** the live bytes match one complete version, image list exits 0, a repeated upgrade exits 0 with no credential temporary file, and branch conn dev1 yields a working connection

## ADDED Requirements

### Requirement: Init protects the credential path
On thin and copy pools, successful init MUST protect the credential and both mount paths to it before the pool is used for builds. Init MUST preserve write access needed for SQL Server data and logs. If permissions cannot be enforced, init MUST fail with operation_failed.

#### Scenario: Fresh engine and restarted engine
- **WHEN** init creates a plain copy pool or a loop-xfs thin pool, then the managed engine stops and starts
- **THEN** init and start exit 0, UID 10001 cannot open the credential for writing through /pool/engine or /var/opt/mssql, create credentials.json.new there, unlink the live file or rename /pool/engine, and a script build creating a table and a branch insert both succeed

#### Scenario: Mount ignores mode changes
- **WHEN** the fake runtime reports success for ownership changes but the final access check still permits a credential write by UID 10001 in thin or copy mode
- **THEN** init exits 1 with operation_failed and does not report a ready pool

### Requirement: Repair existing pools without a format change
Patched init MUST repair an existing marked pool without rotating its password or rewriting its format or upgrade state. Repeat and concurrent repairs MUST converge, including after interruption. Repair MUST refuse invalid credentials and unsafe path types without modifying their referents.

#### Scenario: Repair matrix
- **WHEN** patched init runs twice on legacy permissions for each combination of thin or copy mode and format 1, format 2 done or format 2 running, with a valid stored password
- **THEN** both repairs complete with the same credential bytes, mode 0600 and root owner, the second performs no credential replacement, and the original password still authenticates

#### Scenario: Overlap with upgrade and interruption
- **WHEN** on thin and copy pools two init repairs overlap a patched upgrade paused before its credential rename, and a repair worker is killed before or after each of its filesystem mutations
- **THEN** no live writer loses its temporary file, the credential always parses with the original password, and retrying init and upgrade ends in format 2 done with root-only credentials and no credential temp

#### Scenario: Damaged file or unsafe name
- **WHEN** in thin or copy mode a marked pool has malformed credentials, or its engine directory or credential name is a symlink to a sentinel, or the live credential has a second hard link
- **THEN** init exits 1 with operation_failed, preserves the damaged bytes or sentinel contents and owner, and never generates a replacement password

### Requirement: Authoritative reads on protected pools
Credential-dependent commands MUST read protected formats 1 and 2 with the engine running or via the existing offline reader. A successful post-lock read on a running managed engine MUST start zero work containers. Failure of that exec MUST allow the root work-container fallback. An unreadable file MUST NOT be treated as absent or format 1.

#### Scenario: Read after a branch lock
- **WHEN** a fake runtime changes format 1 to format 2 running between the initial read and the post-lock read of branch create or reset on a thin or copy pool
- **THEN** the command exits 3 with pool_upgrade_required before modifying the branch, and the successful re-read records one exec and zero work-container runs

#### Scenario: Read fallback and empty catalog
- **WHEN** image list runs against an empty format-2 thin or copy pool and its credential exec is unavailable with no earlier parsed credentials
- **THEN** the read-only root fallback returns format 2 and listing succeeds, while injecting a permission failure into that fallback produces exit 1 instead of a format-1 listing

### Requirement: Seal published pool records
After successful init repair or publication, branch records, image catalogs, sealed manifests and per-name version-ID records MUST deny direct writes by SQL Server. Patched CLI writers MUST still be able to publish valid successors.

#### Scenario: Existing and newly published records
- **WHEN** patched init repairs a thin or copy pool containing shop and branch dev1, followed by branch reset and, on format 2, a shop replacement build
- **THEN** each published branch.json, manifest.json and, where present, catalog.json and .ids/shop has mode 0444 and denies a direct writable open by UID 10001, reset exits 0 and the format-2 catalog and ID record describe the new current version

#### Scenario: Retried publication
- **WHEN** a branch, catalog or ID writer is killed after sealing its temporary file and before rename on a thin or copy pool of a format that uses that record
- **THEN** the previous published record still parses and retry under its lock publishes the complete successor at mode 0444
