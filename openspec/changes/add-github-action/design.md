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
injection; a clear refusal wherever it cannot work.

**Non-Goals:** new CLI behavior, self-hosted runners, caching, a Marketplace
listing.

## Decisions

### D1. Composite action, with no cleanup step

`action.yml` has one Bash step that runs `action/run.sh`. Nothing is removed at
the end: on the only runners the action accepts, the machine is destroyed with
the pool, engine, branch and password. This also covers cancelled and timed-out
jobs, where a cleanup step may not run.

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
checks `RUNNER_ENVIRONMENT`, `RUNNER_OS`, `RUNNER_ARCH`, `/.dockerenv` and
`docker version`, in that order, and exits 3.

A container job is refused because the engine listens on the host's 127.0.0.1,
which the job's container cannot reach.

`docs/github-action.md` gives self-hosted users the CLI steps, with
`sqlbranch branch rm` under `if: always()` and a short-lived branch as a backstop.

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
nuget.org. The release pull request sets it to the new version. For the few
minutes between the tag and the NuGet push the default does not resolve.

The script uses only 0.2.2 commands and JSON fields, and the test workflow runs
both the published version and a package built from the branch.

Alternatives: *always latest* (the same workflow changes under the user, and a
bad release breaks everyone); *build from source at the action's ref* (slow, and
not what was released); *a required `version` input* (every user copies a number).

Install: `dotnet tool install SqlBranch --version <v> --tool-path
$RUNNER_TEMP/sqlbranch/<v> --configfile <action>/action/nuget.config`, run from
`$RUNNER_TEMP`. The config file lists nuget.org only. Running outside the
workspace keeps the repository's `global.json` out of it. If that folder already
has the tool (second call in a job), the install is skipped.

The preinstalled .NET 10 is used rather than calling `actions/setup-dotnet`,
which keeps third-party code out of the action. That it works without that step
is **not verified**; task 4.2 settles it.

### D6. Inputs reach the script only as environment variables

`action.yml` maps each input, `github.event.pull_request.number` and nothing else
to `env:`; its `run:` line holds no expression. The script quotes every
variable, checks names against the CLI's own pattern, refuses CR and LF, and
passes paths as `--from-bak=<value>` so that a leading `-` is a value.
`image import` takes its source as an argument, so a relative path there gets a
`./` prefix.

`GITHUB_OUTPUT` gets only values the script made or checked. The tool's output is
printed between `::stop-commands::<random>` and its end marker, so a SQL error
message cannot issue workflow commands. Text the script puts into an annotation
has `%`, CR and LF escaped.

Alternative: *expressions inside `run:`*, the usual form and the usual hole.

### D7. Masking

1. If `SQLBRANCH_SA_PASSWORD` is set, mask it first.
2. Run `init`, the image step and `branch create`. By the `configuration` spec
   none of them prints the password.
3. Capture `branch conn --format json` in a variable, never on the log. Mask the
   whole string, then the password part, then write the outputs.

The generated password is letters and digits, so its form inside the connection
string is the password itself. Shell tracing is never turned on.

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
`github.event.pull_request.number`, so `pull_request_target` and review events
also get `pr-<number>`.

Alternatives: *fail and ask for a name* (breaks `push` and `schedule` for no
gain); *use the git branch name* (slashes and capitals are not allowed, and it is
text an outsider can choose).

### D10. `pull_request_target` warns

The event has secrets and a write token. The action is safe there with the base
branch's scripts, so it does not refuse, but running the pull request's scripts
is not safe. The action cannot tell which were checked out.

Alternative: *refuse*. Safer by default, but blocks correct uses.

### D11. Testing

- `ActionScriptTests` in `SqlBranch.Core.Tests` runs `action/run.sh` with fake
  `dotnet`, `docker` and `sqlbranch` programs on `PATH` and reads what they were
  called with. It runs under plain `dotnet test` and is skipped on Windows. The
  script stays compatible with Bash 3.2 so the tests also run on a Mac.
- `action-test.yml` calls the action with `uses: ./` on real runners. To test the
  branch's own tool it packs it as `0.0.0-ci`, adds that folder to
  `action/nuget.config` in its checkout, and passes `version: 0.0.0-ci`.

Alternative: *a Bash test framework*. A second test runner for one script.

## Risks / Trade-offs

- GitHub documents 14 GB of disk while 88 GiB was measured. With less than 60 GB
  free the default pool fails → the error names `pool-size`; the test workflow
  prints free space and uses the default pool so a change shows up.
- A runner image update can break the mount, .NET or jq → a weekly scheduled run
  of the test workflow.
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

For the maintainer, with the default this change is written for:

1. Hosted runners only? Default: yes (D2).
2. Root of this repository, no Marketplace listing for now? Default: yes (D4).
3. `require-thin` off by default? Default: yes (D8).
4. Warn rather than refuse on `pull_request_target`? Default: warn (D10).
