# Design

## Context

Facts and sources: `docs/research/2026-12-24-github-action-facts.md`. The ones
that shape the design:

- A composite action has no post step.
- A hosted runner is a new virtual machine per job and keeps nothing.
- `sqlbranch init` already makes the thin pool on hosted runners through its
  privileged helper container, so the action needs no `sudo mount`.
- 0.2.2 is the newest released tool and has every command the action needs.

## Goals / Non-Goals

**Goals:** one step from checkout to connection string; no leaked password; no
injection; a clear refusal wherever it is known not to work.

**Non-Goals:** new CLI behavior, self-hosted runners, caching, a Marketplace
listing.

## Decisions

D1 to D4, D8 and D10 are maintainer defaults, set 2026-12-24.

### D1. Composite action, with no cleanup step

`action.yml` has one Bash step that runs
`bash "$GITHUB_ACTION_PATH/action/run.sh"`. The step starts in the caller's
workspace, so a relative path would miss the script or run a file of the same name
from the checkout. The script finds `nuget.config` through the same variable.

Nothing is removed at the end: on the only runners the action accepts, the machine
is destroyed with the pool, engine, branch and password. This also covers
cancelled and timed-out jobs, where a cleanup step may not run.

Alternatives:

- *JavaScript action with `main` and `post`.* Gives a real post step, but adds a
  second language to a C# repository to delete things that are about to
  disappear. It is the right move if self-hosted runners are supported later;
  inputs and outputs would not change.
- *Composite action that calls a small JavaScript action for its post step.*
  Works, but two open runner bugs concern the context and environment of such
  nested post steps.
- *A second `cleanup` action called with `if: always()`.* Users forget it, and
  on hosted runners it does nothing useful.

### D2. Hosted runners only

A self-hosted machine keeps its state. The second run would find the image name
taken, two jobs would share port 14330, a killed job would leave a branch, and
an automatic `teardown --force` could delete another job's databases. Fork pull
requests on such a machine are a risk GitHub itself warns about. So the action
checks `RUNNER_ENVIRONMENT`, `RUNNER_OS`, `RUNNER_ARCH`, `/.dockerenv`, the Docker
endpoint and `docker version`, and that `jq` is present, and exits 3. The endpoint is what
`docker context inspect` prints for the current context, which also reflects
`DOCKER_HOST`; only `unix://` passes, because state on a remote daemon would
outlive the job.

This is best effort. The values come from the runner and Docker, not from proof
that the machine is thrown away. Which runner a job uses stays the workflow's
choice.

A container job is refused because the engine listens on the host's 127.0.0.1,
which the job's container cannot reach.

`docs/github-action.md` gives self-hosted users the CLI steps, with
`sqlbranch branch rm` under `if: always()`. As a backstop they create the branch
with `--ephemeral --ttl 6h` and run `sqlbranch branch prune` on a schedule: a time
limit alone deletes nothing.

Alternatives: *allow self-hosted with a warning* (every problem above, now
silent); *support it fully* (a second feature: post step, image reuse, locking).

### D3. Where the image comes from

| Option | For | Against |
|---|---|---|
| Build from scripts in the job | No secrets, works for forks, always matches the pull request; 10 s for 1 GiB in the G4 probe | Runs every time; slow for large seeds |
| Import an exported image | No restore or masking in CI; the nightly job already makes the archive | Needs storage and a secret, so not for forks; download every time |
| Restore a backup in the job | Nothing to prepare | Slowest; an unmasked backup next to pull request code |
| `actions/cache` | No storage account | 10 GB per repository; **anyone who can open a pull request can read base-branch caches**, so a cached production copy would leak |

Decision: the first three are inputs, because each is one existing CLI command.
The docs recommend scripts first and a masked archive for large databases.
Caching is not built in, and the docs say why not to add it for real data.

`from-bak` has no masking input. The docs say to mask when the archive is made,
not in the pull request job.

### D4. The action lives at the root of this repository

`action.yml` at the root, its files in `action/`, used as
`vuglll/SqlBranch@v0.3.0` or by commit SHA.

- One tag versions the tool, the docs and the action, and one pull request can
  change and test all three.
- The root is the only place the Marketplace lists from, so that stays possible.
- Cost: each use downloads the repository archive (about 6 MB unpacked).

Alternatives:

- *Subfolder.* Works, but the reference is longer and it can never be listed.
- *Own repository.* The cleanest Marketplace page, and GitHub recommends it. But
  it splits every change over two repositories and needs its own release
  process. Moving later breaks nothing if this copy stays for a release or two.

No Marketplace listing yet: "SqlBranch" is a working name, and listing needs an
account agreement that only the owner can accept. No moving `v0` tag either:
before 1.0 a minor release may break users, so they should choose it.

