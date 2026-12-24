# The GitHub Action

The action gives a job its own SQL Server branch in one step. It is for
development and test use only. It is used as `vuglll/SqlBranch@v0.3.0`, or by
commit SHA, and it works from release v0.3.0.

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
`ubuntu-latest` and `ubuntu-24.04`, with a local Docker daemon and the .NET 10
SDK. It refuses these before it installs anything:

- self-hosted runners;
- Windows, macOS and arm64 runners;
- container jobs (`container:`);
- a Docker endpoint that is not a local socket, or a daemon that does not answer.

The check is best effort: it relies on what the runner and Docker report. If
.NET 10 is missing, add `actions/setup-dotnet` with `dotnet-version: 10.0.x`
before the action.

The action does not run on the `pull_request_target` event. Use `pull_request`.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | The branch is online and the outputs are set |
| 1 | An operation failed |
| 2 | An input, a setting or the event is not accepted |
| 3 | The runner or environment is not ready |
