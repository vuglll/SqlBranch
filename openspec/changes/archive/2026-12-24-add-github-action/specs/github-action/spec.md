# github-action Specification

## Purpose
Gives a GitHub Actions job its own SQL Server branch in one step: it installs
the tool, prepares the engine and an image, creates a branch and returns a
masked connection string.

## ADDED Requirements

### Requirement: One step gives a job a branch
The action SHALL install the `sqlbranch` tool, initialize the engine, create one image from the given source and one branch from that image, and exit with code 0 only when the tool lists the branch as `online` and returns its connection string without a warning.

#### Scenario: Pull request with a scripts folder
- **WHEN** a `pull_request` run for pull request 142 on `ubuntu-latest` checks out a repository whose `db` folder creates table `dbo.Item` with 3 rows, and calls the action with `from-scripts: db`
- **THEN** the step succeeds and `clone-mode` is `thin`
- **AND** a later step that connects with the `connection-string` output is in database `pr-142` and counts 3 rows in `dbo.Item`

#### Scenario: Local archive
- **WHEN** the clone mode is `thin` and the action is called with `from-archive: shop.sbimg`, an archive written by `sqlbranch image export`, and `image-name: shop`
- **THEN** the step succeeds and `sqlbranch image list` in a later step shows image `shop`

#### Scenario: Local backup
- **WHEN** the clone mode is `thin` and the action is called with `from-bak: shop.bak`, a valid full backup
- **THEN** the step succeeds and the `connection-string` output opens a database with the backup's tables

#### Scenario: Branch is not online
- **WHEN** `sqlbranch branch create` succeeds and `sqlbranch branch list` then shows the branch as `offline` (tested with a fake tool)
- **THEN** the step fails with exit code 1, names the branch and its state, and sets no output

#### Scenario: Branch goes offline before the connection string is read
- **WHEN** `sqlbranch branch list` shows the branch as `online` and `sqlbranch branch conn` then exits 0 with a `warning:` line that the connection string will not work (tested with a fake tool)
- **THEN** the step fails with exit code 1, names the branch, sets no output and prints neither stream of `branch conn`

### Requirement: Exactly one image source
The action SHALL accept exactly one of `from-scripts` (a folder of SQL files), `from-bak` (a backup file or URL) and `from-archive` (an exported image file or URL), and MUST otherwise fail with exit code 2, naming the three inputs, before it installs anything.

#### Scenario: No source
- **WHEN** the action is called without `from-scripts`, `from-bak` and `from-archive`
- **THEN** the step fails with exit code 2, names the three inputs, and no `dotnet`, `docker` or `sqlbranch` command changed anything

#### Scenario: Two sources
- **WHEN** the action is called with `from-scripts: db` and `from-bak: shop.bak`
- **THEN** the step fails with exit code 2 and names the three inputs

### Requirement: Local sources are checked first
The action MUST fail with exit code 2, naming the input and the path, before it installs anything if the `from-scripts` folder, or the `from-bak` or `from-archive` file, does not exist. Only `from-bak` and `from-archive` may be an `https://` or `s3://` URL, which is not checked here. Relative paths SHALL start at the workspace.

#### Scenario: Missing folder
- **WHEN** the action is called with `from-scripts: database` and the workspace has no `database` folder
- **THEN** the step fails with exit code 2 and names `from-scripts` and `database`
- **AND** no tool was installed and no container was created

#### Scenario: URL as a scripts folder
- **WHEN** the action is called with `from-scripts: https://example.com/db`
- **THEN** the step fails with exit code 2 and names `from-scripts`

### Requirement: Repository settings apply
The action SHALL run every `sqlbranch` command from the workspace, so the repository's `.sqlbranch.yml` applies as it does for the CLI. Values the action sets from `pool-size` and `require-thin: true` SHALL win over that file.

#### Scenario: Port from the repository file
- **WHEN** the workspace has a `.sqlbranch.yml` with `port: 15000` and the action is called with `from-scripts: db`
- **THEN** the step succeeds and the connection string names port 15000

#### Scenario: Invalid repository file
- **WHEN** the workspace has a `.sqlbranch.yml` with the unknown key `prot`
- **THEN** the step fails with exit code 2 and the error names the file and `prot`

