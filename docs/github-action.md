# The GitHub Action

The action gives a job its own SQL Server branch in one step. It is for
development and test use only. It is used as `vuglll/SqlBranch@v0.3.0`, or by
commit SHA, and it works from release v0.3.0.

```yaml
on: pull_request

jobs:
  test:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4

      - uses: vuglll/SqlBranch@v0.3.0
        id: db
        with:
          from-scripts: db

      - run: ./run-tests.sh
        env:
          ConnectionStrings__Default: ${{ steps.db.outputs.connection-string }}
```

The step installs the `sqlbranch` tool, creates the engine, builds one image,
creates one branch and returns its connection string. The engine, image and
branch stay until the job ends, and `sqlbranch` stays on `PATH` for later steps.
Nothing is removed at the end: the hosted runner's machine is discarded with
everything on it.

## Image sources

**SQL scripts** need no secret, so they work for pull requests from forks, and
they always match the pull request. They run on every job.

```yaml
- uses: vuglll/SqlBranch@v0.3.0
  with:
    from-scripts: db
```

**A backup** is restored in the job. It is the slowest choice.

```yaml
- uses: vuglll/SqlBranch@v0.3.0
  env:
    SQLBRANCH_AZURE_SAS_TOKEN: ${{ secrets.BACKUP_SAS }}
  with:
    from-bak: https://acme.blob.core.windows.net/backups/shop.bak
```

The action does not mask data in a backup. Mask it when the backup or the
archive is made, not in the pull request job.

**An exported image** (`sqlbranch image export`) has nothing to restore, so it
suits a large database that a nightly job prepares.

```yaml
- uses: vuglll/SqlBranch@v0.3.0
  env:
    SQLBRANCH_S3_ACCESS_KEY_ID: ${{ secrets.S3_KEY_ID }}
    SQLBRANCH_S3_SECRET_ACCESS_KEY: ${{ secrets.S3_SECRET }}
  with:
    from-archive: s3://s3.eu-west-1.amazonaws.com/images/shop.sbimg
```

A local path is relative to the workspace. `from-bak` and `from-archive` also
take an `https://` or `s3://` URL, which the tool checks.

## Storage secrets

There is no input for a secret. For a URL source, set the variable the tool
reads in the `env:` of the calling step or of the job:

| Variable | For |
|---|---|
| `SQLBRANCH_AZURE_SAS_TOKEN` | An `https://` Azure Blob URL |
| `SQLBRANCH_S3_ACCESS_KEY_ID` | An `s3://` URL |
| `SQLBRANCH_S3_SECRET_ACCESS_KEY` | An `s3://` URL |

A pull request from a fork gets no secrets, so a URL source fails there with
exit code 2 and the name of the missing variable.

## Repository settings

Every `sqlbranch` command runs in the workspace, so the repository's
[`.sqlbranch.yml`](configuration.md) applies, as do `SQLBRANCH_*` variables. For
example `port: 15000` changes the port in the connection string. The inputs
`pool-size` and `require-thin: true` win over the file. With `require-thin:
false`, a `requireThin: true` in the file still holds.

The folder the job's other steps work in does not matter: the action always
runs in the workspace root.

## More than one branch

A job may call the action again. Give each call its own `image-name` and
`branch-name`; the same image name twice fails with `image_exists`, and the
first connection string still works.

```yaml
- uses: vuglll/SqlBranch@v0.3.0
  id: shop
  with:
    from-scripts: db/shop
    image-name: shop
    branch-name: shop

- uses: vuglll/SqlBranch@v0.3.0
  id: crm
  with:
    from-scripts: db/crm
    image-name: crm
    branch-name: crm
```

For another branch of the same image, run `sqlbranch branch create second --from ci`
in a later step.

## Passwords and masking

The action registers the engine password and the connection string as masked
values before it sets any output, so later steps of the job show `***` for them
in the log. Masking hides exact text only. A step that encodes, splits or
rewrites the string can still print it. The engine listens only on the runner's
own machine and is discarded with it.

**`SQLBRANCH_SA_PASSWORD`.** Leave it unset, and the tool generates a password.
If you need to choose it, use a repository secret. The runner prints a step's
`env:` before the step starts, so a password written as a plain value in the
workflow is in the log before the action can mask it; a repository secret is
masked from the start of the job. Set it for the whole job, not for one call:

