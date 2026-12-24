# Proposal

## Why

Pull requests are where a fresh, realistic database pays off most, but today a
team has to script the install, the pool, the image, the branch and the
password masking itself. A GitHub Action makes that one step.

Release: **0.3**, feature queue row **F5** (`add-github-action`).

Prerequisite ("Needs first": 0.2 archived, gate G4 passed):

- 0.2 was archived on 2026-11-18
  (`openspec/changes/archive/2026-11-18-add-test-fixtures`).
- G4 passed on 2026-11-15 (`docs/research/spike-results.md`), and the
  integration suite passed on a loop-xfs pool on a hosted Ubuntu 26.04 runner on
  2026-11-21.
- The draft's facts were re-checked on 2026-12-24, with sources, in
  `docs/research/2026-12-24-github-action-facts.md`.

## What Changes

- A composite action at the root of this repository, used as
  `uses: vuglll/SqlBranch@v0.3.0`. It installs the `sqlbranch` tool, runs
  `init`, builds or imports one image, creates one branch and returns its
  connection string.
- Inputs: exactly one image source (`from-scripts`, `from-bak` or
  `from-archive`), `image-name`, `branch-name` (default `pr-<number>`, or
  `run-<run id>` when the event has no pull request), `require-thin`,
  `pool-size` and `version`.
- Outputs: `connection-string`, `clone-mode` and `branch-name`.
- The password and connection string are masked before the action returns them.
  Inputs are never pasted into a script.
- It refuses `pull_request_target`, where text chosen by a pull request could
  reach secrets.
- It runs only on GitHub-hosted x64 Linux virtual machines and refuses every
  other runner it recognizes before it installs anything.
- **Differs from the draft:** there is no post step. Composite actions cannot
  have one, and a hosted runner's machine is discarded after the job, so
  nothing is left to remove.
- The release workflow refuses a tag whose action would install a different
  tool version. The tag-then-publish order stays, so the action's newest tag
  works only once the package is on nuget.org.
- A test workflow runs the action on hosted runners.

## Capabilities

### New Capabilities

- `github-action`: what the action accepts, does, returns, hides and refuses.

### Modified Capabilities

None. The action only calls existing `sqlbranch` commands. No command, JSON
field, exit code or setting changes.

## Out of scope

- Self-hosted runners, container jobs, arm64, Windows and macOS. Self-hosted
  users call the CLI directly; the docs show the steps, cleanup included.
- Caching images or backups between runs (design D3).
- BACPAC sources, `--post-script`, `--s3-region`, `--ttl` and labels. The tool
  stays on `PATH`, so later steps can use them.
- Listing in the GitHub Marketplace, and a moving `v0` tag.
- Commenting on pull requests, and running migrations or tests.
- Real cloud storage checks. URLs go to the CLI unchanged and stay "preview"
  until the 0.3 release gate for F1 and F3 is met.

## Impact

- New: `action.yml`, `action/run.sh`, `action/nuget.config`,
  `.github/workflows/action-test.yml`, `docs/github-action.md`.
- Changed: `.github/workflows/ci.yml` (shellcheck), `.github/workflows/release.yml`
  (version check), `README.md`, `CHANGELOG.md`, `tests/SqlBranch.Core.Tests`.
- No new package or third-party action inside the action. It relies on Bash,
  jq, Docker and the .NET 10 SDK that hosted Ubuntu images carry.
- It needs only what 0.2.2 released. No 0.3.0 feature is assumed.