### Requirement: Storage secrets come from the environment
For a URL source the action SHALL let the tool read the `SQLBRANCH_*` storage secrets from the environment of the calling step or job, and SHALL NOT offer an input for a secret.

#### Scenario: Secret missing in a pull request from a fork
- **WHEN** a run without secrets calls the action with `from-archive: https://acme.blob.core.windows.net/images/shop.sbimg`
- **THEN** the step fails with exit code 2 and the error names `SQLBRANCH_AZURE_SAS_TOKEN`

### Requirement: Image name
The image SHALL be named by the `image-name` input, `ci` by default.

#### Scenario: Default image name
- **WHEN** the clone mode is `thin` and the action is called with only `from-scripts: db`
- **THEN** `sqlbranch image list` in a later step shows one image, `ci`

### Requirement: Default branch name
Without `branch-name`, the branch SHALL be named `pr-<number>` when the event carries a pull request, and `run-<run id>` for every other event the action accepts.

#### Scenario: Pull request event
- **WHEN** the event is `pull_request` for pull request 142 and `branch-name` is not given
- **THEN** the `branch-name` output is `pr-142`

#### Scenario: Push event
- **WHEN** the event is `push`, the run id is 44961724822 and `branch-name` is not given
- **THEN** the step succeeds and the `branch-name` output is `run-44961724822`

#### Scenario: Events without a pull request number
- **WHEN** the event is `schedule`, `workflow_dispatch` or `merge_group`, the run id is 44961724822 and `branch-name` is not given
- **THEN** the `branch-name` output is `run-44961724822`

#### Scenario: Name given
- **WHEN** the event is `pull_request` for pull request 142 and `branch-name` is `orders-test`
- **THEN** the `branch-name` output is `orders-test`

### Requirement: Inputs are checked before any action
The action MUST fail with exit code 2, naming the input, before it installs anything when `branch-name` or `image-name` breaks the SqlBranch naming rules (reserved names included), `require-thin` is not `true` or `false`, or any input holds a line break.

#### Scenario: Git branch name used as a branch name
- **WHEN** the action is called with `from-scripts: db` and `branch-name: feature/orders`
- **THEN** the step fails with exit code 2 and names `branch-name`

#### Scenario: Reserved branch names
- **WHEN** `branch-name` is `master`, `model`, `msdb`, `tempdb` or `sqlbranch_x`
- **THEN** the step fails with exit code 2, names `branch-name`, and no tool was called

#### Scenario: Reserved image prefix
- **WHEN** `image-name` is `sqlbranch_x`
- **THEN** the step fails with exit code 2, names `image-name`, and no tool was called

#### Scenario: Misspelled boolean
- **WHEN** the action is called with `from-scripts: db` and `require-thin: yes`
- **THEN** the step fails with exit code 2 and names `require-thin`

### Requirement: Version input is checked
`version` MUST be one exact version: three numbers with an optional pre-release suffix, 0.2.2 or later, or `0.0.0-ci`, which the project's own tests use. Any other value MUST fail with exit code 2, naming `version`, before anything is installed.

#### Scenario: Accepted versions
- **WHEN** `version` is `0.2.2`, `0.3.0-rc.1` or `0.0.0-ci`
- **THEN** the version check passes

#### Scenario: Refused versions
- **WHEN** `version` is `latest`, `0.2.*`, `[0.2.2]`, `0.2`, `0.2.1` or `0.2.2-rc.1`
- **THEN** the step fails with exit code 2 and names `version`

### Requirement: Order of the checks
The action SHALL check the event first, then the inputs and `SQLBRANCH_SA_PASSWORD`, then the runner, then .NET, and SHALL report only the first problem.

#### Scenario: Bad input on an unsupported runner
- **WHEN** the action runs on `windows-latest` with `branch-name: feature/orders` and no other problem
- **THEN** the step fails with exit code 2 and names `branch-name`

### Requirement: Input text is never run
The action MUST treat every input and event value as data. No value SHALL be run as a shell command, read as an extra command-line option, or add an output the action did not set.

