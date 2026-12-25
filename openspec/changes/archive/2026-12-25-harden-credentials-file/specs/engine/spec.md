## MODIFIED Requirements

### Requirement: The credentials file stays private during the upgrade
The rewritten engine credentials MUST be readable and writable only by root, not by the engine's user. The engine password MUST NOT appear in any container argument, environment variable, log, or the output of `pool upgrade`, and at every moment the credentials file MUST hold either the complete old or the complete new content.

#### Scenario: Password sentinel during upgrade
- **WHEN** the engine was initialized with `SQLBRANCH_SA_PASSWORD` set to `Sentinel-Pw-12345!` and the user runs `sqlbranch pool upgrade --yes` with a recording container runtime
- **THEN** the command exits with code 0, the credentials file belongs to user 0 with mode 600, and no recorded argument, environment value, log line or output stream contains `Sentinel-Pw-12345!`

#### Scenario: Killed while rewriting the credentials
- **WHEN** the client running `sqlbranch pool upgrade --yes` is killed at each step of the credentials rewrite in turn (tested with a fake runtime)
- **THEN** after each kill `sqlbranch image list` exits with code 0, and running `sqlbranch pool upgrade --yes` again exits 0 and `sqlbranch branch conn dev1` still connects

#### Scenario: Leftover temporary file that belongs to root
- **WHEN** the clone mode is `thin` or `copy`, an upgrade was killed after it wrote the final credentials to the temporary file and before it replaced the old file, so a temporary file of user 0 with mode 600 is left, and the user runs `sqlbranch pool upgrade --yes` again
- **THEN** the command exits with code 0, no temporary credentials file is left, and `sqlbranch status --format json` exits 0 with `poolFormat` 2

### Requirement: The upgrade changes only pool metadata
`pool upgrade --yes` SHALL change only the engine credentials file, the image catalogs, the per-name version-ID records, the branch records, and the owner and mode of the pool's top folder and engine folder. It MUST NOT change, move or delete image data files or manifests, branch data files, attached databases or logins, and MUST NOT stop, restart or reconfigure the engine container.

#### Scenario: Data untouched by the upgrade
- **WHEN** the clone mode is `thin` or `copy`, the pool uses format 1 with images shop and crm and branches `dev1` (with an open connection) and `old1`, and the user runs `sqlbranch pool upgrade --yes` and then `sqlbranch pool upgrade --yes` again
- **THEN** both exit 0, and after each the SHA-256 and modification time of every image data file, every `manifest.json` and every branch data file other than `dev1`'s are unchanged, and `dev1`'s data files (open, so the engine writes them in the background) keep their names and sizes
- **AND** the engine container's start time from `docker inspect` is unchanged, the server logins are unchanged, and `dev1`'s open connection can commit a row

### Requirement: Newer pool formats are refused
When the pool uses a format above 2, every command that reads the engine credentials MUST exit 1 with `error.code` "operation_failed" before changing any file, and the message SHALL name the pool's format and tell the user to update the `sqlbranch` tool and the SqlBranch.Testing package.

#### Scenario: Pool from a newer release
- **WHEN** the pool says it uses format 3 and the user runs `sqlbranch branch list`
- **THEN** the command exits with code 1, `error.code` is "operation_failed", and the message names format 3 and says to update `sqlbranch` and SqlBranch.Testing

#### Scenario: Empty pool from a newer release
- **WHEN** the clone mode is `thin` or `copy`, the pool says it uses format 3, holds no image, and the user runs `sqlbranch image list`
- **THEN** the command exits with code 1, `error.code` is "operation_failed", and the message names format 3

## ADDED Requirements

### Requirement: SQL cannot destroy the engine password file
On storage that enforces file ownership, after `sqlbranch init` exits 0 and while `image build` runs scripts, post-scripts or a BACPAC import, SQL that runs in the engine MUST NOT be able to overwrite, delete, rename or replace the engine credentials file. SQL Server SHALL still be able to create its own files, and every command SHALL keep working.

#### Scenario: Script backs up over the password file
- **WHEN** the clone mode is `thin` (`loop-xfs` pool) or `copy` (`plain` pool on a Linux file system), and `sqlbranch image build shopdev --from-scripts db` runs a script with `BACKUP DATABASE` of its own database to `/pool/engine/credentials.json`, and in a second build to `/var/opt/mssql/credentials.json`
- **THEN** each build exits with code 1 and `error.code` is "script_failed"
- **AND** the SHA-256 of the credentials file is unchanged and `sqlbranch status` exits with code 0

#### Scenario: Owner and rights after init
- **WHEN** the clone mode is `thin` (`loop-xfs` pool) or `copy` (`plain` pool on a Linux file system) and `sqlbranch init` exits with code 0 on a new pool
- **THEN** the credentials file belongs to user 0 with mode 600
- **AND** as the engine's user, writing to it, deleting it, renaming it and renaming its folder in the pool all fail

