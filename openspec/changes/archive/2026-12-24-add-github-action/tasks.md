# Tasks

Prerequisites met: 0.2 archived 2026-11-18, gate G4 passed 2026-11-15. Script
tests use fake programs and need no Docker. Tasks marked **(live)** need a push
and a hosted runner: the implementer prepares them, and the maintainer or
orchestrator pushes and records the run's URL in
`docs/research/2026-12-24-github-action-facts.md`.

## 1. Input and runner checks

- [x] 1.1 Add `action.yml` (inputs, outputs, one Bash step that runs `bash "$GITHUB_ACTION_PATH/action/run.sh"`, every value passed through `env:`) and `action/run.sh` with "Privileged pull request event is refused", "Exactly one image source", "Local sources are checked first", "Inputs are checked before any action", "Version input is checked", "Passwords with a line break are refused" and "Default branch name" (`push`, `schedule`, `workflow_dispatch` and `merge_group` included); add `ActionScriptTests` with fake `dotnet`, `docker` and `sqlbranch`; verify with one test per scenario that asserts the exit code, the named input and that no fake was called, and a test that no `run:` line in `action.yml` contains `${{`
- [x] 1.2 Add the runner checks of "Only GitHub-hosted x64 Linux machines" and "Missing .NET is explained" in the order of design D2 and D6; verify with one test per scenario using fake `RUNNER_*` values, a fake container marker path, a fake `docker context inspect` that prints `tcp://` and `ssh://` endpoints, a `dotnet` fake with a runtime and no SDK, and the scenario of "Order of the checks"; each asserts exit code 3 (or 2 for the order case), the message, and that nothing was installed
- [x] 1.3 Test "Input text is never run" and "The action runs its own files"; verify with separate action and workspace folders that hold different `action/run.sh` and `action/nuget.config` files, and with both hostile names, the hostile folder name, a backup and an archive named `--help`, and a value with a line break, asserting the exact arguments the fake received, that no `pwned` file exists and that the outputs file holds only the three known names
- [x] 1.4 Add a `shellcheck action/run.sh` step to `build-and-test` in `ci.yml`, and start `docs/github-action.md` with the inputs, supported runners and exit codes; verify that shellcheck reports nothing locally and that a test compares the doc's input and output tables with `action.yml`

## 2. Install and run

- [x] 2.1 Add `action/nuget.config` (nuget.org only) and the install of design D5, with the default `version` set to the newest version on nuget.org that day, `PATH` for later steps, the `sqlbranch --version` comparison, the "may not be published yet" error and a skipped install on a second call; verify with tests on the arguments, the working folder, the `PATH` file, a failing install and a version that differs, and by a real install of 0.2.2 from a folder whose `global.json` pins SDK 8.0.100
- [x] 2.2 Add `init`, the image step for each source, `branch create`, the `online` check through `branch list`, the failure on a `branch conn` warning and the outputs, all run from the workspace, with `pool-size` and `require-thin` as in design D8, the copy-mode warning and the development-use notice; verify with one fake-based test per scenario of "One step gives a job a branch", "Repository settings apply", "No token or secret needed", "Image name", "Outputs", "Thin mode can be required in a job", "Pool size input", "The tool stays available" and "Development use notice"
- [x] 2.3 Capture both streams of every tool call and add failure reporting ("Failures name the stage"), the `pool-size` hint for `host_disk_full` and `pool_full`, and `stop-commands` around printed tool text ("Tool output cannot command the runner"); verify with fakes that exit 1, 2 and 3 with a JSON error, one whose message holds `%`, a line break and `::warning::from-script`, one whose message holds each storage secret, and one that prints no JSON, asserting that raw output is never printed
- [x] 2.4 Document the three sources, storage secrets, `.sqlbranch.yml` and the folder commands run in, different names for two calls in one job, `pool-size` and every error the action adds in `docs/github-action.md`; verify that each workflow example parses as YAML and uses only inputs that `action.yml` declares, in a test

## 3. Secrets and untrusted pull requests

