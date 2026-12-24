# github-action Specification

## Purpose
Gives a GitHub Actions job its own SQL Server branch in one step: it installs
the tool, prepares the engine and an image, creates a branch and returns a
masked connection string.

## ADDED Requirements

### Requirement: One step gives a job a branch
The action SHALL install the `sqlbranch` tool, initialize the engine, create one image from the given source and one branch from that image, and exit with code 0 only when the branch accepts connections.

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

### Requirement: Exactly one image source
The action SHALL accept exactly one of `from-scripts` (a folder of SQL files), `from-bak` (a backup file or URL) and `from-archive` (an exported image file or URL), and MUST otherwise fail with exit code 2, naming the three inputs, before it installs anything.

#### Scenario: No source
- **WHEN** the action is called without `from-scripts`, `from-bak` and `from-archive`
- **THEN** the step fails with exit code 2, names the three inputs, and no `dotnet`, `docker` or `sqlbranch` command changed anything

#### Scenario: Two sources
- **WHEN** the action is called with `from-scripts: db` and `from-bak: shop.bak`
- **THEN** the step fails with exit code 2 and names the three inputs

### Requirement: Local sources are checked first
When a source is not an `https://` or `s3://` URL, the action MUST fail with exit code 2, naming the input and the path, before it installs anything if the folder or file does not exist. Relative paths SHALL start at the workspace.

#### Scenario: Missing folder
- **WHEN** the action is called with `from-scripts: database` and the workspace has no `database` folder
- **THEN** the step fails with exit code 2 and names `from-scripts` and `database`
- **AND** no tool was installed and no container was created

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
Without `branch-name`, the branch SHALL be named `pr-<number>` when the event carries a pull request, and `run-<run id>` for every other event.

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
The action MUST fail with exit code 2, naming the input, before it installs anything when `branch-name` or `image-name` breaks the SqlBranch naming rules, `require-thin` is not `true` or `false`, `version` is not one exact version, or any input holds a line break.

#### Scenario: Git branch name used as a branch name
- **WHEN** the action is called with `from-scripts: db` and `branch-name: feature/orders`
- **THEN** the step fails with exit code 2 and names `branch-name`

#### Scenario: Floating version
- **WHEN** the action is called with `from-scripts: db` and `version: latest`
- **THEN** the step fails with exit code 2 and names `version`

#### Scenario: Misspelled boolean
- **WHEN** the action is called with `from-scripts: db` and `require-thin: yes`
- **THEN** the step fails with exit code 2 and names `require-thin`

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
Text printed by the tool, including messages from SQL scripts, MUST NOT be acted on by the runner as a workflow command.

#### Scenario: Script error that holds a workflow command
- **WHEN** a script fails with the message `::warning::from-script`
- **THEN** the step fails and the run shows no annotation with the text `from-script` alone

### Requirement: Outputs
On success the action SHALL set `connection-string` to the string that `sqlbranch branch conn` prints, `clone-mode` to `thin` or `copy` as reported for the branch, and `branch-name` to the branch's name. On failure it SHALL set none of them.

#### Scenario: Copy mode
- **WHEN** the managed pool cannot be created, `require-thin` is `false` and the action is called with `from-scripts: db`
- **THEN** the step succeeds, `clone-mode` is `copy`, and the run shows a warning that every branch is a full copy

#### Scenario: Failed image build
- **WHEN** a script in `db` fails
- **THEN** the step fails and `connection-string`, `clone-mode` and `branch-name` are empty

### Requirement: The password is masked
The action MUST register the engine password and the full connection string as masked values before it sets any output, and MUST NOT print either one itself.

#### Scenario: Later step prints the connection string
- **WHEN** the action succeeded and a later step of the same job runs `echo "$CONN"` with `CONN` set to the `connection-string` output
- **THEN** the job log shows `***` in its place

#### Scenario: Later step prints only the password
- **WHEN** the action succeeded and a later step prints the password part of the connection string on its own
- **THEN** the job log shows `***` in its place

#### Scenario: Password chosen by the workflow
- **WHEN** the job sets `SQLBRANCH_SA_PASSWORD` to a valid password that is not a repository secret
- **THEN** the step succeeds and the password is masked in the log of every later step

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

### Requirement: Action and tool are released together
The release workflow MUST fail before it publishes anything when the action's default tool version differs from the release tag.

#### Scenario: Default not updated
- **WHEN** tag `v0.3.0` is pushed and the action's default version is `0.2.2`
- **THEN** the release run fails, names both versions, and pushes no package

### Requirement: The tool stays available
After the action succeeds, `sqlbranch` SHALL be on `PATH` for the later steps of the job, and the engine, the image and the branch SHALL stay until the job ends.

#### Scenario: Second branch
- **WHEN** the clone mode is `thin`, the action succeeded with `image-name: shop`, and a later step runs `sqlbranch branch create second --from shop`
- **THEN** the command exits with code 0

#### Scenario: Called twice in one job
- **WHEN** the clone mode is `thin` and a job calls the action with `image-name: a`, `branch-name: a` and again with `image-name: b`, `branch-name: b`
- **THEN** both steps succeed and both connection strings work

### Requirement: Only GitHub-hosted x64 Linux machines
The action MUST fail with exit code 3 before it installs anything, naming what it found and what it needs, unless the runner is GitHub-hosted, Linux and x64, the job is not a container job, and Docker is reachable.

#### Scenario: Windows runner
- **WHEN** the action runs on `windows-latest`
- **THEN** the step fails with exit code 3 and says it needs a GitHub-hosted x64 Linux runner such as `ubuntu-latest`

#### Scenario: Arm runner
- **WHEN** the action runs on `ubuntu-24.04-arm`
- **THEN** the step fails with exit code 3 and names ARM64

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

### Requirement: Missing .NET is explained
When .NET 10 is not installed on the runner, the action MUST fail with exit code 3 before it installs anything and SHALL name `actions/setup-dotnet` with version `10.0.x`.

#### Scenario: No .NET 10
- **WHEN** `dotnet` is missing or lists no 10.0 runtime
- **THEN** the step fails with exit code 3 and names `actions/setup-dotnet` and `10.0.x`

### Requirement: Failures name the stage
When a `sqlbranch` command fails, the step SHALL end with that command's exit code and show one error annotation with the stage, the tool's `error.code` and its message.

#### Scenario: Broken script
- **WHEN** script `002_seed.sql` in `db` has a syntax error
- **THEN** the step fails with exit code 1
- **AND** the run shows one error annotation that holds `script_failed` and `002_seed.sql`

### Requirement: No token and a warning for privileged events
The action SHALL work without a GitHub token or any repository secret when the source is a local path, and SHALL show a warning on `pull_request_target`, saying that scripts from the pull request must not be used there.

#### Scenario: Pull request from a fork
- **WHEN** a `pull_request` run from a fork, with no secrets and a read-only token, calls the action with `from-scripts: db`
- **THEN** the step succeeds

#### Scenario: Privileged event
- **WHEN** the event is `pull_request_target` for pull request 142
- **THEN** the run shows a warning that names `pull_request_target`, and the branch is named `pr-142`

### Requirement: Development use notice
The action SHALL print the engine edition and the tool's notice that the engine is for development and test use only.

#### Scenario: Notice in the log
- **WHEN** the action succeeds
- **THEN** the step's log names the engine edition and contains "development and test use only"
