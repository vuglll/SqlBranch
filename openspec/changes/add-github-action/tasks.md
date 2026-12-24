# Tasks

Prerequisites met: 0.2 archived 2026-11-18, gate G4 passed 2026-11-15. Script
tests use fake programs and need no Docker. Tasks marked **(live)** need a push
and a hosted runner: the implementer prepares them, and the maintainer or
orchestrator pushes and records the run's URL in
`docs/research/2026-12-24-github-action-facts.md`.

## 1. Input and runner checks

- [ ] 1.1 Add `action.yml` (inputs, outputs, one Bash step, every value passed through `env:`) and `action/run.sh` with the input checks of "Exactly one image source", "Local sources are checked first", "Inputs are checked before any action" and "Default branch name"; add `ActionScriptTests` with fake `dotnet`, `docker` and `sqlbranch`; verify with one test per scenario that asserts the exit code, the named input and that no fake was called, and a test that no `run:` line in `action.yml` contains `${{`
- [ ] 1.2 Add the runner checks of "Only GitHub-hosted x64 Linux machines" and "Missing .NET is explained" in the order of design D2; verify with one test per scenario using fake `RUNNER_*` values, a fake container marker path and failing fakes
- [ ] 1.3 Test "Input text is never run"; verify with both hostile names, the hostile folder name, a backup and an archive named `--help`, and a value with a line break, asserting the exact arguments the fake received, that no `pwned` file exists and that the outputs file holds only the three known names
- [ ] 1.4 Add a `shellcheck action/run.sh` step to `build-and-test` in `ci.yml`, and start `docs/github-action.md` with the inputs, supported runners and exit codes; verify that shellcheck reports nothing locally and that a test compares the doc's input and output tables with `action.yml`

## 2. Install and run

- [ ] 2.1 Add `action/nuget.config` (nuget.org only) and the install of design D5, with the default `version` set to the newest version on nuget.org that day, `PATH` for later steps, and a skipped install on a second call; verify with tests on the arguments, the working folder and the `PATH` file, and by a real install of 0.2.2 from a folder whose `global.json` pins SDK 8.0.100
- [ ] 2.2 Add `init`, the image step for each source, `branch create` and the outputs, with `pool-size` and `require-thin` as in design D8, the copy-mode and `pull_request_target` warnings and the development-use notice; verify with one fake-based test per scenario of "One step gives a job a branch", "Image name", "Outputs", "Thin mode can be required in a job", "Pool size input", "The tool stays available" and "Development use notice"
- [ ] 2.3 Add failure reporting ("Failures name the stage") and `stop-commands` around tool output ("Tool output cannot command the runner"); verify with fakes that exit 1, 2 and 3 with a JSON error, one whose message holds `%`, a line break and `::warning::from-script`, and one that prints no JSON
- [ ] 2.4 Document the three sources, storage secrets, `pool-size` and every error the action adds in `docs/github-action.md`; verify that each workflow example parses as YAML and uses only inputs that `action.yml` declares, in a test

## 3. Secrets and untrusted pull requests

- [ ] 3.1 Add the masking order of design D7; verify with tests that the mask commands come before the first write to the outputs file, that the password and connection string appear on standard output only inside mask commands and never on standard error, that a given `SQLBRANCH_SA_PASSWORD` with `;`, `"` and `%` is masked correctly, and that nothing leaks when `branch conn` fails
- [ ] 3.2 Document masking and its limits, job outputs, fork pull requests, `pull_request_target`, why not to cache real data, and pinning by tag or SHA in `docs/github-action.md`; verify by checking each statement against the research note
- [ ] 3.3 Document the CLI steps for self-hosted runners, with a short-lived branch and `sqlbranch branch rm` under `if: always()`; verify by running the commands in order against a local engine with `SQLBRANCH_IT=1`

## 4. Live test workflow

- [ ] 4.1 Add `.github/workflows/action-test.yml` with `contents: read`, on pull requests that touch the action, weekly and by hand: on `ubuntu-latest` and `ubuntu-24.04`, pack the tool as `0.0.0-ci`, call `uses: ./` with a scripts folder of 3 rows, the default pool and `require-thin: true`, print `df -h /`, and query the rows through the output; verify that `actionlint` reports nothing
- [ ] 4.2 **(live)** Run 4.1 without `actions/setup-dotnet` before the action (pack in a separate job); verify that both labels pass with `clone-mode` `thin`, and record free disk, the runner image version and the step's duration
- [ ] 4.3 **(live)** Add cases for an exported archive, a backup, two calls in one job, `SQLBRANCH_PORT` set by `env:` on the calling step, a workspace `global.json` for SDK 8, `pool-size: 10GB`, and a `push` event name; verify that each passes and that the port reached the tool
- [ ] 4.4 **(live)** Add a job that prints `MARK:` followed by the connection string and by the password alone, and a second job with `actions: read` that downloads the first job's log; verify that both lines read `MARK:***`
- [ ] 4.5 **(live)** Add jobs with `continue-on-error` on `ubuntu-24.04-arm`, `windows-latest`, `ubuntu-slim` and in a container job; verify that each fails with exit code 3 and the message from the spec, and if `ubuntu-slim` or the container job is not recognized, fix the check in `run.sh`
- [ ] 4.6 **(live)** Add a job for manual runs only that uses the action's default version from nuget.org; verify that it passes with the published version

## 5. Release

- [ ] 5.1 Add the version check to `release.yml`, before the build, comparing the default in `action.yml` with the tag ("Action and tool are released together"); verify by running the step's script locally with a matching and a different version, expecting exit 0 and 1 with both versions named
- [ ] 5.2 Add a short "Use it in GitHub Actions" section to `README.md` that says the action needs v0.3.0, a `CHANGELOG.md` entry under 0.3.0, and the release step "set the default version in `action.yml`" in the header comment of `release.yml`; verify that the README example uses only declared inputs through the test of 2.4

## 6. Integration checks

- [ ] 6.1 `dotnet build SqlBranch.slnx --configuration Release` has zero warnings and `dotnet test` is green, `ActionScriptTests` included
- [ ] 6.2 The integration suite is green with `SQLBRANCH_IT=1` and Docker; no product code changed, so one pool backend is enough
- [ ] 6.3 `shellcheck action/run.sh` and `actionlint` report nothing, and the latest run of `action-test.yml` on the pull request is green
- [ ] 6.4 `openspec validate add-github-action --strict` passes