#### Scenario: Shell syntax in a name
- **WHEN** `branch-name` is `x$(touch /tmp/pwned)` or `x"; touch /tmp/pwned; "`
- **THEN** the step fails with exit code 2 and `/tmp/pwned` does not exist

#### Scenario: Shell syntax in a path
- **WHEN** the workspace has a folder named `db $(touch pwned)` with valid scripts, and `from-scripts` is that name
- **THEN** the image is built from that folder and no file `pwned` exists

#### Scenario: Path that looks like an option
- **WHEN** the workspace has a valid backup named `--help` and `from-bak` is `--help`
- **THEN** the tool receives `--help` as the value of its backup option, not as an option of its own

### Requirement: Tool output cannot command the runner
Text from the tool, including messages from SQL scripts, MUST NOT be acted on by the runner as a workflow command.

#### Scenario: Script error that holds a workflow command
- **WHEN** a script fails with a message that holds a line break followed by `::warning::from-script`
- **THEN** the step fails, and the run shows one error annotation and no warning annotation

### Requirement: The action runs its own files
The action SHALL run only the script and the package source list shipped with the action's own version, whatever files the workspace holds.

#### Scenario: Workspace has a file of the same name
- **WHEN** the workspace has its own `action/run.sh`, which creates `pwned`, and its own `action/nuget.config`
- **THEN** the step succeeds with the action's files and no file `pwned` exists

### Requirement: Outputs
On success the action SHALL set `connection-string` to the string that `sqlbranch branch conn` prints, `clone-mode` to `thin` or `copy` as reported for the branch, and `branch-name` to the branch's name. On failure it SHALL set none of them.

#### Scenario: Copy mode
- **WHEN** the managed pool cannot be created, `require-thin` is `false` and the action is called with `from-scripts: db`
- **THEN** the step succeeds, `clone-mode` is `copy`, and the run shows a warning that every branch is a full copy

#### Scenario: Failed image build
- **WHEN** a script in `db` fails
- **THEN** the step fails and `connection-string`, `clone-mode` and `branch-name` are empty

### Requirement: The password is masked
The action MUST register the engine password and the full connection string as masked values before it sets any output, and MUST NOT print either one except in the command that registers the mask.

#### Scenario: Later step prints the connection string
- **WHEN** the action succeeded and a later step of the same job runs `echo "$CONN"` with `CONN` set to the `connection-string` output
- **THEN** the job log shows `***` in its place

#### Scenario: Later step prints only the password
- **WHEN** the action succeeded and a later step prints the password part of the connection string on its own
- **THEN** the job log shows `***` in its place

#### Scenario: Password from a repository secret
- **WHEN** the job sets `SQLBRANCH_SA_PASSWORD` from a repository secret whose value is `Aa1;"%x-long`
- **THEN** the step succeeds, and neither the password nor the connection string is in the job log

#### Scenario: Password that cannot be found
- **WHEN** `SQLBRANCH_SA_PASSWORD` is not set and the connection string does not hold a password in the form the tool generates
- **THEN** the step fails with exit code 1, sets no output and prints no part of the string

### Requirement: Passwords with a line break are refused
The action MUST fail with exit code 2, naming `SQLBRANCH_SA_PASSWORD` and never its value, before it installs anything when that variable holds a carriage return or a line feed.

#### Scenario: Two-line password
- **WHEN** `SQLBRANCH_SA_PASSWORD` is `Passw0rd-1`, a line feed and `branch-name=x`
- **THEN** the step fails with exit code 2 and sets no output
- **AND** neither line of the value is in the action's output

### Requirement: Captured output stays private
The action MUST NOT print anything that `sqlbranch branch conn` writes to either stream, whether it succeeds or fails, and MUST NOT write tool output to the step summary.

#### Scenario: Reading the connection string fails
- **WHEN** `sqlbranch branch conn` exits with code 1 after writing the password to standard output and standard error (tested with a fake tool)
- **THEN** the step fails with exit code 1 and an annotation that holds only the stage and the error code
- **AND** the password is not in the action's output

### Requirement: Thin mode can be required in a job
With `require-thin: true` the action MUST fail with exit code 3 before it creates the image when the pool's clone mode is `copy`, and SHALL show the reason the tool gave. With `false`, the default, the repository's own `requireThin` setting SHALL still apply.

