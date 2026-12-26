# Changelog

## 0.3.0 (unreleased)

Pool format upgrade and image refresh ship together in this release.

### Read this before you upgrade a pool

- **`sqlbranch pool upgrade --yes` cannot be undone, and 0.2.x clients cannot
  use the pool after it.** Stop every 0.2.x `sqlbranch` command and test run
  that uses the pool first, then update both the `sqlbranch` tool and the
  SqlBranch.Testing package in every test project to 0.3 or later. With the
  engine running, 0.2.0, 0.2.1 and 0.2.2 `image rm`, `branch create`,
  `branch list`, `status` and `engine start` exit 1 with `operation_failed`
  and this message. The pool is unchanged. SqlBranch.Testing 0.2.x create
  throws the same text:

  ```text
  The engine credentials file in <pool> is not valid.
  ```

  It gives no hint to upgrade. With the engine stopped, 0.2.x `branch list`
  exits 3 `engine_stopped` as before.

- **With the engine running, 0.2.x `image list` and `image export` still run on
  an upgraded pool but read only the first version of an image.** After
  `image build --replace` they list and export that first, older version, not
  the current one. Once `image prune` removes it, the name no longer shows in
  `image list` and `image export` exits 1 `image_not_found`.

- **Tests that skip on the SqlBranch.Testing 0.2.x availability check
  silently stop running after the upgrade.** The check returns false and
  logs nothing, so those tests are skipped instead of failing, and a green
  run can mean that nothing ran. Update the package in every test project,
  including CI projects, and watch the skipped count.

