# Branches: create, snapshot, list, conn, reset, remove and prune

A branch is a writable database attached to the engine. Its files are clones of
an image's files, so changes in a branch never reach the image or another
branch. Every command takes `--format json` and the global options in
`docs/cli-output.md`.

Branches are for development and test use only. Never use SqlBranch for
production data.

## The commands

The commands below are run as written by an integration test, on a pool with no
images, after `sqlbranch init`. `shop.bak` is a full backup of a database named
`Shop`; the test makes it and puts it in the working folder. The comment after
each line is the exit code the test expects.

```sh
sqlbranch image build shop --from-bak shop.bak          # exit 0
sqlbranch branch create run17 --from shop --ephemeral --ttl 30m --label run=17    # exit 0
sqlbranch branch list --label run=17 --format json      # exit 0
# After the 30-minute time limit:
sqlbranch status --format json                          # exit 0
sqlbranch branch prune --format json                    # exit 0
sqlbranch branch create pr-142 --from shop              # exit 0
sqlbranch branch create pr-142 --from shop              # exit 1
sqlbranch branch create nope --from missing             # exit 1
sqlbranch branch create master --from shop              # exit 2
sqlbranch branch create bench1 --from shop --copy       # exit 0
sqlbranch branch list                                   # exit 0
sqlbranch branch conn pr-142                            # exit 0
sqlbranch branch conn pr-142 --quiet                    # exit 0
sqlbranch branch conn nope                              # exit 1
sqlbranch branch reset pr-142                           # exit 0
sqlbranch branch snapshot pr-142 --as pr-seeded         # exit 0
sqlbranch branch create pr-143 --from pr-seeded         # exit 0
sqlbranch branch snapshot pr-142 --as pr-seeded         # exit 1
sqlbranch branch rm pr-143                              # exit 0
sqlbranch image rm pr-seeded                            # exit 0
sqlbranch branch reset nope                             # exit 1
sqlbranch branch rm ../images/shop                      # exit 2
sqlbranch branch rm bench1                              # exit 0
sqlbranch branch rm bench1                              # exit 1
sqlbranch image rm shop                                 # exit 1
sqlbranch image rm shop --force                         # exit 0
sqlbranch branch list                                   # exit 0
sqlbranch branch reset pr-142                           # exit 1
sqlbranch branch rm pr-142                              # exit 0
sqlbranch status                                        # exit 0
```

The second create of `pr-142` fails because the name is taken (`branch_exists`), and so
does the create from an image that does not exist (`image_not_found`). `master`
is a reserved name, so it exits 2. `branch conn` is the only command that
prints the engine password. `image rm shop` fails while branches use the image
(`image_in_use`); after `--force` the list marks `pr-142` as having a removed
image, and its reset fails because there is nothing to clone (`branch reset`
exits 1 and the branch is unchanged). `branch snapshot` saves the state of
`pr-142` as the image `pr-seeded`, and `pr-143` starts from it; the second
snapshot fails because that image name is taken (`image_exists`).

The benchmark setup, also run as written:

```sh
sqlbranch image build shop-full --from-bak shop.bak --keep-recovery-model   # exit 0
sqlbranch branch create bench1 --from shop-full --copy                      # exit 0
sqlbranch branch reset bench1                                               # exit 0
sqlbranch branch list                                                       # exit 0
sqlbranch branch rm bench1                                                  # exit 0
sqlbranch image rm shop-full                                                # exit 0
```

## branch create

```
sqlbranch branch create <name> [--from <image>] [--copy] [--ephemeral [--ttl <duration>]] [--label key=value]...
```

`--from <image>` names the image to clone. Without it, the `defaultImage`
setting (`.sqlbranch.yml` or `SQLBRANCH_DEFAULT_IMAGE`, see
`docs/configuration.md`) is used; with neither, the command exits 2 and says
to pass `--from`. `--from` wins over `defaultImage`.

`--copy` makes full copies of the image's files even when the pool can share
blocks, and reports the clone mode `copy`. It is for benchmarks: see "Benchmark
setup" below. A copy branch needs the image's total size free in the pool, so
the create checks it first and exits 1 `pool_full` before it makes any file,
whatever the pool's clone mode is. The same check runs when the pool is in
`copy` mode without `--copy`.

`requireThin` (see `docs/configuration.md`) turns a create on a `copy`-mode
pool into exit 3 `thin_required` before any file is made. A `--copy` branch is
exempt, in both clone modes, because you asked for a full copy.

