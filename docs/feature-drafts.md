# Feature drafts

Each draft becomes one OpenSpec change. Start the proposal from the draft, but
re-check its facts first: drafts age. Order and prerequisites are in
`docs/roadmap.md`.

---

## F1 `add-cloud-backup-source` (0.3)

**Why.** Most teams keep backups in cloud storage, not on a laptop. Downloading
a large backup first doubles the disk and the wait.

**Behavior sketch.**
- `image build <name> --from-bak <url>` accepts an Azure Blob Storage URL
  (`https://...blob.core.windows.net/...`) or an S3 URL (`s3://...`). The
  engine restores straight from the URL. Nothing is downloaded to the client.
- Credentials come from environment variables or flags (a SAS token, or an S3
  access key and secret). They are given to the engine for the one restore,
  removed afterwards, and never written to the manifest, logs or config.
- This covers: SQL Server on VMs that back up to Blob or S3, copy-only backups
  taken on Azure SQL Managed Instance, and any service that can write a native
  backup to S3-compatible storage.
- For Managed Instance the build checks the backup's version first and, on a
  mismatch, says which engine image to use.

**Needs first.** 0.1 archived.

**Verify before proposing.**
- Restore from URL inside the Linux container, for both Blob and S3, including
  certificate requirements for S3 endpoints.
- Managed Instance: a copy-only backup restores to SQL Server 2022 only from
  an instance on the SQL Server 2022 update policy, and to SQL Server 2025
  only from one on the 2025 policy. Instances on "Always-up-to-date" cannot be
  restored to SQL Server at all; those users need the BACPAC route.
- Managed Instance blocks copy-only backups when the database is encrypted
  with a service-managed key.
- Amazon RDS and Google Cloud SQL: how their native backup exports land in
  storage, and whether Google's S3-compatible endpoint works with the engine.
- How to test this in CI without a cloud account (a local S3-compatible
  server is the likely answer).

---

## F2 `add-bacpac-source` (0.3)

**Why.** Azure SQL Database cannot produce a native backup. A BACPAC export
gives teams a portable package of database schema and data.

**Behavior sketch.**
- `image build <name> --from-bacpac <file-or-url>` imports the export into
  the engine, then seals the image like any other.
- Produce the package separately with the Azure portal or the user's
  own SqlPackage installation, then build with `--from-bacpac`.
- Output shows package size before import and time per phase.
- Post-build scripts (0.2) run as usual, so masking works the same way.

**Needs first.** 0.2 archived (the build pipeline with post-build scripts).

**Verify before proposing.**
- SqlPackage on Linux, macOS and inside the engine container: where it runs
  best and how it is installed.
- Import time and failure modes for 10 GB and 50 GB databases.
- Which Azure SQL Database features do not import into SQL Server, and how to
  report them clearly.
- How SqlPackage imports database users mapped to server logins.

---

## Follow-up draft `add-consistent-azure-sql-export` (unscheduled)

**Why.** Automate an Azure SQL Database export and optionally take a
transactionally consistent snapshot while writes continue.

