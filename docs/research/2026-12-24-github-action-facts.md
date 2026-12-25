# Facts for `add-github-action` (F5)

Checked 2026-12-24. The draft in `docs/feature-drafts.md` is older than this
note; where they differ, this note wins. "Not verified" lists what only a live
runner can settle. No workflow was triggered for this note.

## Composite actions have no post step

The draft assumes "a post step removes the branch". A composite action cannot
have one.

- The runner's own schema allows only `using` and `steps` under a composite
  action's `runs`. `post` exists for JavaScript actions and `post-entrypoint`
  for Docker actions.
  <https://github.com/actions/runner/blob/main/src/Runner.Worker/action_yaml.json>,
  <https://docs.github.com/en/actions/reference/workflows-and-actions/metadata-syntax>
- The design record says there is no plan to add one, but the post steps of
  actions that a composite action calls do run.
  <https://github.com/actions/runner/blob/main/docs/adrs/1144-composite-actions.md>
- The feature request is still open, as are two bugs about nested post steps
  getting the wrong context or environment.
  <https://github.com/actions/runner/issues/1478>,
  <https://github.com/actions/runner/issues/2030>,
  <https://github.com/actions/runner/issues/3514>

## Hosted runners

| Fact | Source |
|---|---|
| `ubuntu-latest` is Ubuntu 26.04 x64; `ubuntu-24.04` is still offered | <https://github.com/actions/runner-images> |
| Standard x64: 4 CPU and 16 GB (public repositories), 2 CPU and 8 GB (private). The documented disk is **14 GB SSD** | <https://docs.github.com/en/actions/reference/runners/github-hosted-runners> |
| Every job gets a new virtual machine. `ubuntu-slim` is the exception: an unprivileged container that cannot mount file systems | same page |
| A hosted job is stopped after 6 hours | <https://docs.github.com/en/actions/reference/limits> |
| Ubuntu 26.04 image 20261214.36.1 has .NET SDK 10.0.405 and 11.0.101, Docker 29.4.2, Bash 5.3, jq 1.8.1, shellcheck 0.11.0 | <https://github.com/actions/runner-images/blob/main/images/ubuntu/Ubuntu2604-Readme.md> |
| Ubuntu 24.04 image 20261129.29.1 has .NET SDK 10.0.404 and 11.0.100, Docker 28.0.4, Bash 5.2, jq 1.7, shellcheck 0.9.0 | <https://github.com/actions/runner-images/blob/main/images/ubuntu/Ubuntu2404-Readme.md> |

## Does the loop-mounted XFS pool still work?