- [x] 3.1 Add the masking order of design D7 ("The password is masked", "Captured output stays private"); verify with tests that the mask commands come before the first write to the outputs file, that the password and connection string appear on standard output only inside mask commands and never on standard error or in the step summary, that a given `SQLBRANCH_SA_PASSWORD` with `;`, `"` and `%` is masked and escaped, that an unrecognized password and a connection string with a line break each fail the step without output, and that nothing leaks when `branch conn` fails after writing the password to both streams
- [x] 3.2 Document masking and its limits, job outputs, `SQLBRANCH_SA_PASSWORD` (leave it unset or use a repository secret, because the runner prints a plain `env:` value before the action starts, and set it for the whole job), fork pull requests, the `pull_request_target` refusal, the same risk with `workflow_run` and `issue_comment`, that an error can quote a value from the user's scripts, why not to cache real data, and pinning by tag or SHA in `docs/github-action.md`; verify by checking each statement against the research note
- [x] 3.3 Document the CLI steps for self-hosted runners, with `branch create --ephemeral --ttl 6h`, `sqlbranch branch rm` under `if: always()` and a scheduled `sqlbranch branch prune`, saying that expiry alone deletes nothing; verify by running the commands in order against a local engine with `SQLBRANCH_IT=1`

## 4. Live test workflow

- [x] 4.1 Add `.github/workflows/action-test.yml` with `contents: read`, on pull requests that touch the action, weekly and by hand (the last two work only once the file is on `dev`): on `ubuntu-latest` and `ubuntu-24.04`, pack the tool as `0.0.0-ci` in a separate job, check out into `sqlbranch-src`, call `uses: ./sqlbranch-src` with a scripts folder of 3 rows at the workspace root, the default pool and `require-thin: true`, print `df -h /`, and count the rows by passing the connection string's parts to `sqlcmd` from a second container of the engine's image over the published port; verify that `actionlint` reports nothing
- [x] 4.2 **(live)** Run 4.1 with no `actions/setup-dotnet` in the job that calls the action; verify that both labels pass with `clone-mode` `thin`, and record free disk, the runner image version and the step's duration
- [x] 4.3 **(live)** Add cases for an exported archive, a backup, two calls in one job, `SQLBRANCH_PORT` set by `env:` on the calling step, a workspace `global.json` for SDK 8 and `pool-size: 10GB`; verify that each passes and that the port reached the tool
- [x] 4.4 **(live)** Add a job that masks two made-up canary values the way `run.sh` does (one shaped like a connection string, one holding `%`) and prints each after `MARK:`, and a second job with `actions: read` that downloads the first job's log; verify that both lines read `MARK:***`. The real password and connection string are never printed; their order and streams are covered by 3.1
- [x] 4.5 **(live)** Add jobs on `ubuntu-24.04-arm`, `windows-latest`, `ubuntu-slim` and in a container job with `continue-on-error: true` on the action's step only, and a later step that fails unless `steps.<id>.outcome` is `failure`; verify that each job is green and, by reading the log once, that the message is the spec's (the exit code and message are asserted by 1.2); if `ubuntu-slim` or the container job is not recognized, fix the check in `run.sh`
- [x] 4.6 **(live)** Add a job on the same triggers, the feature pull request included, that uses the action's default version from nuget.org and is skipped with a notice when that version is not in nuget.org's index; verify that it passes with the published version

## 5. Release

- [x] 5.1 Add the version check to `release.yml`, before the build, comparing the default in `action.yml` with the tag ("Action and tool are released together"); verify by running the step's script locally with a matching and a different version, expecting exit 0 and 1 with both versions named; add the release window and the failed-release steps of design D5 to the workflow's header comment
- [x] 5.2 Add a short "Use it in GitHub Actions" section to `README.md` that says the action needs v0.3.0, a `CHANGELOG.md` entry under 0.3.0, and the release steps "set the default version in `action.yml`" and "announce after the GitHub release exists" in the header comment of `release.yml`; verify that the README example uses only declared inputs through the test of 2.4

## 6. Integration checks

- [x] 6.1 `dotnet build SqlBranch.slnx --configuration Release` has zero warnings and `dotnet test` is green, `ActionScriptTests` included
- [x] 6.2 The integration suite is green with `SQLBRANCH_IT=1` and Docker; no product code changed, so one pool backend is enough
- [x] 6.3 `shellcheck action/run.sh` and `actionlint` report nothing, and the latest run of `action-test.yml` on the pull request is green
- [x] 6.4 `openspec validate add-github-action --strict` passes