**First open question.** How can a user-installed SqlPackage authenticate
to Azure SQL without exposing reusable credentials in argv? SqlPackage
170.5.96.0 rejects `/Profile` for Export, and its documented password and
access-token options put credentials in argv. Resolve this before
proposing direct export. [SqlPackage Export parameters](https://learn.microsoft.com/en-us/sql/tools/sqlpackage/sqlpackage-export)

**Behavior sketch.** A future `--from-azure-sql <connection-variable>`
would export the live database read-only, warn about concurrent writes,
then import and seal. An explicit `--consistent` would warn of charges,
create a same-server database copy, wait until
online, export it, and remove only the verified copy. A collision must
leave the existing database intact. Ambiguous creation, replacement,
cancellation or failed removal must preserve the source and any unverified
resource, identify possible ongoing charges and provide recovery guidance.

**Needs first.** F2 shipped. Prove management-plane create-only and
identity-safe deletion (or equivalent exclusivity), including a concurrent
replacement and a lost create response, in a disposable authorized account.
Determine required permissions and billing before scheduling this feature.

---

## F3 `add-image-export-import` (0.3)

**Why.** Building an image from a large backup takes a while. One person or
one build machine should do it once, and everyone else should just fetch the
result.

**Behavior sketch.**
- `image export <name> --to <file-or-url>` writes one compressed archive
  holding the sealed files and the manifest. The target is a local path, an
  Azure Blob Storage URL or an S3 URL.
- `image import <file-or-url> [--as <name>]` fetches the archive, checks its
  SHA-256 against the manifest, and adds the image to the pool.
- Import refuses an image built by a newer engine version than the local one
  and says which engine image to use.
- An imported image is a full copy on that machine, once. Branches from it
  are thin as usual.
- Export never includes branches, credentials or engine state.

**Needs first.** 0.1 archived. Cloud URLs reuse the credential handling from
`add-cloud-backup-source`.

**Verify before proposing.**
- Which compression gives the best time for database files (try zstd), and
  export and import times for 10 GB and 50 GB images.
- Whether the archive can be streamed straight to and from storage without a
  temporary copy.
- Whether an image built under emulation on Apple Silicon imports cleanly on
  x86-64 and the reverse.

---

## F4a `add-pool-format-upgrade` (0.3)

**Why.** Image refresh (F4) keeps several versions of an image and pins each
branch to its version. SqlBranch 0.2.x tools know nothing about versions and
must not write to such a pool. Split out of F4 on 2026-11-24 so that the
breaking, opt-in part ships and is reviewed on its own.

**Behavior sketch.**
- Pools have a format. 0.2.2 pools and pools `init` creates in 0.3 use
  format 1. `status` reports it.
- `sqlbranch pool upgrade --yes` moves a pool to format 2, one way. It rewrites
  the engine credentials file so 0.2.x tools stop, waits up to `publishWait`
  for running work, gives each image a first version ID and records each
  branch's base. An interrupted upgrade blocks writes until it is rerun.
- On format 2 every existing build source and import writes a per-name
  catalog with version IDs; `branch create` records its base; reset restores
  it and refuses a removed or unknown base.
- 0.2.x tools and SqlBranch.Testing 0.2.x fail on an upgraded pool with a
  fixed message; the release notes quote it.

**Needs first.** 0.2 archived.

**Verify before proposing.**
- Exactly what each 0.2.2 command and SqlBranch.Testing 0.2.x do on a pool
  whose credentials file has a new shape.
- That the credentials-file rename is atomic at every kill point on directory
  and loop-xfs pools.

---

## F4 `add-image-refresh` (0.3)

**Why.** Teams want this morning's data, not last month's. The simple version
is a nightly job: rebuild the image while nobody is working, and have fresh
data ready at 9 am.

**Behavior sketch.**
- `image build <name> ... --replace` builds a new version of an existing
  image from backup or scripts and switches the name only on success. A failed
  build leaves the current version in place.
- Each version is kept as `<name>@<timestamp>`. Existing branches keep
  working on the version they came from. New branches use the newest version.
  Plain CLI and fixture resets restore the branch’s pinned version.
- `image list --versions` shows each version’s size and branch count.
  `image prune --keep <n>` keeps the newest n per image plus every pinned version.
- `image import --replace` publishes a verified archive as a new version.
- `branch list` marks branches that sit on an older version, and
  `branch reset <name> --latest` moves one to the newest.
- Scheduling is left to the tool the team already has: cron, launchd, Task
  Scheduler or a CI schedule. The docs give a copy-paste example for each,
  plus the full nightly recipe: build from a cloud backup, run masking
  scripts, export to shared storage.

**Needs first.** 0.1 archived; F4a `add-pool-format-upgrade` archived
(2026-11-28). The nightly recipe also uses `add-cloud-backup-source` and
`add-image-export-import`.

**Spec note.** One existing requirement changes for backup and scripts builds: building with the name
of an existing image fails today. With `--replace` it is allowed. Propose it
as a MODIFIED requirement in `images`.

**Verify before proposing.**
- Disk needed while two versions exist, and a clear message when there is not
  enough.
- That a build running overnight does not slow or block branches in use.

---

## Follow-up draft `add-bacpac-replacement` (unscheduled)

**Why.** Teams that refresh from BACPAC need to keep existing branch bases.

**Behavior sketch.** Extend F2’s name reservation rule to accept an occupied
name only for an explicit BACPAC replacement. Publish a fully imported and
sealed version using F4’s rules and preserve the previous version on failure.

**Needs first.** F2 archived and F4 version publication available.

**Verify before proposing.** Exercise failed import, overlapping builds and
a branch pinned to the prior version across a successful BACPAC refresh.

---

## Follow-up draft `seal-pool-records` (unscheduled)

**Why.** SQL in a build script can run `BACKUP DATABASE` over `branch.json`,
`catalog.json` and the version-ID files, because SQL Server's user may write
them. `harden-credentials-file` protects only the engine password file.

**Behavior sketch.** Make these records read-only (0444) when they are written,
as sealed manifests already are. SqlBranch 0.3 replaces them by rename, so its
own writes keep working. Repair existing records under their image and branch
locks. New files and a full disk stay possible.

**Needs first.** `harden-credentials-file` archived (2026-12-25).

**Verify before proposing.**
- 0.2.2 writes `branch.json` in place. On a read-only record its `branch reset`
  replaces the database, then exits 1, and so does every retry. Consider sealing
  only on format-2 pools, which 0.2.x already refuses.
- That every 0.3 writer replaces the record by rename and none writes in place.

---

## F5 `add-github-action` (0.3)

**Why.** Pull requests are where a fresh, realistic database pays off most.

**Behavior sketch.**
- A composite action installs the CLI, prepares a pool and starts the engine.
- Inputs: image source (scripts directory or a cached backup), branch name
  (default `pr-<number>`), `require-thin`.
- Outputs: connection string, clone mode.
- A post step removes the branch.

**Needs first.** 0.2 archived. Gate G4 passed on 2026-11-15: a hosted
`ubuntu-latest` runner made a thin pool in 0.4 s and created branches in
about 260 ms (see `docs/research/spike-results.md`). The working probe is in
`spike/g4-probe/`.

**Verify before proposing.** The runner had 88 GiB free and keeps nothing
between jobs, so the image must be built or imported in each job: decide
between building from scripts, importing an exported image, and caching.
Re-check that `sudo mount -o loop` still works on hosted runners.

---

## F6 `add-branch-snapshots` (0.3)

**Why.** "Save this state" makes branches feel like git.

**Proposed 2026-12-25** as `openspec/changes/add-branch-snapshots`. That change is now
the source: `branch snapshot <branch> --as <image>`, and image manifests that record
their parent. Its writes are paused; the branch is not detached. `--from-branch`
moved to the next draft.

**Needs first.** 0.1 archived.

---

## F6a `add-branch-from-branch` (0.3)

**Why.** "Branch from my branch" in one step. Since F6 a user gets the same with
`branch snapshot dev1 --as tmp` and `branch create dev2 --from tmp`, but has to remove
the image later.

**Behavior sketch.**
- `branch create <name> --from-branch <branch>` clones the files of the branch directly.
  No image is made, also not a hidden one.
- The new branch gets the base of its source (`image`, `imageVersion`, `baseKnown`), so
  `image prune` keeps that version. Labels, time limit and `--copy` are not inherited.
- `branch reset` returns it to the original image, not to the source branch. The output
  of the create says so. For a reset to the copied state, take a snapshot.
- `--from-branch` with `--from` or `--copy`, or with its own name, exits 2. `defaultImage`
  is not used. `requireThin` applies. JSON gets `branch.sourceBranch`.

**Known problems to solve** (from the reviews of F6, 2026-12-25).
- **A copy process that outlives its client.** The folder of a branch has a name that can
  be used again. After a cancel and a retry of `dev2`, the old `cp` could write into the
  new folder. Clone into a folder of its own per attempt, and move it only after the
  worker ended and the pause check passed. `status` must list abandoned attempts. Test: a
  cancel between two files, then the same name at once.
- **Records without a base** (pool format 1, or written by 0.2.x). They are bound later by
  comparing `createdAt` with the image's `builtAt`. The copy is newer than its source, so
  it could be bound to an image built after the source. Idea: a field `baseCreatedAt`,
  used by `PoolUpgrader`, `BranchResetter`, `ImagePruner` and both places in `ImageCatalog`.
- **Reset on format 1.** A reset loads the image of that moment, so it must also set
  `baseCreatedAt`, or a later upgrade marks the base as unknown. 0.2.3 drops the field on
  a reset but keeps the old `createdAt`: then the base is unknown, which is safe and has to
  be documented. Keep the real `createdAt`. Test: copy, reset (also with 0.2.3), upgrade.
- **Handing over the base.** Hold the lock of the source until the new record is written.
  Test with an `image prune` that scans meanwhile, a new version, and the removal of the
  source right after: the new branch must still reset to the old version. A shared catalog
  lock while the record is written, as in create and reset, may be simpler.
- **Space.** The main spec says creating a branch grows a thin pool by less than 16 MiB.
  Keep that for `--from-branch` with an idle source, or change the requirement with a
  measured number, because recovery of the copy also writes.
- **Ctrl+C.** `BranchCommands` has no Ctrl+C handling, and `BranchCreator` drops its list
  of leftovers on a cancel. Both have to change, because the pause must end on a cancel.
- **Lock conflicts.** A busy source is `operation_failed`, a taken name is `branch_exists`.
  Test both orders.
- A source whose image was removed can still be copied; `branch reset` of the copy then
  fails with `image_not_found`.

**Needs first.** `add-branch-snapshots` archived (the pause and its checks).

**Verify before proposing.** That a one-step command is still wanted once snapshots are
in use. How 0.2.3 treats a record with `baseCreatedAt`.

---

## F7 `add-mcp-server` (0.3)

**Why.** Agents should get a sandbox database through a tool call, with
guardrails, instead of shell access.

**Behavior sketch.**
- `sqlbranch mcp` serves tools over stdio: list images, create and remove a
  branch, get a connection string. Reset comes later (`add-mcp-reset`).
- Agent-created branches are always short-lived and labeled.
- No tool can touch the engine, images, or branches the agent did not create.

**Needs first.** 0.2 archived (labels, time limits, agent skill).

**Verify before proposing.** The current MCP SDK for .NET and its transport
options.

---

## F8 `add-aspire-integration` (0.4)

**Why.** .NET Aspire is where many .NET teams now wire up local dependencies.

**Behavior sketch.**
- `builder.AddSqlBranch("db", image: "shop")` gives the app host a branch and
  hands the connection string to projects that reference it.
- The branch is removed when the app host stops, unless marked persistent.

**Needs first.** 0.2 archived.

**Verify before proposing.** The current Aspire resource and lifecycle APIs.

---

## F9 `add-windows-refs-backend` (0.4)

**Why.** Teams with SQL Server installed on Windows should not need Docker.

**Behavior sketch.**
- The pool is a folder on a ReFS volume or Dev Drive. Clones use block
  cloning.
- Branches attach to a local SQL Server instance named in the config.
- `doctor` checks the volume type and the instance's file permissions.

**Needs first.** 0.1 archived, and a short Windows spike equal to gate G1.

**Verify before proposing.** That copies by the service account are block
clones; the 8176-clones-per-block limit and what happens when it is reached.

---

## F10 `add-live-source` (0.4)

**Why.** Asking for a backup file is a hurdle. Many users want "branch from
that server".

**Behavior sketch.**
- `image build <name> --from-server <connection> --database <db>` takes a
  copy-only backup and builds the image from it.
- The connection needs backup permission only. The source is never modified.

**Needs first.** 0.1 archived.

**Verify before proposing.** How to move the backup when the source server
and the engine do not share storage.

---

## F11 `add-isolated-branches` (0.4)

**Why.** Some tests change server-level state (logins, jobs, settings) and
need a whole instance.

**Behavior sketch.**
- `branch create <name> --from <image> --isolated` starts a dedicated
  container with its own port. The files are still clones.
- `status` lists isolated branches with their memory use.

**Needs first.** 0.1 archived.

**Verify before proposing.** Start-up time and memory per extra instance.

---

## F12 `add-podman-runtime` (0.5)

**Why.** Some companies do not allow Docker.

**Behavior sketch.**
- `runtime: podman` in the config. Same commands, same output.

**Needs first.** 0.1 archived (the container runtime boundary).

**Verify before proposing.** Rootless Podman and the engine's file ownership.

---

## F13 `add-ef-migrations-source` (0.4)

**Why.** Many .NET teams keep their schema as Entity Framework Core migrations.
Today they must run `dotnet ef migrations script` and build from the script
folder; asked for on r/programiranje (2026-11-22) as the way they set up test
databases with Testcontainers.

**Behavior sketch.**
- `sqlbranch image build app --from-ef-migrations src/App.Data` builds an image
  from an empty database by applying the project's migrations, then runs any
  `--post-script` files (for example a seed), and seals it like a script build.
- Options for the startup project and the DbContext when the project has more
  than one, matching `dotnet ef`.
- The manifest records the project, the last migration applied and the EF Core
  version, so `image list` shows which schema an image has.

**Needs first.** 0.2 archived.

**Verify before proposing.** Whether to call the `dotnet ef` tool (a dependency
the user installs, like SqlPackage) or to load the migrations assembly
directly; how `--idempotent` scripts behave with the script build's batch and
restriction rules; and EF Core versions to support.

---

## F14 `add-branch-pool` (later)

**Why.** `branch create` takes about 2.5 s end to end, most of it attaching
the database, not cloning. A test suite or an agent that wants a database
the moment it starts still waits for that. Keeping a few branches of an
image ready, already attached, makes handing one out close to instant.

**Behavior sketch.**
- A per-image setting (for example `branchPool: { shop: 4 }`) keeps that
  many unclaimed branches of the image's current version attached.
- `branch create <name> --from shop` and `SqlBranchDatabase.CreateAsync`
  claim a ready branch when one exists: rename the database, write the
  branch record, return. Otherwise they create one as today.
- The pool refills in the background after a claim, never blocking the
  caller. Ready branches are hidden from `branch list` by default and
  shown with a flag; they count toward pool space in `status`.
- After a refresh publishes a new version, ready branches of the old
  version are dropped and replaced; claimed branches are untouched.
- In copy mode a ready branch costs a full copy each, so the setting is
  refused or capped there.

**Needs first.** `add-pool-format-upgrade` and `add-image-refresh`
archived (versions, so the pool knows when it is stale).

**Verify before proposing.** Where the time in `branch create` actually
goes (clone, attach, record write) on Linux and Docker Desktop, and
whether renaming an attached database is fast and safe with open
connections refused. Who refills the pool when no SqlBranch process is
running: a long-lived process, the next command, or the fixture host.

---

## Follow-up from add-branching-core: a killed build can leave an image folder with no manifest

**Why.** The build's shell steps run through `docker exec` and finish even when
the client is killed. A kill during the seal step can leave
`/pool/images/<name>/` without `manifest.json`. `status` lists only folders
that hold a manifest, so it exits 0, while a later `image build <name>` fails
because the name check sees the folder.

**Behavior sketch.**
- `status` reports an image folder with no manifest and no running build lock
  as a mismatch, and the name check treats it the same way.
- The same sweep covers `/pool/images/.removing-*`.
- A Ctrl+C while the build creates `/pool/images/<name>` can leave the empty
  folder too, although the message says that everything was removed. Found by
  reading the code, not reproduced.

**Needs first.** 0.1 archived.

**Verify before proposing.** Kill a build at each step after `seal`.

## Follow-up from add-branching-core: the staged backup counts against the pool

**Done.** Built as `stage-backups-outside-pool`, archived 2026-12-25. The text below is
the original draft.

**Narrowed 2026-11-19.** Builds from a backup URL (`add-cloud-backup-source`)
restore straight from the URL and stage nothing, so this applies only to builds
from a local `.bak` file.

**Why.** `image build` copies the `.bak` into the build folder in the pool
before the restore, so the pool must hold the backup and the restored files at
once. In the 9.5 bench (StackOverflow2013, 50.78 GiB of files from a 14.8 GB
compressed `.bak`), the default 60 GB pool failed with "needs 51.03 GiB and
40.76 GiB is available", and the bench needed an 80 GB pool. The failure also
comes late: the restore-space check runs only after the backup is copied and
hashed, because only the engine reads the file list. A user with a 50 GB
database and default settings waits for a 15 GB copy and then gets exit 1.

**Behavior sketch.**
- Stage the backup outside the pool: copy it into the engine container's own
  filesystem (for example `/var/opt/mssql/staging/`), restore from there, and
  delete it in the same cleanup that removes the build folder today. The pool
  then needs room only for the restored files. A backup the user keeps in
  `<pool>/import/` is used in place, as now.
- The backup-space check moves to the engine's filesystem instead of the pool.
- The error for too little pool space names the size the image needs and the
  `poolSize` that would fit it, so the user can tear down and re-init (pool
  resizing is a later change).
- `docs/images.md` and the README say how much pool an image takes: about the
  sum of its data files, which is often several times the compressed `.bak`.

**Needs first.** 0.1 archived.

**Verify before proposing.**
- Where the engine container's writable layer lives on Linux and on Docker
  Desktop, and whether it has the room: on Docker Desktop it is the VM disk,
  on Linux the Docker root, which may be a small root partition. If it may
  be too small, keep staging in the pool as the fallback and say so.
- That a killed build cannot leave the staged copy behind for good: a staged
  file in the container layer survives until the container is recreated, so
  `status` or the next build must clean it.
- Re-run the 9.5 bench with the default 60 GB pool.

---

## Follow-up draft `add-mcp-reset` (unscheduled)

**Why.** An agent that wants a clean database has to remove its branch and
create a new one, which gives it a new name and connection string. A reset
would keep both. It was cut from the first version because replacing a database
under a login that stays valid raised most of the review findings.

**Behavior sketch.**
- A `reset_branch` tool that takes the handle. `branch reset` in the CLI stops
  refusing agent branches.
- The agent's connection string works again after a reset.

**Needs first.** `add-mcp-server` archived.

**Problems to solve.**
- The login must not get into the new database before its access is complete,
  and must not stay locked out when the reset fails or is killed.
- A failed retry must not open a half-configured database. It has to restore
  the state and access mode it found.
- After a lost SQL session another reset may have run. The login's SID does not
  show that, so a reset needs its own attempt ID before it restores anything.
- An image that cannot be used should be refused before the old database is
  dropped. That includes the check for added logins, which has to run before
  the new files are attached.
- A `cp` of a killed reset can still write into the files of the next one.
- A management record must not be added for a login that already exists.
- The setup can refuse a new image version after the old database is gone.

**Verify before proposing.** Whether a new branch under the same name and login
is simpler than replacing the database, and how often agents need this at all.
---

## Follow-up from stage-backups-outside-pool: the next build does not remove a dead build's folder

**Why.** A build whose client was killed leaves `/pool/build/<id>/` behind, with
partly restored files and sometimes a copy of the backup. `status` lists it as
`build_folder`, but only builds with a leftover login get their folder removed by
the next `image build`. For other builds the user has to remove it by hand.

**Behavior sketch.** At its start, `image build` takes the build lock of each folder
in `/pool/build/`. If it gets the lock, it drops the leftover database and deletes the
folder. It skips its own id, running builds, BACPAC builds (they have their own
cleanup) and a folder whose credential record is still needed. A failure is a warning.

**Needs first.** `stage-backups-outside-pool` archived (2026-12-25).

**Verify before proposing.** What SQL Server does with a database that was still
restoring when the client died, and that dropping it is safe at that point.

## Follow-up from add-branch-snapshots: a build on a full pool can leave its database

**Why.** On a full thin pool an engine error can close the connection that ran
the failed statement (operating system error 31, measured with `branch
snapshot`). `branch snapshot` then drops its temporary database over a new
connection and reports `pool_full`. `image build` and `image import` still clean
up over the lost connection, so they could leave `sqlbranch_build_<id>` and its
folder behind, and report `operation_failed`.

**Behavior sketch.** Use the new connection and the free-space check for every
source of an image.

**Needs first.** `add-branch-snapshots` archived.

**Verify before proposing.** Whether a restore on a full pool can fail this way;
none has been seen.

## Follow-up from add-branch-snapshots: a cancel can delay the end of the pause

**Why.** On a cancel, BranchPause can release the pause lock on the main
connection while the second source check is still reading on it. The overlap
can delay the resumption of writes by about 10 seconds.

**Behavior sketch.** Let the release run without waiting behind the second
read or sharing the connection with it.

**Needs first.** `add-branch-snapshots` archived.

**Verify before proposing.** Cancel during the second check and measure the
time until a waiting write resumes.

## Follow-up from add-branch-snapshots: sync image data before publication

**Why.** Image data files written in copy mode or by image import are not
synced to disk before publication. Host power loss just after success could
leave a published image with incomplete files.

**Behavior sketch.** Sync the data files before publishing the image. Treat a
failed sync as a build or import failure.

**Needs first.** `add-branch-snapshots` archived.

**Verify before proposing.** Check the required sync ordering for data files
and publication on each pool backend.