### D5. Which tool version

`action.yml` holds one exact default. `release.yml` compares it with the tag
before the build, so `@v0.3.0` installs 0.3.0. Until that release the default on
`dev` is the newest published version: 0.2.2 today, 0.2.3 once it is on
nuget.org. The release pull request sets it to the new version.

**Release window.** `release.yml` keeps its order: the tag exists first, then the
`nuget` environment waits for approval, then it builds, tests and publishes, then
nuget.org indexes the package. Until all of that is done, the new tag's default
does not install. That is as long as the approval takes, not a fixed time.

- The install error names the version and says it may not be published yet.
- The release is announced only after the GitHub release exists, which is the
  workflow's last step.
- If the run fails for an outside reason, re-run it; the push skips packages that are
  already there. If the commit is wrong and nothing was pushed, delete the tag and
  tag the fixed commit. If a package was pushed, release the next patch version.

Alternative: *publish from a candidate ref and tag afterwards*. No window, but it
rebuilds a release process that trusted publishing and the environment approval
already depend on.

`version` is checked with a pattern (`N.N.N`, optional suffix) and a floor of
0.2.2, because `dotnet tool install` also accepts ranges such as `0.2.*`. After the
install the script compares `sqlbranch --version` with it.

The script uses only 0.2.2 commands and JSON fields, and the test workflow runs
both the published version and a package built from the branch.

Alternatives: *always latest* (the same workflow changes under the user, and a
bad release breaks everyone); *build from source at the action's ref* (slow, and
not what was released); *a required `version` input* (every user copies a number).

Install: `dotnet tool install SqlBranch --version <v> --tool-path
$RUNNER_TEMP/sqlbranch/<v> --configfile <action>/action/nuget.config`, run from
`$RUNNER_TEMP`. The config file lists nuget.org only. Running outside the
workspace keeps the repository's `global.json` out of it. The .NET check runs
`dotnet --version` in the same folder (an SDK of 10 or later) and
`dotnet --list-runtimes` (a 10.0 runtime), because a runtime alone cannot install a
tool. If the tool folder already has the tool (second call in a job), the install is
skipped.

The preinstalled .NET 10 is used rather than calling `actions/setup-dotnet`,
which keeps third-party code out of the action. That it works without that step
is **not verified**; task 4.2 settles it.

### D6. Inputs reach the script only as environment variables

Order: event, inputs and `SQLBRANCH_SA_PASSWORD`, runner, .NET, install. The first
problem ends the step.

`action.yml` maps each input, `github.event.pull_request.number` and nothing else
to `env:`; its `run:` line holds no expression. The script quotes every
variable, checks names against the CLI's own rules (pattern, the `sqlbranch_`
prefix, and `master`, `model`, `msdb`, `tempdb` for branches), refuses CR and LF, and
passes paths as `--from-bak=<value>` so that a leading `-` is a value.
`image import` takes its source as an argument, so a relative path there gets a
`./` prefix.

`.sqlbranch.yml` is an input too. `sqlbranch` runs from the workspace, so the file
can choose the engine image, port and pool. That is wanted, and on `pull_request`
it gives a pull request nothing its own workflow steps do not already have.

Both streams of every tool call are captured, never streamed. The log gets the
script's own stage lines, the edition notice and the tool's `warning:` lines (the
reason for copy mode is one). A failure gives one annotation: stage, `error.code`,
message. The script first replaces the values of `SQLBRANCH_SA_PASSWORD` and the
storage secrets in that text, on top of the CLI's own redaction. Raw output is not
shown, even when it is not JSON. For `host_disk_full` and `pool_full` the script
adds a hint to the annotation that names `pool-size`.

Printed tool text goes between `::stop-commands::<random>` and its end marker, and
annotation text has `%`, CR and LF escaped, so a SQL message cannot issue workflow
commands. `GITHUB_OUTPUT` gets only values the script made or checked, in one write.

Alternative: *fixed text only, never the tool's message* (second review, 2026-12-24).
Rejected: a user needs the SQL error to fix a script, and the CLI prints the same
message when a workflow calls it directly. A SQL error can quote a value from the
user's own scripts, and the docs say so.

Alternative: *expressions inside `run:`*, the usual form and the usual hole.

### D7. Masking

1. `SQLBRANCH_SA_PASSWORD` with a CR or LF is refused with exit 2. The CLI allows
   it, but it would split a mask command and could add an output. Otherwise it is
   masked first.
2. Run `init`, the image step and `branch create`. By the `configuration` spec none
   of them prints the password.