See [docs/engine.md](docs/engine.md#sqlbranch-pool-upgrade---yes) and
[docs/testing.md](docs/testing.md#older-packages-on-an-upgraded-pool).

### Security

- SQL that runs in the engine could overwrite the engine password file, for
  example with `BACKUP DATABASE ... WITH FORMAT` in a build script, and so make
  the pool unusable. The file now belongs to root with mode 600, and the pool's
  top folder and engine folder belong to root with the sticky bit (mode 1775).
  Storage that does not enforce file ownership, such as a folder shared from
  macOS into Docker Desktop, cannot be protected; `init` and builds that run
  SQL warn about it.
- Existing pools repair themselves: `init`, `pool upgrade`, and `image build`
  with scripts, post-scripts or a BACPAC set the owners and modes again. The
  file's content and the pool format do not change.
- A 0.2.x `init` can undo the protection when the engine container is missing,
  because it gives the whole pool back to SQL Server's user. The next `init` or
  such a build of this release repairs it.
- The top folder of a `plain` pool becomes mode 1775. A folder that you had set
  to 0700 can then be listed by other local users of the machine. One that was
  0777 is no longer writable by everyone, so creating `<pool>/import` by hand on
  Linux may need `sudo`.

### Added

- `sqlbranch branch snapshot <branch> --as <image>` seals the current data of a
  branch as a new image. It needs SQL Server 2022 or later. The branch stays
  online; its writes wait while the files are cloned, which in copy mode is the
  whole copy. A snapshot is not masked: see
  [docs/branches.md](docs/branches.md#branch-snapshot).
- A GitHub Action, used as `uses: vuglll/SqlBranch@v0.3.0`. On a GitHub-hosted
  x64 Linux runner it installs the tool, builds or imports one image from SQL
  scripts, a backup or an exported image, creates a branch and returns its
  connection string, masked. It refuses `pull_request_target` and self-hosted
  runners; see [docs/github-action.md](docs/github-action.md).
- `sqlbranch pool upgrade --yes` moves a pool from format 1 to format 2. It
  changes pool metadata only, never image or branch data, databases or the
  engine container, and exits 0 without changes on a pool that is already
  format 2. Only one upgrade runs at a time. A running or unfinished upgrade
  blocks writes with `pool_upgrade_required` until the same command is run
  again. A branch record it cannot read is left as it is with a warning that
  names `sqlbranch branch rm <name>`.
- Pool formats. `init` still creates format-1 pools, `status` reports the
  format (`poolFormat`), and this release reads both formats.
- Image version IDs on format-2 pools, with a UTC publication time to the
  millisecond. IDs for a name keep increasing even when the clock goes back
  or the name is removed and reused. Branches record their base version;
  plain `branch reset` and fixture reset restore it. A removed or unknown base
  makes reset fail without changing the branch. After the upgrade, a branch
  older than its image's last build has an unknown base; use
  `branch reset <name> --latest`, or remove and create it again.
- Error codes `catalog_busy` (exit 1: a second upgrade, an upgrade that runs
  out of time, or an image in use during adoption) and
  `pool_upgrade_required` (exit 3: image and branch writes during an
  unfinished upgrade; the fix is `sqlbranch pool upgrade --yes`).
- `publishWait` / `SQLBRANCH_PUBLISH_WAIT` sets how long the upgrade waits for
  running operations. The default is `10m`; accepted values are `1m` to
  `1440m` or `1h` to `24h`. An invalid value fails every command with
  `config_error`.
- An image with an unreadable catalog on a format-2 pool shows in
  `image list` as "catalog unreadable" (`catalogReadable` false), and
  `sqlbranch image rm <name>` removes it.

- **Image refresh.** Run `sqlbranch pool upgrade --yes` on a format-1 pool
  before using the new commands and options below. They return
  `pool_upgrade_required` on format 1.
  - `image build --replace` and `image import --replace` publish a new current
    version, or the first version when the name is unused. Replacement builds
    accept backup files, backup URLs and scripts. BACPAC replacement is
    unsupported. Plain builds and imports still return `image_exists` for an
    existing name.
  - `image list --versions` shows every retained version and marks the current
    one.
  - `image prune --keep <n>` keeps the newest `<n>` versions per image,
    including the current one, and every older version pinned by a branch.
    It skips busy names, unreadable catalogs and versions being exported.
    An unreadable branch record stops the run. Prune runs only when requested.
  - `branch reset --latest` discards local edits and moves the branch to the
    current version, including when the old base was removed or is unknown.
    Plain CLI and fixture resets stay pinned to the recorded base.
- `branch list` adds `outdated` in JSON and marks branches pinned to an older
  retained version as `behind` in text. `outdated` is false for the current
  base and null on format 1 or when the base is removed, unknown or unrecorded.
- On format 2, `status` reports interrupted version work using the mismatch
  kinds `unpublished_version`, `pruned_version` and `catalog_temporary` once
  the writer is gone.

### Changed

- **The pool no longer needs room for the backup while an image builds.**
  `image build --from-bak` copies the backup to the engine container's own disk
  when that has room, and deletes the copy right after the restore. Docker's
  disk then needs room for the backup.
- A build whose restored files do not fit the pool now fails with `pool_full`
  before the backup is copied. That message says that the backup itself was not
  checked yet, because a differential backup or one from a newer SQL Server
  only shows after the copy.
- Ctrl+C now cancels a `--from-bak` build and removes what it made; a second
  Ctrl+C stops at once. When something cannot be removed, the message names it.
- `status` lists a copy of a backup that a killed build left on the engine's own
  disk as `staged_backup`, and the next `image build` removes it.
- One build copies its backup at a time; a second one waits.
- When the restored files of a backup do not fit a `loop-xfs` pool, the
  `pool_full` message names a `poolSize` that would fit them.
- Library: `ImageCatalog.ListAsync` in SqlBranch.Core, which ships inside
  SqlBranch.Testing, now needs the pool location when no parsed credentials
  are passed, and throws `ArgumentNullException` without it.
- On a finished format-2 pool, `branch create` and `branch reset` move from
  the shared image lock to a shared catalog lock held from version selection
  through the branch record write. They can proceed during replacement staging
  and retry an exclusive catalog hold every 250 ms for up to 30 seconds before
  returning `catalog_busy`.
- Publication and `image rm` poll for the exclusive catalog lock every 250 ms
  without queueing, so new creates and resets can proceed while they wait.
  `publishWait` (default `10m`) now also bounds each wait phase separately,
  including a replacement's wait for a running prune before staging.

### Fixed

- A BACPAC build that fails before reading the package, for example because
  the image name already exists, no longer reports "Detached database users:
  none" and zero counts. The detach results appear only once they are known.
- `teardown` waits up to 30 seconds for user databases to finish recovery before
  it drops them. Before, a teardown that had to start the engine could warn
  "Could not drop the database" and leave the database out of its list. The
  files were deleted either way.
- A Docker command that fails before it reads its input is reported with
  Docker's own error. Before, the message could be "Broken pipe".

## 0.2.3 (2026-12-24)

### Security

- **A crafted `.sqlbranch.yml` could crash the tool and the test package.**
  YamlDotNet is updated from 18.1.0 to 18.1.2 for
  [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h)
  (CVE-2026-142212, high severity). A small config file with a key that
  contains itself ended the process with a stack overflow, for example when
  running `sqlbranch` in a repository you do not trust. It is now a
  `config_error`. Update both the `sqlbranch` tool and the SqlBranch.Testing
  package.

## 0.2.2 (2026-11-21)

The first release from the public repository.

### Changed

- **Faster BACPAC builds with login-mapped users.** The scratch copy now keeps
  the package's unchanged entries byte for byte instead of decompressing and
  recompressing them: about 184 MB/s instead of about 8 MB/s, so the rewrite
  of a 10 GB package takes about a minute instead of about 20. Packages over
  4 GB (Zip64) are supported. A package the copy cannot reproduce safely, for
  example an encrypted or multi-disk archive, is refused with
  `bacpac_invalid`.

### Added

- Contributing guide (contributions need a signed Contributor License
  Agreement), code of conduct, security policy, issue and pull request
  templates.
- `NOTICE` and `THIRD-PARTY-NOTICES.md`, also included in both packages.
- Package project URL, copyright and tags.

## 0.2.1 (2026-11-20)

### Fixed

- **BACPAC builds from real Azure SQL exports.** Database users mapped to
  server logins are now imported as users without a login, keeping their
  permissions, role memberships and schema ownership, instead of failing the
  build. The package's logins are not created on the engine, and the supplied
  file is not modified: SqlBranch imports a validated scratch copy, which needs
  about one package size of extra client space. The result lists
  `detachedUsers`, `removedLogins` and `removedServerObjects`. Users mapped to
  Windows or external-provider logins still stop the build with
  `unsupported_feature`. The `bacpac_login_users` error is retired.
- Azure exports link a user to its login with a `Login` relationship; these
  users are now recognised.
- A failed BACPAC import now lists the SQL Server error numbers.
- The `SqlBranch.Testing` readme says how to install the `sqlbranch` tool.

BACPAC builds are still preview.

## 0.2.0 (2026-11-20)

The first release. It covers the 0.1 and 0.2 milestones of the
[roadmap](docs/roadmap.md), plus three cloud features marked preview.

Packages: `SqlBranch` (the `sqlbranch` .NET tool) and `SqlBranch.Testing`.

### Branching core (0.1)

- `sqlbranch init`, `status`, `doctor`, `engine start|stop`, `teardown`.
- `image build --from-bak`, `image list`, `image rm`. Images get a rebuilt,
  minimal log so branches stay cheap; `--keep-recovery-model` keeps the
  source's recovery model.
- `branch create`, `list`, `conn`, `reset`, `rm`, and `--copy` branches for
  benchmarks and write-heavy work.
- Thin mode by default: the tool creates and mounts its own XFS pool where the
  machine has none, and falls back to copy mode, always reported.
- A choice of development edition (`developer`, `standard-developer`,
  `enterprise-developer`), text and JSON output, stable exit codes, and
  `.sqlbranch.yml`.

### Tests and agents (0.2)

- `SqlBranch.Testing`: a fresh branch per test class or test, in one line of C#,
  for xUnit, NUnit and MSTest. See [docs/testing.md](docs/testing.md).
- Images built from SQL scripts, and post-build scripts (for example data
  masking) for backup images.
- Short-lived branches with a time limit, and `branch prune`.
- An agent skill generated from the command metadata.

### Preview

These work and are covered by integration tests, but have not yet been run
against real Azure or S3 accounts. Their release gate is 0.3.

- Building an image from a backup URL on Azure Blob Storage or S3.
- `image export` and `image import`, to a file or to cloud storage. Archives
  are zstd-compressed; import also reads gzip.
- Building an image from a BACPAC with SqlPackage (`--from-bacpac`). `doctor`
  reports SqlPackage as optional.

### Verified

- x86-64 Linux: a 50 GB image branches in about 0.4 s;
  `sqlbranch branch create` takes 2.1 to 2.5 s. The README quick start ran on a
  clean server, and the full integration suite passed on native XFS.
- Docker Desktop for macOS and Colima: thin mode through the managed pool.
- **Not verified:** Docker Desktop for Windows. If the managed pool cannot be
  mounted there, `init` falls back to copy mode and says so.

### Known limits

- Thin branches under heavy scattered writes cost about 5 times a full copy
  (gate G2); use `--copy` for that work.
- Full, single-file backups only; one engine, one host, one user. See the
  README's Limits section.
- For development and test use only, never production data.