`<name>` is the branch name and its database name. It follows the naming rules
of `docs/images.md` and may not be `master`, `model`, `msdb` or `tempdb`, and
may not start with `sqlbranch_`. A bad name exits 2 before the pool is looked
for, so it exits 2 even before `sqlbranch init`.

The command, in order:

1. Takes the lock `sqlbranch:branch:<name>` in the engine, so two creates of one
   name cannot both go on. The loser exits 1 `branch_exists`.
2. Holds `sqlbranch:image:<image>` in shared mode. Creates from one image run
   together; `image rm` and `image build` of that image take the lock
   exclusively and wait (they exit 1) while a create is running.
3. Checks that the image exists (exit 1 `image_not_found`) and that the name is
   free: no branch of that name, no database of that name on the engine (a
   user's database is never used or changed), and no folder of that name in the
   pool. Each exits 1 `branch_exists`.
4. Probes the clone mode of the pool.
5. Creates `/pool/branches/<name>/` and clones each image file into
   `/pool/branches/<name>/data/`: `cp --reflink=always` when the mode is `thin`,
   plain `cp` when it is `copy`. The files are made read-write for the engine
   (mode 640). `/pool/branches` is created for the engine's user when the pool
   has none, as a copy-mode pool does not.
6. Writes `branch.json` and attaches the database with `CREATE DATABASE ...
   FOR ATTACH`.

Use `--ephemeral` to make a branch eligible for pruning after one hour.
Override the time limit with `--ttl` and a positive whole number followed by
`m`, `h` or `d`, up to 365 days. Reset preserves the original expiry and labels.

Any branch can have labels. Repeat `--label key=value` to set several. If a key
appears twice, create stores its last value. Keys start with a lowercase ASCII
letter or digit and may contain up to 63 lowercase ASCII letters, digits, dots,
hyphens or underscores. Values can be empty and allow up to 256 characters
without control characters. The `sqlbranch.` key prefix is reserved for the tool.

### Output

Text output shows the clone mode, the server, the database and the user, and
says to run `sqlbranch branch conn <name>` for the connection string. The
password is never in the output. In JSON:

```json
{
  "branch": {
    "name": "pr-142",
    "image": "shop",
    "cloneMode": "thin",
    "server": "127.0.0.1,14330",
    "database": "pr-142",
    "user": "sa",
    "ephemeral": false,
    "expiresAt": null,
    "labels": {}
  }
}
```

`server` is the data source to put in a connection string. The password is the
engine's `sa` password, which `sqlbranch` stores in the pool's credentials file.

### branch.json

`/pool/branches/<name>/branch.json` is written by the create.

| Field | Meaning |
|---|---|
| `image` | The image the files were cloned from. `image list` and `image rm` count branches by it |
| `cloneMode` | `thin` or `copy`; a later reset recreates the branch the same way |
| `explicitCopy` | `true` only when the branch was created with `--copy`; left out otherwise (and in records written before the field existed). Only such a branch is exempt from `requireThin` at reset |
| `imageVersion`, `baseKnown` | Format-2 pools only (see "The branch base on a format-2 pool"). Absent in records written on a format-1 pool; `imageVersion` is null with `baseKnown` true for a base removed before the upgrade |
| `createdAt` | When the branch was created, UTC |
| `labels` | Key/value pairs set at creation, or an empty object |
| `ephemeral` | True for a short-lived branch. Defaults to false for older records |
| `expiresAt` | UTC expiry for a short-lived branch. Null for ordinary branches |

### A failed create

A create that fails after it made the folder or started the attach drops a
database it attached (only one whose files are in the branch's own folder) and
deletes the branch folder, then exits 1. If the cleanup itself fails, the error
says what is left, and `sqlbranch status` lists it. A folder that was already
in the pool when the create started is never deleted by it.

A client that is killed in the middle leaves the folder. `branch.json` is
written before the attach, so a branch that never got its database has a record
and no database, and `sqlbranch status` reports it as a folder with no database.

## branch snapshot

```
sqlbranch branch snapshot <branch> --as <image>
```

Seals the data the branch has now as a new image. The branch stays online with
its data, and later changes in it do not change the image. To branch from a
branch, take a snapshot and create from it:

```
sqlbranch branch snapshot dev1 --as dev1-seeded
sqlbranch branch create dev2 --from dev1-seeded
```

The image is like any other: it can be listed, exported, imported and removed,
and it does not depend on the branch or on the image the branch came from. A
snapshot never replaces an image; a name that is taken exits 1 `image_exists`.
It needs SQL Server 2022 or later. What the image holds is in
[images.md](images.md#images-from-a-branch).

### Writes wait, reads go on

The command pauses the branch's writes while its files are cloned. Connections
stay open and no transaction is rolled back. A write waits until the pause is
over, and a client fails if it waits longer than its own command timeout. A
read goes on, unless it has to write (also to create or update statistics) or
needs a row that a waiting write has locked.

The snapshot holds every transaction whose commit was durable before the pause,
and nothing of a transaction that was open. It can miss commits made with
delayed durability shortly before the pause.

On a thin pool the clone takes a moment and the copy limit is 30 seconds.
**In copy mode the files are copied in full and writes wait for all of it.**
The command says so on standard error before the pause:

```
Copying 10 GiB. Writes to branch dev1 wait until the copy ends. The copy limit is 1024 s. Clients with a shorter command timeout (often 30 s) can fail.
```

In copy mode the copy limit is the size of the files at 10 MiB/s, at least
60 seconds. In either mode the pause can outlast the copy limit (see
[engine.md](engine.md#the-pause-of-a-snapshot)). At the limit the copy is
discarded and writes go on. If a full copy hits the limit, use a thin pool.
A full copy also needs the size of the files free in the pool, and every
snapshot needs 128 MiB.
`requireThin` does not apply to a snapshot.

### Output

```
Image base1 is a snapshot of branch dev1.
Data added to the branch, masked or not, is now in the image, and no post-build scripts ran.
Source database: dev1
Files: 2, 8.49 MiB
Recovery model: SIMPLE
Clone mode: thin
```

With `--format json` the result has the `image` object of `image build`, with
`sourceType` "branch" and the branch name as `sourceDatabase`, and `branch`
with the name of the source. `--quiet` prints the image name.

```json
{
  "schemaVersion": 1,
  "command": "branch snapshot",
  "image": { "name": "base1", "sourceDatabase": "dev1", "sourceType": "branch", "cloneMode": "thin", "version": null },
  "branch": { "name": "dev1" }
}
```

The example leaves out the other fields of `image`, and the fields every
command has.

### What is refused

Nothing is paused for any of these:

| Case | Error code |
|---|---|
| The source is not a branch SqlBranch created | `branch_not_found` |
| The branch is broken, not ONLINE, read-only or not in MULTI_USER mode | `operation_failed` |
| Another command is creating, resetting, removing or snapshotting the branch | `operation_failed` |
| The engine is older than SQL Server 2022 | `unsupported_feature` |
| A database encryption key (TDE), also one left after TDE was turned off | `unsupported_feature` |
| A FILESTREAM or memory-optimized filegroup | `unsupported_feature` |
| A database file that is not in the branch's own data folder | `unsupported_feature` |
| An enabled server trigger on `ALTER DATABASE`, or a server event notification for it with its queue in the branch | `unsupported_feature` |
| The image name is taken, or that image is being built or imported | `image_exists` |
| The pool has no room | `pool_full` |

A pause of the branch that another session holds, or a backup of it that is
running, exits 1 `operation_failed` too, and is left alone. So does a branch
whose files change while the snapshot starts; run the command again.

Do not snapshot a branch while a file move (`ALTER DATABASE ... MODIFY FILE`
with a new `FILENAME`) is pending, because the paths SQL Server lists then
differ from the files still in use.

Change data capture and full-text indexes in a snapshot are not tested.

### When a snapshot is cut off

A failed or cancelled (Ctrl+C) snapshot leaves writes going on, and removes what
it made. A killed client, `engine stop` and a killed engine need no repair of
the branch either (after `engine start` in the last two cases). What the command
had made stays: `sqlbranch status` lists a folder `/pool/build/<id>` as
`build_folder`, and sometimes a database `sqlbranch_build_<id>` as
`build_database`. Wait until `status` lists them as mismatches. A killed
client's copy can still be running at that point. It ends on its own at the
copy limit. Check in the engine container that no `timeout` or `cp` process
still names `/pool/build/<id>/` as its destination:

```
docker exec sqlbranch-engine ps -ww -eo pid,args
```

If the temporary database exists, detach it through the engine connection.
`DROP DATABASE` deletes every file the database names, which could include
live files of the source branch.

```sql
EXEC sys.sp_detach_db @dbname = N'sqlbranch_build_<id>', @skipchecks = 'true';
```

Once the copy has ended and the temporary database is detached or absent,
delete the build folder:

```
docker exec sqlbranch-engine rm -rf /pool/build/<id>
```

While the client of a snapshot is stopped (not killed), `branch reset` and
`branch rm` of the branch exit 1 until it goes on or ends. The engine ends the
pause by itself in that time.

**A blocked pause** is possible in one case: a server trigger or event
notification that appears between the check and the pause, while the client is
also stopped, killed or cut off. Writes then stay blocked, and disabling the
trigger does not free them. There are two ways out: `sqlbranch engine stop` and
`sqlbranch engine start`, or `KILL` of the session that
`sys.dm_server_suspend_status` names, after checking that it is a stuck
SqlBranch snapshot and not a backup. The statements are in
[engine.md](engine.md#the-pause-of-a-snapshot).

## branch list

```
sqlbranch branch list [--label key=value]...
```

Branches are ordered by name. Each `--label` filter requires an exact key and
value match. Multiple filters must all match. Filters accept reserved keys such
as `sqlbranch.owner`. With no matches the command succeeds with an empty list.
Example text output:

```
NAME    IMAGE           CLONE MODE  CREATED               STATE   OWN DATA  EPHEMERAL  EXPIRES AT  EXPIRED  LABELS
bench1  shop-full       copy        2026-11-17 09:12 UTC  online  1.1 GiB   no         -           no
pr-142  shop (removed)  thin        2026-11-17 09:10 UTC  online  3.4 MiB   no         -           no      run=17
```

In JSON, `branches` is an array of objects with `name`, `image`,
`imageRemoved`, `outdated`, `cloneMode`, `createdAt` (UTC), `state`, `ownBytes`, `ephemeral`, `expiresAt`, `expired` and `labels`. An empty
pool gives an empty array and exit 0.

The state comes from the engine and the pool:

| State | Meaning |
|---|---|
| `online` | The branch's database is attached from its folder and the engine reports it ONLINE. |
| `offline` | The same database, reported OFFLINE. |
| `broken` | The folder has a `branch.json` but no database (a create that was killed, a reset whose attach failed, a database dropped by hand), or the record says it is broken or cannot be read, or the engine reports a state other than ONLINE or OFFLINE. `branch reset` repairs it when its image exists; `branch rm` removes it. |

A branch that is in the middle of a `branch create` or `branch reset` shows as `broken` in `branch list` until the command finishes: its folder and record exist before its database is attached. `branch rm` and `branch reset` also work on a branch whose database is `offline` or otherwise not online. `branch conn` still prints the string for such a branch and warns on standard error.

An image that was removed with `image rm --force` is shown as `shop (removed)`
(`imageRemoved` is `true`). The branch keeps working, and cannot be reset.

**Own data** is the space the branch's own changed data uses. For a `copy`
branch it is everything the branch allocated, because a full copy owns all of
its files. For a `thin` branch it is the length of the file extents that no
other file shares, which is what the branch wrote since it was created (plus
anything the image no longer shares after `image rm --force`). It counts
allocated space, including the space the database file grew into
(autogrowth), not only the pages the database wrote, so a branch can show
more than its tables hold. It is a way to see which branches have drifted far
from their image, not an accounting of rows. A size that cannot be read is
shown as `-` (null in JSON) with a warning.

## branch prune

Once a short-lived branch passes its expiry time, it remains usable. An online
branch still shows `state: online` and now shows `expired: true`. Run
`sqlbranch branch prune` to remove expired branches, including broken ones.
Prune closes active connections and rolls back their transactions as part of
removal. It skips branches locked by another branch operation. Ordinary
branches and short-lived branches within their time limit stay in the pool.

Prune reports what it removed and skipped. If a removal fails, it continues
with the other branches and exits 1 with the paths and errors. Running prune
with nothing expired succeeds.

## branch conn

```
sqlbranch branch conn <name> [--quiet]
```

Prints a connection string for Microsoft.Data.SqlClient that works from the
machine running the CLI, for example:

```
Data Source=127.0.0.1,14330;Initial Catalog=pr-142;User ID=sa;Password=...;Trust Server Certificate=True
```

**This is the only command whose output contains the engine password.** Create,
list, reset, status and every error leave it out (errors show `***`). Do not
paste the output into a log or a chat. With `--quiet` (or `-q`) the text output
is the string alone, one line, for use in a script:
`export DB="$(sqlbranch branch conn pr-142 --quiet)"`. In JSON the string is
`connectionString`, next to a `branch` object with `name`, `server`,
`database` and `user`.

A name that is not a branch exits 1 `branch_not_found`; a bad name exits 2.

## branch reset

```
sqlbranch branch reset <name> [--latest]
```

`--latest` moves the branch to the current image version and discards its
local edits. It requires a finished format-2 pool. On a format-1 pool,
`sqlbranch pool upgrade --yes` enables it. SqlBranch 0.2.x tools cannot
use the upgraded pool.

Closes the connections to the branch and returns it to the exact state of its
image. The name and the connection string stay the same, so a client only has
to reconnect. The order is chosen so that a failure before the drop changes
nothing:

1. Takes the branch's lock and checks that `branch.json` exists (a database
   that is not a branch is never touched; exit 1 `branch_not_found`).
2. Checks that the image named in `branch.json` still exists. If not, exit 1
   says the image no longer exists and the branch is unchanged.
3. Checks `requireThin` (a `thin` branch on a `copy` pool, exit 3) and, when the
   new files will be full copies, that the pool has room for them: during the
   reset the branch holds two copies, so a `copy` branch needs the image's size
   free (exit 1 `pool_full`, branch unchanged).
4. Clones the image into `/pool/branches/<name>/next/`.
5. Puts the database in single-user mode with rollback and drops it, which
   deletes its files. A database that is not online (offline, recovery pending,
   suspect) cannot be altered, so it is dropped directly.
6. Writes `"state": "broken"` into `branch.json`, moves `next/` into place and
   attaches the database. On success the state is cleared.

A branch made with `--copy` stays a full copy after a reset, in either clone
mode, and the mode is shown in the output and by `branch list`. A branch that is
a copy only because its pool is in `copy` mode is not exempt from `requireThin`
at reset.

If the attach in step 6 fails, the old database is already gone. The command
exits 1, keeps the branch's record, and `branch list` shows the branch as
`broken`. Run `sqlbranch branch reset <name>` again: it retries from the
image. The same retry repairs a branch that a killed reset left without a
database. A branch whose image was removed with `image rm --force` cannot be
repaired by a plain reset; on a format-2 pool use `--latest` once the name has a
current version again, or remove the branch and create a new one.

### Reset to the latest version

On a format-2 pool `sqlbranch branch reset <name> --latest` returns the branch
to the image's current version and records that version as its new base. It
runs the same steps as above against the current version, which it reads once
under the image's shared catalog lock and keeps until the record is written, so
a publication or prune cannot change the target meanwhile. The name, connection
details, explicit copy policy, labels and expiry stay as they were. A copy
branch checks the free space for the size of the target version.

`--latest` also works when the old base was removed or is unknown, as long as
the name has a current version. With no current version (for example after
`image rm --force` and a failed import) it exits 1 `image_not_found` before it
closes any connection, and the branch stays online with its data.

The record keeps the old base until the new files are attached and the record
is written. If the attach fails, the branch is `broken` on its old base and
the old version stays retained. Retry with `sqlbranch branch reset <name>` to
restore that old base, or with `--latest` to restore the version that is
current at the time of the retry.

## The behind marker

On a format-2 pool `branch list` shows `(behind)` after the image of a branch whose base is a retained version that is not
the current one, and `outdated` is true in JSON. `outdated` is false for a branch on the current version, and null when the
base was removed, is unknown or was not recorded yet, and on a format-1 pool. It is independent of `imageRemoved`.

Before the refresh, `dev1` uses the first version:

```
NAME  IMAGE                      CLONE MODE  ...
dev1  shop@20261201T020000000Z   thin        ...
```

After `image build shop --replace` published `shop@20261202T020000000Z`, `dev1` keeps its base and `dev2` is created from the new one:

```
NAME  IMAGE                             CLONE MODE  ...
dev1  shop@20261201T020000000Z (behind) thin        ...
dev2  shop@20261202T020000000Z          thin        ...
```

A plain `branch reset dev1` keeps the old base; `image list --versions` shows which versions exist and how many branches use each.

## The branch base on a format-2 pool

On a format-2 pool `branch create` records the ID of the image's current version in `branch.json` (`imageVersion`, with
`baseKnown` true), and a successful reset records the version it attached. `branch.json` is written to `branch.json.new` and
renamed. `branch list` shows the recorded ID as `imageVersion`; `imageRemoved` is true when the name's catalog no longer lists
it, also after the name was built again. Format 1 records and shows no version (null).

| Recorded base | `imageVersion` | `imageRemoved` | Reset |
|---|---|---|---|
| a version ID | the ID | true when the catalog does not list it | restores that version |
| none, image removed before the upgrade | null | true | refused |
| unknown | null | false while the name exists | refused |
| no base fields (written by an older client after the upgrade) | null | by name, as in 0.2.2 | binds to the image's first version (see below), or is refused as unknown |

A reset restores the recorded base, so a branch keeps the data it was made from even when the name now holds a newer
version. For a removed or unknown base `branch reset` exits 1 with `image_not_found` before it closes any connection, leaves
the branch as it was, and names both fixes: `sqlbranch branch reset <name> --latest`, and `sqlbranch branch rm <name>` plus
`sqlbranch branch create`. A broken branch that is retried gets the same checks.

A record written by an older client after the upgrade has no base fields. The first command that needs its base binds it to
the image's first version, the catalog entry whose files are at the top of the image folder, when the branch was created at
or after that version's build time. It is never bound to a newer version, so a reset after a refresh restores the data
the branch was made from. If that entry has been pruned or the branch is older than it, the base is unknown and the
refusal above applies.

## branch rm

```
sqlbranch branch rm <name>
```

Puts the database in single-user mode with rollback (open connections are
closed, and their open transactions are rolled back), drops it and deletes the
branch folder. A branch with a `branch.json` and no database, which is what a
killed create leaves, loses its folder too. Names are checked first (a path
such as `../images/shop` exits 2 and touches nothing), then `branch.json` must
exist, so the command never drops a system, build or user-made database. A name
that is not a branch exits 1 `branch_not_found`.

If the database is dropped but the folder cannot be deleted, the command exits
1 and names the folder, and `sqlbranch status` exits 1 and lists it as a
folder with no database. Delete the folder, or run `branch rm` again.

## Benchmark setup

A thin branch shares blocks with its image and pays a one-time cost on the
first write to each shared block. After scattered updates its files can be in
many pieces. That is right for development, tests and CI, where a branch lives
minutes to days and is reset often. It distorts a write-heavy measurement, so
set a benchmark up like this:

1. **Use a copy branch.** `sqlbranch branch create bench1 --from shop-full --copy`
   makes full copies of the image's files, so the branch's files are in a few
   pieces and nothing is shared with the image. It needs the image's size free
   in the pool (and twice that while you reset it). `branch reset bench1`
   returns it to a clean copy between runs and keeps it a copy. On a pool that is
   already in `copy` mode every branch is a full copy.
2. **Keep the engine quiet.** The engine, and so every branch on it, shares one
   container's memory and CPU. Remove other branches, stop anything else that
   queries the engine (`sqlbranch branch list` shows what exists), and run on
   the hardware you want numbers for: x86-64 that resembles production, not an
   emulated engine on a Mac. A container does not have the resource limits of a
   managed service, so for Azure SQL Database trust only relative results.
3. **Match the edition.** Set `engineEdition` to `standard-developer` or
   `enterprise-developer` (SQL Server 2025 and later) to match production;
   plain `developer` has the Enterprise feature set. The edition is fixed when
   the engine is first created (`docs/configuration.md`).
4. **Match the recovery model.** An image is sealed in the SIMPLE recovery
   model by default, which keeps a branch's log small. Build the image with
   `sqlbranch image build shop-full --from-bak shop.bak --keep-recovery-model`
   when production runs in FULL recovery and log behavior matters
   (`docs/images.md`).

The commands of the second block at the top of this page do exactly this.

## DBCC CHECKDB on a branch

`DBCC CHECKDB` works on a branch like on any database. On a pool folder that the
container host serves from the client's file system, which is how a Docker
Desktop directory pool behaves, SQL Server cannot make the sparse snapshot that
CHECKDB reads by default (operating system error 31); run it `WITH TABLOCK`,
which checks the live database under locks. A managed pool has no such limit.