3. `sqlbranch branch list --format json` must show the branch as `online`.
   `branch conn` cannot tell: it exits 0 with only a warning for an offline database.
4. Capture `sqlbranch branch conn "$branch_name" --format json`. Neither stream is
   printed on any path; a failure shows the stage and `error.code` only. A `warning:`
   line on its standard error also fails the step: the branch went offline after step 3.
5. Check that the string has no CR or LF. Mask it, then the password, then write the
   outputs.

A given password is masked from the variable, not cut out of the string, because
SqlClient quotes special characters. A generated one is 32 letters and digits and is
matched in that form. If neither applies the step fails rather than return an
unmasked password; that happens when only the first of two calls was given a
password, so the docs say to set it for the whole job. Mask commands escape `%`, CR and LF. Shell tracing is never on.

**What the action cannot hide.** The runner prints a step's `env:` before the step
starts. A password written as a plain value in the workflow is in the log before the
script runs. The docs say to leave it unset, or to use a repository secret, which the
runner masks from the start.

The connection string cannot be a job output: GitHub drops job outputs that hold
masked values, and the engine is gone by then. The docs say so.

Alternative: *let the action generate the password*. It would be masked earlier,
but a second call in the same job would then differ from the stored password,
which `init` refuses.

### D8. `require-thin` defaults to `false`

It matches the CLI, and a small database works fine as a copy. A copy shows as a
warning and in `clone-mode`. With `true` the script sets
`SQLBRANCH_REQUIRE_THIN=true` and also stops right after `init`, so nobody waits
for a build that cannot be used. With `false` it sets nothing, so
`requireThin: true` in `.sqlbranch.yml` still holds.

Alternative: *default `true`*. Catches a slow fallback at once, but turns a
change on GitHub's side into a broken build for everyone.

### D9. Branch name outside pull requests

`run-<run id>` is always a valid name and unique. The number comes from
`github.event.pull_request.number`, so pull request review events also get
`pr-<number>`.

Alternatives: *fail and ask for a name* (breaks `push` and `schedule` for no
gain); *use the git branch name* (slashes and capitals are not allowed, and it is
text an outsider can choose).

### D10. `pull_request_target` is refused

That event has secrets and a write token. Scripts, archive URLs and `.sqlbranch.yml`
(`engineImage`) from a checked-out pull request, or a URL built from its title, could
send those secrets elsewhere. The script cannot tell which commit was checked out, so
it exits 2 before anything else and names `pull_request`. There is no override input;
allowing the event later breaks nobody.

`workflow_run` and `issue_comment` are as risky when the workflow checks out the pull
request, but have safe uses and no sign the script could check. The docs warn.

Alternatives: *warn* (the damage is done by the time anyone reads it); *an allowlist of
storage hosts* (covers one path of several, and is one more setting to get wrong).

### D11. Testing

- `ActionScriptTests` in `SqlBranch.Core.Tests` runs `action/run.sh` with fake
  `dotnet`, `docker` and `sqlbranch` programs on `PATH` and reads what they were
  called with. The action's files and the workspace are separate folders with
  different `action/run.sh` files. It runs under plain `dotnet test` and is skipped
  on Windows. The script stays compatible with Bash 3.2 so the tests also run on a
  Mac.
- `action-test.yml` checks the repository out into `sqlbranch-src` and calls
  `uses: ./sqlbranch-src` on real runners, so the workspace root is a consumer's. To
  test the branch's own tool it packs it as `0.0.0-ci`, adds that folder to
  `action/nuget.config` in its checkout, and passes `version: 0.0.0-ci`.

Alternative: *a Bash test framework*. A second test runner for one script.

## Risks / Trade-offs

- GitHub documents 14 GB of disk while 88 GiB was measured. With less than 60 GB
  free the default pool fails → the error names `pool-size`; the test workflow
  prints free space and uses the default pool so a change shows up.
- A runner image update can break the mount, .NET or jq → a weekly scheduled run
  of the test workflow.
- Capturing the tool's output hides progress during a long image build → the script
  prints a line per stage with its duration.
- Masking hides exact text only. A user step that encodes the string can still
  leak it → stated in the docs; the engine is reachable only from the job's own
  machine and dies with it.
- Code in a pull request can read the whole image → the docs say to use only
  masked data where outsiders can open pull requests.
- Checks that need a live runner cannot pass before a push → they are in group 4,
  and the maintainer or orchestrator pushes.

## Migration Plan

Nothing to migrate. The action first works from tag `v0.3.0`. To withdraw it,
delete `action.yml` in a later release; old tags keep working.

## Open Questions

None. The maintainer defaults above (D1 to D4, D8, D10) can be changed at the human
gate.