```yaml
jobs:
  test:
    runs-on: ubuntu-latest
    env:
      SQLBRANCH_SA_PASSWORD: ${{ secrets.SQL_PASSWORD }}
    steps:
      - uses: actions/checkout@v4
      - uses: vuglll/SqlBranch@v0.3.0
        with:
          from-scripts: db
```

The password is fixed when the engine is created. If only a later call has the
variable, the tool refuses it; if only an earlier call has it, a later call
cannot find the password to mask it and fails. A password with a line break is
refused.

**Errors can quote your data.** An error from SQL Server can quote a value from
your own scripts or data, and the step shows that message. The action replaces
only the secrets it was given.

**Job outputs.** The connection string cannot be passed to another job: GitHub
drops a job output that holds a masked value, and the engine is gone when the
job ends. Use it in the same job.

## Pull requests from outside

A `pull_request` run from a fork gets no secrets and a read-only token.
`from-scripts` works there; a URL source does not.

Code in a pull request can read the whole image. Where people outside your team
can open pull requests, use only masked or made-up data.

The action refuses `pull_request_target` with exit code 2, and no input turns
that off. That event has secrets and a write token, while scripts, archive URLs
and `.sqlbranch.yml` from a checked-out pull request could send those secrets
elsewhere. `workflow_run` and `issue_comment` carry the same risk when the
workflow checks out the pull request. The action cannot tell which commit was
checked out, so it does not refuse them: do not use them to run it on a pull
request's code.

## Do not cache real data

The action does not use `actions/cache`, and you should not add it for backups
or images that hold real data. Anyone who can open a pull request can read the
caches of the base branch.

## Pinning the action

Use a release tag, such as `vuglll/SqlBranch@v0.3.0`, or a commit SHA. There is
no moving `v0` tag: before 1.0 a minor release may change behavior. Each version
of the action installs one version of the tool, unless `version` says otherwise.

## Pool size and disk space

The tool's default pool is 60 GB, and it refuses to create a pool when less is
free. GitHub documents less disk for a hosted runner than it usually has, so if
the step fails with `host_disk_full`, or with `pool_full` for a large database,
set `pool-size`:

```yaml
- uses: vuglll/SqlBranch@v0.3.0
  with:
    from-scripts: db
    pool-size: 20GB
```

## Inputs

Give exactly one of `from-scripts`, `from-bak` and `from-archive`. No input may
hold a line break, and no input takes a secret.

| Input | Default | What it is |
|---|---|---|
| `from-scripts` | | Folder of SQL files to build the image from, relative to the workspace |
| `from-bak` | | Full database backup, a file or an `https://` or `s3://` URL |
| `from-archive` | | Exported image, a file or an `https://` or `s3://` URL |
| `image-name` | `ci` | Name of the image |
| `branch-name` | | Name of the branch. Without it, `pr-<number>` for a pull request and `run-<run id>` otherwise |
| `require-thin` | `false` | `true` fails the step when the pool cannot make thin clones; no other value than `true` or `false` is accepted |
| `pool-size` | | Size of the managed pool, for example `10GB`. Without it the tool's own setting applies |
| `version` | `0.2.2` | Exact version of the `sqlbranch` tool, 0.2.2 or later |

`image-name` and `branch-name` follow the SqlBranch naming rules: 1 to 63
characters, lowercase letters, digits, hyphen and underscore, starting with a
letter or digit. The prefix `sqlbranch_` is reserved, and a branch may not be
named `master`, `model`, `msdb` or `tempdb`.

## Outputs

| Output | What it is |
|---|---|
| `connection-string` | Connection string of the branch, masked in the job log |
| `clone-mode` | `thin` or `copy` |
| `branch-name` | Name of the branch |

A step that fails sets no output.

## Supported runners

The action runs only on GitHub-hosted x64 Linux virtual machines, such as
`ubuntu-latest` and `ubuntu-24.04`, with a local Docker daemon, `jq` and the
.NET 10 SDK. It refuses these before it installs anything:

- self-hosted runners;
- Windows, macOS and arm64 runners;
- container jobs (`container:`);
- a Docker endpoint that is not a local socket, or a daemon that does not answer;
- a runner without `jq`.

The check is best effort: it relies on what the runner and Docker report. If
.NET 10 is missing, add `actions/setup-dotnet` with `dotnet-version: 10.0.x`
before the action.

The action does not run on the `pull_request_target` event. Use `pull_request`.

## Self-hosted runners