#### Scenario: Required but not possible
- **WHEN** `require-thin` is `true` and `sqlbranch init` reports clone mode `copy`
- **THEN** the step fails with exit code 3, names `require-thin`, and no image was built

#### Scenario: Required and possible
- **WHEN** `require-thin` is `true` and `sqlbranch init` reports clone mode `thin`
- **THEN** the step succeeds and `clone-mode` is `thin`

### Requirement: Pool size input
`pool-size` SHALL set the size of the managed pool, and without it the tool's own setting SHALL apply.

#### Scenario: Smaller pool
- **WHEN** the clone mode is `thin` and the action is called with `pool-size: 10GB`
- **THEN** the step succeeds and `sqlbranch status` in a later step reports a pool total between 9 and 11 GB

#### Scenario: Runner disk too small
- **WHEN** the runner has 12 GB free and `pool-size` is `60GB`
- **THEN** the step fails with exit code 3 and the error names the space needed and available and the `pool-size` input

#### Scenario: Image does not fit the pool
- **WHEN** `pool-size` is `2GB` and the image step fails with `pool_full`
- **THEN** the step fails with exit code 1 and the error names the `pool-size` input

### Requirement: Fixed tool version
The action SHALL install exactly one `sqlbranch` version from nuget.org: the `version` input, or by default the version written in the action itself. It MUST NOT pick the newest version, and a `global.json` or `nuget.config` in the workspace SHALL NOT change what is installed.

#### Scenario: Default version
- **WHEN** the action's own default is 0.3.0 and `version` is not given
- **THEN** `sqlbranch --version` in a later step prints 0.3.0

#### Scenario: Version given
- **WHEN** `version` is `0.2.2`
- **THEN** `sqlbranch --version` in a later step prints 0.2.2

#### Scenario: Workspace pins an old SDK
- **WHEN** the workspace has a `global.json` that pins .NET SDK 8.0.100 without roll-forward
- **THEN** the tool is installed and the step succeeds

#### Scenario: Version not published yet
- **WHEN** the version to install is not on nuget.org
- **THEN** the step fails with exit code 1, names the version, and says it may not be published yet

### Requirement: Action and tool are released together
The release workflow MUST fail before it publishes anything when the action's default tool version differs from the release tag.

#### Scenario: Default not updated
- **WHEN** tag `v0.3.0` is pushed and the action's default version is `0.2.2`
- **THEN** the release run fails, names both versions, and pushes no package

### Requirement: The tool stays available
After the action succeeds, `sqlbranch` SHALL be on `PATH` for the later steps of the job, and the engine, the image and the branch SHALL stay until the job ends. A job MAY call the action again with a different `image-name` and `branch-name`.

#### Scenario: Second branch
- **WHEN** the clone mode is `thin`, the action succeeded with `image-name: shop`, and a later step runs `sqlbranch branch create second --from shop`
- **THEN** the command exits with code 0

#### Scenario: Called twice in one job
- **WHEN** the clone mode is `thin` and a job calls the action with `image-name: a`, `branch-name: a` and again with `image-name: b`, `branch-name: b`
- **THEN** both steps succeed and both connection strings work

#### Scenario: Called twice with the same image name
- **WHEN** a job calls the action twice with `image-name: ci`
- **THEN** the second step fails with exit code 1 and `image_exists`, and the first connection string still works

### Requirement: Only GitHub-hosted x64 Linux machines
The action MUST fail with exit code 3 before it installs anything, naming what it found and what it needs, unless the runner reports itself as GitHub-hosted, Linux and x64, no sign of a container job is found, `jq` is available, and Docker answers on a local socket. The check is best effort: it relies on what the runner and Docker report.

#### Scenario: Windows runner
- **WHEN** the action runs on `windows-latest`
- **THEN** the step fails with exit code 3 and says it needs a GitHub-hosted x64 Linux runner such as `ubuntu-latest`

#### Scenario: Arm runner
- **WHEN** the action runs on `ubuntu-24.04-arm`
- **THEN** the step fails with exit code 3 and names ARM64