Yes, as of the last finished run. In this repository's CI run
[44961724822](https://github.com/vuglll/SqlBranch/actions/runs/44961724822)
(2026-11-21, `dev` at `1979607`, Ubuntu 26.04.1, image 20261116.202.1) the
`integration (loop-xfs)` job passed 155 tests, skipped 6 and failed 0. The
passes include `A_managed_pool_reports_thin_and_leaves_no_helper_container` and
`Three_branches_from_a_1_GiB_image_grow_the_pool_by_under_48_MiB`.

- That is the product's own path: `sqlbranch init` mounts the pool from a
  privileged helper container. The action does not need `sudo mount`.
- The run is a month old and used an older runner image. Run
  [51661964129](https://github.com/vuglll/SqlBranch/actions/runs/51661964129)
  (pull request 31, 2026-12-24) was still running its integration jobs when
  this note was written, so it is not evidence either way.
- `ubuntu-24.04` was not exercised by any run found.

## Free disk

- Measured: 88 GiB free on 2026-11-15 (`docs/research/spike-results.md`, G4).
- Documented: 14 GB. The space above that is not promised.
- The CI integration tests use 2 GB pools and do not print free space, so they
  say nothing about today's figure.
- `sqlbranch init` refuses with `host_disk_full` when free space is below
  `poolSize` (default 60 GB). If a runner ever has only the documented space,
  the default pool fails.

## Caches

- 10 GB per repository by default; entries unused for 7 days are removed.
- A pull request, also one from a fork, can restore caches of the base branch,
  and GitHub warns that anyone who can open a pull request can read them.

Source: <https://docs.github.com/en/actions/reference/workflows-and-actions/dependency-caching>

## Secrets, masking and untrusted input

- `::add-mask::` hides a value in the job's log from then on. The runner does
  not echo the command, and also masks each line of a multi-line value.
  <https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-commands>,
  <https://github.com/actions/runner/blob/main/src/Runner.Worker/ActionCommandManager.cs>
- A masked step output still reaches later steps of the same job. A **job**
  output that holds a masked value is dropped with the warning `Skip output
  '<name>' since it may contain secret`.
  <https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idoutputs>
- `::stop-commands::<token>` stops the runner from acting on workflow commands
  in a program's output until the token is printed again (same page as
  `add-mask`).
- Untrusted values belong in environment variables, never in an expression
  inside a `run:` script.
  <https://docs.github.com/en/actions/reference/security/secure-use>
- `pull_request` runs from forks get no secrets and a read-only token.
  `pull_request_target` runs get both, and must not run the pull request's code.
  <https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows>
- **The runner prints a step's inputs and `env:` before the step's program
  starts** (`PrepareExecution` calls `PrintActionDetails`). A mask registered by
  the program is too late for that text. Repository secrets are masked from the
  start of the job.
  <https://github.com/actions/runner/blob/main/src/Runner.Worker/Handlers/Handler.cs>
- Command data uses `%25`, `%0D` and `%0A` for `%`, CR and LF.
  <https://github.com/actions/runner/blob/main/src/Runner.Common/ActionCommand.cs>
- `workflow_dispatch` works only when the workflow file is on the default
  branch, which is `dev` here (same page as `pull_request_target`).
- `env:` on the step that calls a composite action is merged into its inner
  steps, by the runner's source.
  <https://github.com/actions/runner/blob/main/src/Runner.Worker/Handlers/CompositeActionHandler.cs>
- The generated engine password is 32 letters and digits
  (`PasswordGenerator.cs`), so its form in a connection string is the password.

## Marketplace

A listed action needs a public repository with one `action.yml` at the root,
and a name that is unique in the Marketplace and is not a GitHub user or
organization (unless that owner publishes it). Files in subfolders work but are
not listed. GitHub also asks that the repository hold only what the action
needs. Listing is a manual step in the release page and needs an accepted
developer agreement and two-factor sign-in.
<https://docs.github.com/en/actions/how-tos/create-and-publish-actions/publish-in-github-marketplace>

The repository is public and owned by a user account. No GitHub account named
`sqlbranch` existed on 2026-12-24 (`GET /users/sqlbranch` gave 404).
Marketplace names were not searched.

## Released tool versions

nuget.org lists 0.2.0, 0.2.1 and 0.2.2
(<https://api.nuget.org/v3-flatcontainer/sqlbranch/index.json>). 0.2.3 is an
open pull request and 0.3.0 is unreleased. The v0.2.2 source has every command
the action needs: `init`, `image build --from-scripts` and `--from-bak`,
`image import --as`, `branch create`, `branch conn`.

## Tool behavior the script depends on

Read from the v0.2.2 source, or run locally, on 2026-12-24:

- `PasswordPolicy` accepts a password with a CR or LF.
- `branch conn` exits 0 with a `warning:` on standard error when the database is
  missing or offline. `branch list --format json` reports `state`.
- `NameRules` refuses the `sqlbranch_` prefix for images and branches, and
  `master`, `model`, `msdb` and `tempdb` for branches.
- `branch create --ttl` needs `--ephemeral`, and only `branch prune` deletes an
  expired branch.
- An `https://` archive URL may name any host, and the SAS token goes to it.
- `dotnet tool install SqlBranch --version '0.2.*'` installed 0.2.2, so a range is
  accepted; `--version 0.2.1` installed exactly 0.2.1.
  <https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-tool-install>
- `docker context inspect --format '{{.Endpoints.docker.Host}}'` prints the value of
  `DOCKER_HOST` when it is set, otherwise the current context's endpoint (Docker
  29.9.3 on a Mac).

## Local runs

Made on 2026-12-24 for tasks 2.1, 3.1 and 3.3. They are not runs on a GitHub
runner: the hosted-runner variables were set by hand, so they settle nothing in
"Not verified" below.

**Environment.** macOS 26.6.2 on arm64, Docker Desktop (server 29.10.2,
linux/arm64, so SQL Server ran under emulation), .NET SDK 10.0.400 with runtime
10.0.11, Bash 3.2.57, jq 1.7.1, `sqlbranch` 0.2.2 from nuget.org, image
`mcr.microsoft.com/mssql/server:2022-latest`. No engine or pool existed before,
and `sqlbranch teardown --force` removed both afterwards.

**`action/run.sh`.** Run as `/bin/bash action/run.sh` in a temporary workspace
with `GITHUB_EVENT_NAME=pull_request`, `EVENT_PR_NUMBER=142`,
`RUNNER_ENVIRONMENT=github-hosted`, `RUNNER_OS=Linux`, `RUNNER_ARCH=X64`,
temporary `RUNNER_TEMP`, `GITHUB_OUTPUT` and `GITHUB_PATH`,
`INPUT_VERSION=0.2.2` and `INPUT_POOL_SIZE=10GB`. The workspace had a
`db/001_seed.sql` (table `dbo.Item`, 3 rows) and a `global.json` pinning SDK
8.0.100 with `rollForward: disable`.

| Case | Result |
|---|---|
| `dotnet --version` in the workspace | Exit 155, SDK 8.0.100 not found |
| Install, from `RUNNER_TEMP` (task 2.1) | 0.2.2 installed |
| `from-scripts: db` | Exit 0, thin, `pr-142` with 3 rows in `dbo.Item` |
| `from-bak` naming a backup file called `--help`, second call | Exit 0, no second install |
| `from-archive` naming an archive called `--help` | Exit 0 |
| A script holding `CREATE TABLE (` | Exit 1, `script_failed` with the file name |
| The image name `ci` again | Exit 1, `image_exists` |
| Generated password | 32 characters, only inside `::add-mask::` lines |
| `SQLBRANCH_SA_PASSWORD` of `Aa1;"%x-long` | Exit 0, only inside `::add-mask::` lines; the string holds `Password='Aa1;"%x-long'` |
| `SQLBRANCH_SA_PASSWORD` of `Aa1;"'%x-long` | Exit 0, only inside `::add-mask::` lines; the string holds `Password="Aa1;""'%x-long"` |

The rows from the backup to the duplicate name were run before the review fixes
of groups 2 and 3, which did not change how a source is passed or the exit
and error codes. The rows for the pin, the install, `from-scripts` and the passwords
were run again after those fixes.

**Self-hosted steps (task 3.3).** The `run:` blocks of "Self-hosted runners" in
`docs/github-action.md` were read from the file and run in order with
`bash -eo pipefail`, with a temporary `HOME`, `BRANCH=ci-1-1`, a stand-in
`run-tests.sh`, and `GITHUB_ENV` and `GITHUB_PATH` carried between steps.

| Step | Result |
|---|---|
| Install (`dotnet tool update`), `init`, `image build ci`, `branch create --ephemeral --ttl 6h`, `branch conn`, tests, `branch rm`, `branch prune` | All exit 0, default 60 GB pool, thin |
| All of them again | All exit 0; the tool, engine and image were reused |
| A branch with `--ttl 1m`, then `image rm ci` | Exit 1: the image is used by a branch |
| 75 s later, `branch list` | The expired branch is still there and `online` |
| `branch prune`, then `image rm ci` | The branch and then the image are removed |

## Not verified

Each has a task in `add-github-action`:

1. The managed pool on the current runner images, `ubuntu-24.04` included.
2. Free disk today, and whether the default 60 GB pool still fits.
3. The preinstalled .NET 10 running the tool without `actions/setup-dotnet`.
4. `env:` on the calling step reaching the tool in a real run.
5. The password and connection string being masked in a real log.
6. A container job and `ubuntu-slim` being recognized and refused.

## Live runs on GitHub-hosted runners (2026-12-24)

[Run 51669035044](https://github.com/vuglll/SqlBranch/actions/runs/51669035044)
of `action-test.yml` on pull request 32, commit `4ee6b2e`. The tool was packed
from that commit as `0.0.0-ci`; no job that calls the action uses
`actions/setup-dotnet`.

| Case | Runner image | Free disk before | Action step | Result |
| --- | --- | --- | --- | --- |
| Scripts, defaults, `ubuntu-latest` | ubuntu26 20261214.36.1 | 86 GB of 145 GB | 53 s | thin, 3 rows |
| Scripts, defaults, `ubuntu-24.04` | ubuntu24 20261129.29.1 | 89 GB of 145 GB | 62 s | thin, 3 rows |
| Scripts, port 15000, 10 GB pool, SDK 8 pin | ubuntu26 20261214.36.1 | 90 GB of 145 GB | 47 s | thin, 3 rows, port 15000 |
| Archive, second call in that job | same | | 5 s | thin, 3 rows |
| Backup, third call in that job | same | | 4 s | thin, 3 rows |
| Default version 0.2.2 from nuget.org | `ubuntu-latest` | | 57 s | passed, `sqlbranch --version` matched |

- `ubuntu-latest` is already Ubuntu 26, so the two labels cover two releases.
- Every unsupported runner was refused with exit 3 and the message of the spec:
  Arm names ARM64, Windows names Windows, the container job names `container:`.
  `ubuntu-slim` is refused because Docker does not answer there.
- Both canaries, the connection string shape and the value with `%`, appear as
  `MARK:***` in the raw log.
- The job that checks the canary log failed in this run: `gh api` refuses to
  print a log that holds terminal escape sequences. It needs
  `--allow-escape-sequences`, added in `a878006`.
- [Run 51669453346](https://github.com/vuglll/SqlBranch/actions/runs/51669453346) on
  `a878006`: all twelve jobs green, the canary check included.