The action does not run on a self-hosted runner: the machine keeps its state, so
a second run would find the image name taken and a killed job would leave its
branch behind. Use the CLI there instead. The machine needs Linux, Docker,
.NET 10 and `jq`. Give every job its own branch name, make the branch ephemeral,
and remove it even when the job fails.

```yaml
on: pull_request

jobs:
  test:
    runs-on: self-hosted
    env:
      BRANCH: ci-${{ github.run_id }}-${{ github.run_attempt }}
    steps:
      - uses: actions/checkout@v4

      - name: Install sqlbranch
        run: |
          dotnet tool update SqlBranch --version 0.2.2 --tool-path "$HOME/.sqlbranch-tool"
          echo "$HOME/.sqlbranch-tool" >> "$GITHUB_PATH"

      - name: Prepare the engine and the image
        run: |
          sqlbranch init
          sqlbranch image list --format json | jq -e 'any(.images[]; .name == "ci")' > /dev/null ||
            sqlbranch image build ci --from-scripts db

      - name: Create the branch
        run: |
          sqlbranch branch create "$BRANCH" --from ci --ephemeral --ttl 6h
          connection=$(sqlbranch branch conn "$BRANCH" --quiet)
          echo "::add-mask::$connection"
          echo "ConnectionStrings__Default=$connection" >> "$GITHUB_ENV"

      - name: Test
        run: ./run-tests.sh

      - name: Remove the branch
        if: always()
        run: sqlbranch branch rm "$BRANCH"
```

The image stays between runs. When the scripts change, remove it with
`sqlbranch image rm ci` so that the next run builds it again; an image that still
has branches is not removed without `--force`.

A job that is killed never reaches the last step. The time limit of
`--ttl 6h` alone deletes nothing: run `sqlbranch branch prune` on a schedule to
remove expired branches.

```yaml
on:
  schedule:
    - cron: '0 * * * *'

jobs:
  prune:
    runs-on: self-hosted
    steps:
      - run: '"$HOME/.sqlbranch-tool/sqlbranch" branch prune'
```

The mask covers the whole connection string. A generated password is not masked
on its own: do not print it. Code from a pull request runs on your machine, so
GitHub advises against self-hosted runners for public repositories.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | The branch is online and the outputs are set |
| 1 | An operation failed |
| 2 | An input, a setting or the event is not accepted |
| 3 | The runner or environment is not ready |

When a `sqlbranch` command fails, the step ends with that command's exit code
and one error annotation: the stage, the tool's [error code](cli-output.md) and
its message, with the secrets the action was given replaced by `***`. The tool's
warnings are printed in the log. Its other output is not.

## Errors the action adds

| Message about | Code | What to do |
|---|---|---|
| `pull_request_target` | 2 | Use the `pull_request` event |
| An input that holds a line break | 2 | Give a single line, without `\|` block style in YAML |
| Not exactly one of the three sources | 2 | Give one of `from-scripts`, `from-bak`, `from-archive` |
| A folder or file that does not exist | 2 | Check the path, and that the job checked the repository out |
| An invalid `image-name` or `branch-name` | 2 | Follow the naming rules above; a git branch name with `/` is not valid |
| `require-thin` not `true` or `false` | 2 | Use `true` or `false` |
| `version` not an exact supported version | 2 | Give one version such as `0.2.2`; ranges are refused |
| `SQLBRANCH_SA_PASSWORD` with a line break | 2 | Store the password as a single line |
| Self-hosted, not Linux, not x64, or a container job | 3 | Run on `ubuntu-latest` without `container:`, or use the CLI |
| Docker not available, not local, or not answering | 3 | Use the hosted runner's own Docker |
| `jq` not found | 3 | Run on a hosted Ubuntu runner, which has it |
| `RUNNER_TEMP` not usable | 3 | Run on a hosted runner and leave the variable alone |
| No .NET 10 SDK or runtime | 3 | Add `actions/setup-dotnet` with `dotnet-version: 10.0.x` |
| `require-thin` and the clone mode is not `thin` | 3 | Read the warning above the error, or leave `require-thin` off |
| The tool could not be installed | 1 | Check the version. A new release takes a while to appear on nuget.org |
| The installed tool reports another version | 1 | Report it as a bug |
| The branch is not online, or reading its connection string gave a warning | 1 | Run `sqlbranch branch list` in a step with `if: always()` |
| No clone mode or no connection string from the tool, or one with a line break | 1 | Report it as a bug |
| The password in the connection string cannot be found, so it cannot be masked | 1 | Set `SQLBRANCH_SA_PASSWORD` for the whole job, not for one step |