#### Scenario: jq is missing
- **WHEN** the action runs on a machine without `jq`
- **THEN** the step fails with exit code 3 and names `jq`, before anything is installed

#### Scenario: Self-hosted runner
- **WHEN** the action runs on a self-hosted Linux x64 runner
- **THEN** the step fails with exit code 3, says self-hosted runners are not supported by the action, and points to the documented CLI steps
- **AND** any SqlBranch engine and pool on that machine are unchanged

#### Scenario: Container job
- **WHEN** the job sets `container: ubuntu:24.04` on `ubuntu-latest`
- **THEN** the step fails with exit code 3 and says the action cannot run in a container job

#### Scenario: Docker not reachable
- **WHEN** the runner is hosted Linux x64 and the Docker daemon does not answer
- **THEN** the step fails with exit code 3 and names Docker

#### Scenario: Remote Docker host
- **WHEN** `DOCKER_HOST` is `tcp://203.0.113.5:2375`, or the current Docker context points to `ssh://build@203.0.113.5`
- **THEN** the step fails with exit code 3, says Docker must be local, and creates no container

### Requirement: Missing .NET is explained
The action MUST fail with exit code 3 before it installs anything, naming `actions/setup-dotnet` with version `10.0.x`, unless the runner has the .NET 10 runtime and an SDK of version 10 or later that works from the folder the install runs in.

#### Scenario: No .NET 10
- **WHEN** `dotnet` is missing or lists no 10.0 runtime
- **THEN** the step fails with exit code 3 and names `actions/setup-dotnet` and `10.0.x`

#### Scenario: Runtime without an SDK
- **WHEN** `dotnet` lists a 10.0 runtime and no SDK, or only SDK 9.0.321
- **THEN** the step fails with exit code 3 and names `actions/setup-dotnet` and `10.0.x`

### Requirement: Failures name the stage
When a `sqlbranch` command fails, the step SHALL end with that command's exit code and show one error annotation with only the stage, the tool's `error.code` and, except for `branch conn`, its message with every secret the action was given replaced by `***`. For a lack of disk or pool space it SHALL add the name of the `pool-size` input.

#### Scenario: Broken script
- **WHEN** script `002_seed.sql` in `db` has a syntax error
- **THEN** the step fails with exit code 1
- **AND** the run shows one error annotation that holds `script_failed` and `002_seed.sql`

#### Scenario: Message that holds a given secret
- **WHEN** `SQLBRANCH_AZURE_SAS_TOKEN` is `sv=1&sig=AbC123secret` and the tool's error message holds that text (tested with a fake tool)
- **THEN** the annotation shows `***` in its place

#### Scenario: No readable result
- **WHEN** a command exits with code 1 and its standard output is not JSON
- **THEN** the step fails with exit code 1 and an annotation with the stage and the exit code, and the raw output is not printed

### Requirement: No token or secret needed
The action SHALL work without a GitHub token or any repository secret when the source is a local path.

#### Scenario: Pull request from a fork
- **WHEN** a `pull_request` run from a fork, with no secrets and a read-only token, calls the action with `from-scripts: db` (tested with a fake tool and no secret in the environment)
- **THEN** the step succeeds

### Requirement: Privileged pull request event is refused
On `pull_request_target` the action MUST fail with exit code 2 before any other check, and SHALL name `pull_request` as the event to use. No input SHALL turn this off.

#### Scenario: Privileged event
- **WHEN** the event is `pull_request_target` for pull request 142 and the action is called with `from-scripts: db`
- **THEN** the step fails with exit code 2 and names `pull_request_target` and `pull_request`

#### Scenario: Hostile settings in the pull request
- **WHEN** the event is `pull_request_target` and the checked-out `.sqlbranch.yml` sets `engineImage: evil.example/mssql:2022-latest`
- **THEN** the step fails with exit code 2, no `dotnet`, `docker` or `sqlbranch` command ran, and no image was pulled

### Requirement: Development use notice
The action SHALL print the engine edition and the tool's notice that the engine is for development and test use only.

#### Scenario: Notice in the log
- **WHEN** the action succeeds
- **THEN** the step's log names the engine edition and contains "development and test use only"
