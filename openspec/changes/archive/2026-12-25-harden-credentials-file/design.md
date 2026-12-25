# Design

## Context

Three facts cause the problem:

1. SQL Server runs as Linux user 10001 and writes every backup as that user.
2. `credentials.json` belongs to user 10001, so SQL Server can overwrite it.
3. Its folder, `/pool/engine`, is mounted twice in the engine container: there and as SQL Server's home, `/var/opt/mssql`.

Changing only the file's owner is not enough. Whoever may write a folder may also delete and replace the files in it, unless the folder has the *sticky bit*. In a sticky folder only the owner of a file, the owner of the folder, or root can delete or rename that file.

Sources for these rules are in the [facts note](../../../docs/research/2026-12-24-credentials-file-facts.md).

## Goals / Non-Goals

**Goal:** SQL that runs in the engine cannot overwrite, delete, rename or replace the password file.

**Not goals:** protecting other pool files, limiting disk use, or defending against someone who controls Docker or the host.

## Decisions

### D1. File layout

| Path | Owner | Mode | Why |
|---|---|---|---|
| `/pool` | root : engine group | 1775 | SQL Server's user can still create folders here (`images`, `build`, `import`, `.probe`), but cannot rename or delete `/pool/engine` |
| `/pool/engine` (also `/var/opt/mssql`) | root : engine group | 1775 | SQL Server can still create its own files here, but cannot rename or delete the password file |
| `credentials.json` | root : root | 0600 | Only root reads or writes it |
| `credentials.json.new` | root : root | 0600 | Exists only while a new password file is being written |
| Everything else | 10001 | as today | SQL Server and the ordinary pool commands need it |

The engine group is what `id -g mssql` prints in the engine image, or 10001 if that fails. It is read, not assumed: it was 10001 on the image measured on 2026-11-20, while Microsoft's documentation describes containers that run in group 0.

Both mounts show the same folder and file on disk, so one change covers both paths.

The engine mounts the sub-folder of a volume pool with `volume-nocopy`. Without it Docker, on the first mount of an empty folder, replaces mode 1775 with the 770 of the image's `/var/opt/mssql`, and the sticky bit is gone (measured 2026-12-25).

*Alternatives:*
- `/pool/engine` as root 0755, with SQL Server's folders created in advance. Rejected: it needs a complete list of what every SQL Server version creates there.
- `/pool` with group 0. Rejected: user 10001 is not in group 0 on the measured image, so it could not create anything in the pool.
- Move the password file to its own folder. Rejected: 0.2.2 looks for it at the current path.

### D2. One repair script, `Harden`

One fixed script, run as root. It changes owners and modes only and never copies the file. Steps, in this order:

1. Stop with an error if `/pool/engine` or `credentials.json` is a symbolic link or not a normal folder or file. Root must not follow a link.
2. For `/pool`, then `/pool/engine`: set mode 1775, then the owner.
3. If `credentials.json` exists: set owner 0:0, then mode 0600.

It does not touch `credentials.json.new`, because a running upgrade may own it.

Mode comes before owner in step 2 so that SQL Server never loses write access, not even for a moment.

| What happens | Result |
|---|---|
| It is killed between two steps | The engine and all readers still work. The next run finishes the job |
| It runs twice, or two run at once | Same end state |
| An upgrade renames a new password file into place meanwhile | Both the old and the new file are complete, and the new one already belongs to root |
| The storage refuses the change | The script reports "refused" and exits 0. D4 turns that into a warning |
| A link is in the way | `init` or the build fails and names the path. `pool upgrade` fails too, with exit 1 and `operation_failed`, before its first write |

*What this gives up:* a `BACKUP` that already has the file open when the repair runs can finish writing to it. New attempts fail.

*Alternative:* copy the file into a new one under a lock. That would close the open-handle case, but a copy can overwrite a newer file written by an upgrade, so it needs a lock across containers, and it needs free disk space. Not worth it.

### D3. When the repair runs

| Moment | How | Then |
|---|---|---|
| First `init` | In the work container that creates `/pool/engine`, before the engine starts | Check (D4) after the password file is written |
| Repeat `init` | Root `docker exec`, after the engine is up and accepts the stored password | Check (D4) |
| `image build` with scripts or post-scripts | Root `docker exec`, after the image lock and the re-read of the format, before the first script | Check (D4) |
| `image build --from-bacpac` | Same, before SqlPackage runs. The package's objects are created as the database owner | Check (D4) |
| `pool upgrade` that has work to do | Root `docker exec`, under the upgrade lock, before the first write | No check. It prints the D4 warning when the repair reports "refused" |

A backup build without scripts runs no repository SQL, so it does nothing extra. A script or BACPAC build pays two extra `docker exec` calls. `branch create`, `branch reset` and the test fixtures pay nothing.

The repair in the build is needed even after `init`: `init` from 0.2.2 gives the whole pool back to user 10001 when the engine container is missing.

*Alternative:* repair only in `init`. Rejected: existing pools would stay exposed until someone happens to run it.

`DirectoryPool` stops using `chown -R 10001:0 /pool`. It uses `find` and skips `/pool`, `/pool/engine` and `/pool/engine/credentials.json*`, so the password file never goes back to user 10001. The pool marker keeps its owner. Storage that refuses to give files to user 10001 at all still makes a first `init` fail, as today, because SQL Server could not run there.

### D4. Check and warning

After the repair, one `docker exec` runs **as SQL Server's user**. It compares owner and mode of the three paths with D1 and tries to open the password file for appending. It writes nothing. Any answer other than "protected", including a failed check, means a warning on standard error:

```text
warning: SQL Server can still write to the engine password file in <pool>, so a build script could destroy it and make the pool unusable. This usually means that the pool is a folder shared from macOS or Windows. Run only scripts you trust, or use a managed pool (poolBackend: loop-xfs).
```

- The command goes on, and the exit code and JSON do not change.
- A build prints it before the first script runs, through the callback it already uses for progress lines.
- **It cannot trigger the fallback to copy mode.** The fallback catches errors thrown while the managed pool is created. The check runs later, after the engine is up, and it throws nothing.

*Alternative:* fail. Rejected by the maintainer (2026-12-24): a plain pool on a Docker Desktop folder works today and must keep working.

*Not verified:* what Docker Desktop does with owners on a shared macOS folder. Our own runs only show that it accepts a `chown` that Linux refuses. Task 5.2 records whether the warning appears there. Either answer is fine for this design.

### D5. Writing the file

First `init` and `pool upgrade` use the same script: write `credentials.json.new`, set owner 0:0 and mode 0600, flush, rename. Two changes to today's code:

- The first write goes through the temporary file too. Today it writes in place.
- The script deletes an old `credentials.json.new` and then creates it with `set -C`, which fails if the file exists. SQL Server's user can create a file of that name, and root must not write into it.

If `init` fails, its cleanup also deletes `credentials.json.new`.

### D6. Who reads and writes the file

| Code | Runs as today | Change |
|---|---|---|
| First read of `init`, `engine start`, `status`, branch, build, import, export, remove, upgrade (`ReadFileAsync`, work container) | root | None |
| Re-read after a lock (`ReadThroughEngineAsync`, `docker exec`) | 10001 | Run the exec as root. If it fails, use a work container, as today |
| `image list` (`grep` in the listing script) | 10001 | Remove the `grep`. When the caller has no parsed file, call `ReadThroughEngineAsync` |
| Upgrade cleanup (`CleanupScript`) | 10001 | Drop `credentials.json.new` from its list (see below) |
| `status` looks for `credentials.json.new` | 10001 | None. It tests that the file exists, which needs no access to its content |
| First write (`WriteAsync`) and upgrade write (`RewriteScript`) | root | New owner (D5) |
| `DirectoryPool` | root | Skips the file (D3) |
| Cleanup after a failed `init` | root | Also deletes `credentials.json.new` |
| `teardown` | root | None |

**Root exec.** `IContainerRuntime` gets an exec that runs as user 0. Only two fixed scripts use it: the read and `Harden`. It checks the SqlBranch label first, like every exec.

**Cost.** Each command's first read already starts one work container, and that stays. The re-read stays one `docker inspect` plus one `docker exec`. Without the root exec, every re-read would start a container.

**Cleanup.** After a kill, `credentials.json.new` belongs to root. The cleanup runs as user 10001 and stops at the first error, so every rerun would fail there. It does not need the file: a rerun always ends with a write, and that write deletes the leftover as root.

**`image list`.** Without the change, the `grep` could no longer read the file and every pool would count as format 1. That matters for a pool with no images: a format newer than this release would go unnoticed. A damaged file on a pool with no format-2 content must still list as format 1 and exit 0, as today.

### D7. Older clients

| Client | Format-1 pool | Format-2 pool |
|---|---|---|
| 0.2.2, normal commands | Expected to work: it reads the password as root and creates its folders through the group right on `/pool` | Refused, as today |
| 0.2.2 `init`, engine container exists | Expected to work, changes no owner | Refused, as today |
| 0.2.2 `init`, engine container missing | Works, but gives the pool back to user 10001. The next 0.3 `init` or scripted build repairs it | Same change of owner, and only then refused |
| 0.2.2 scripted build | Runs without a repair. The file is safe if 0.3 repaired the pool and no old `init` undid it | Refused, as today |

"Expected" comes from reading the v0.2.2 source. Task 1.1 runs the released tool.

No new pool format: it would lock out 0.2.2, and it could not stop an old `init` anyway, because that changes the owners before it reads the format.

### D8. A 0.2.x backport stays possible

`Harden`, the check and the `find` in `DirectoryPool` depend only on running a script in a container, so they are written without format-2 types. A backport also needs the `volume-nocopy` option of D1, or a first `init` of a volume pool ends without the sticky bit. The upgrade, `image list` and re-read parts exist only in 0.3 and would be left out.

## What a build script can still do

The user guide says this too. A script can still:

- overwrite files that SQL Server's user may write, such as branch records and files under `/pool/engine/secrets`;
- create new files in the pool, including `mssql.conf` or `credentials.json.new` in the engine folder. A stray `credentials.json.new` makes `status` report an upgrade leftover until someone deletes it;
- fill the disk.

Any of these can stop the engine or damage a branch. None of them destroys the password. So: run only scripts you trust.

## Risks / Trade-offs

- **SQL Server may not start with a home folder it does not own.** Not measured yet. Task group 1 tests it before any code is written. If it fails, work stops and the design is revised. There is no fallback to the old owner.
- **Kernel setting `fs.protected_regular=2`.** In a sticky, group-writable folder it can refuse to open an existing file of another user with "create" intent, even for root. The writer always deletes the old temporary file first, so it does not depend on this. Task 1.1 records the host's value.
- **A plain pool folder that everyone could write (0777) becomes 1775.** Someone who creates `<pool>/import` by hand on Linux may need `sudo`. The guide says so.