#### Scenario: Normal work after init
- **WHEN** the clone mode is `thin` or `copy`, `sqlbranch init` ran on a new pool, and the user runs `sqlbranch engine stop`, `sqlbranch engine start`, `sqlbranch image build shopdev --from-scripts db`, `sqlbranch branch create dev1 --from shopdev` and `sqlbranch branch reset dev1`
- **THEN** every command exits with code 0

### Requirement: Existing pools are repaired
`sqlbranch init` on an existing pool, and every `image build` that runs scripts, post-scripts or a BACPAC import, SHALL repair the protection of the credentials file before repository SQL runs. The repair MUST NOT change the content of the credentials file or the pool format, and running it again SHALL change nothing. If the credentials file or its folder is a symbolic link, the command MUST fail, name the path, and leave the link's target unchanged.

#### Scenario: Init repairs a pool made by 0.2.2
- **WHEN** the clone mode is `thin` or `copy`, the credentials file belongs to user 10001 as 0.2.2 left it, the pool uses format 1, format 2, or format 2 with an unfinished upgrade, and the user runs `sqlbranch init` twice
- **THEN** both exit with code 0, the credentials file belongs to user 0 with mode 600, and its SHA-256 is the same as before

#### Scenario: Build repairs a pool without init
- **WHEN** the clone mode is `thin` or `copy`, the credentials file belongs to user 10001, `sqlbranch init` was not run again, and a script of `sqlbranch image build shopdev --from-scripts db` runs `BACKUP DATABASE` to `/pool/engine/credentials.json`
- **THEN** the build exits with code 1, `error.code` is "script_failed", the SHA-256 of the credentials file is unchanged, and the file belongs to user 0

#### Scenario: Repair killed half-way
- **WHEN** the repair is stopped after each of its steps in turn (tested by running the real script with one command replaced by a failing one)
- **THEN** the content of the credentials file is unchanged after each stop, and the next run of the repair completes

#### Scenario: Symbolic link instead of the password file
- **WHEN** the clone mode is `thin` or `copy`, `/pool/engine/credentials.json` is a symbolic link to another file in the pool that holds valid credentials and belongs to user 10001, and the user runs `sqlbranch init`
- **THEN** with an existing engine container the command exits with code 1 and `error.code` "operation_failed", and with no engine container it exits with code 1 and `error.code` "init_failed"
- **AND** the message names `/pool/engine/credentials.json`, and the owner, mode and content of the link's target are unchanged

#### Scenario: Damaged password file
- **WHEN** the clone mode is `thin` or `copy`, the credentials file holds `not json`, and the user runs `sqlbranch init`
- **THEN** with an existing engine container the command exits with code 1 and `error.code` "operation_failed", and with no engine container it exits with code 1 and `error.code` "init_failed"
- **AND** the file still holds `not json`

### Requirement: Warn when the storage cannot protect the password file
When the engine's user can still write to the credentials file after the repair, `sqlbranch init` and an `image build` that runs scripts, post-scripts or a BACPAC import SHALL print a warning on standard error and go on. The warning SHALL name the pool, say that a build script could destroy the engine password file, and name `poolBackend: loop-xfs`. It MUST NOT change the exit code, the JSON output or the choice of clone mode.

#### Scenario: Plain pool that ignores ownership
- **WHEN** `poolBackend` is `plain`, the storage accepts changes of owner but the engine's user can still open the credentials file for writing (tested with a fake runtime), and the user runs `sqlbranch init --format json`, then runs it again
- **THEN** both exit with code 0, standard error of each contains "engine password file" and `poolBackend: loop-xfs`, and standard output parses as JSON

#### Scenario: Pool upgrade on storage that refuses the repair
- **WHEN** the storage refuses the change of owner or mode (tested with a fake runtime) and the user runs `sqlbranch pool upgrade --yes`
- **THEN** the command exits with code 0, standard error contains "engine password file" and `poolBackend: loop-xfs`, and the pool is upgraded

#### Scenario: No fallback to copy mode
- **WHEN** `poolBackend` is `auto`, the managed pool was created, and the check on the credentials file says the engine's user can still write it (tested with a fake runtime)
- **THEN** `sqlbranch init` exits with code 0, reports backend `loop-xfs` and clone mode `thin`, prints the warning, and does not print "Falling back to copy mode"

#### Scenario: Build on such a pool
- **WHEN** the clone mode is `copy`, the engine's user can still write the credentials file after the repair (tested with a fake runtime), and the user runs `sqlbranch image build shopdev --from-scripts db`
- **THEN** the warning is on standard error before the first script runs, and the command exits with code 0
