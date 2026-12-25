# Design

## Context

A branch is an attached database with its files in `/pool/branches/<name>/data`. An image build ends with these steps: checkpoint, detach, new log, move the files into the image, write the manifest, publish. They work on a temporary database in `/pool/build/<id>`.

Measurements and sources: [facts note](../../../docs/research/2026-12-25-branch-snapshot-facts.md).

## Goals / Non-Goals

**Goals:** a consistent copy of a branch in use; no failure may lose data of the source branch or leave it needing repair; no hidden leftovers; reuse the image build.

**Non-Goals:** replacing images, scripts on a snapshot, SQL Server 2019.

## Decisions

### D1. Pause writes, do not close the branch

On the command's engine session:

1. `ALTER DATABASE [b] SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON (MODE = COPY_ONLY)`
2. clone the files with `docker exec`, as `branch create` does
3. check that this session still holds the pause
4. `... = OFF`

Step 3 reads `sys.dm_server_suspend_status` for a row with this branch, `suspend_session_id = @@SPID` and `is_write_io_frozen = 1`. It is needed because any other `sa` session can end the pause, and SqlClient can reconnect without saying so. Without the row the clone may mix two moments, so it is deleted and the command fails.

Step 4 also runs after every failure and cancel, without the cancelled token. If it fails, the session is closed, which ends the pause too (`Pooling = false`).

*Alternatives:*

| Alternative | Why not |
|---|---|
| Detach and attach (the draft) | Ends all connections. A dead client leaves the files without a database |
| OFFLINE and ONLINE | Ends all connections. A dead client leaves the branch offline, so we would need a marker and a repair command. On a full pool the branch may not open again |
| Clone without a pause | Data and log files come from different moments |
| `xfs_freeze` | Needs a privileged container and stops every database in the pool |
| `BACKUP` and `RESTORE` | Works on 2019 and never pauses writes, but always writes two full copies |
| OFFLINE as a fallback for 2019 | A second path with worse failures, for engines that are not the default |

### D2. Attach the clone with its own log

The clone is attached with `CREATE DATABASE ... FOR ATTACH` and all its files, log included. Recovery rolls back what was open at the pause. We do not use `BACKUP` and `RESTORE ... WITH METADATA_ONLY`: it gives the same files, but adds a metadata file and rows in `msdb`. Microsoft documents attaching copied files with their log, but not this exact combination. The facts note has eight clones under load without a finding, and task 1.5 repeats this on both versions.

### D3. A snapshot is an image build with a new source

`ImageBuilder` gets the source `Branch`, with these steps before the existing ones:

`check-name`, `check-branch`, `check-space`, `build-folder`, `clone` (D1), `attach`

The files go to `/pool/build/<id>` and are attached as `sqlbranch_build_<id>`. Cleanup, `status`, Ctrl+C, publication and both pool formats are then those of a build, with no new kind of leftover.

- `check-branch` refuses, before the pause: no `branch.json`; a broken, offline or read-only branch; an engine older than 2022; a FILESTREAM or memory-optimized filegroup; a file that is not directly in the branch's `data` folder. The file list comes from `sys.master_files`, not from the base image, because a user may have added files.
- `check-space` needs 128 MiB on a thin pool (64 MiB for the build's reserve, the rest for recovery and the new log). For a full copy it also needs the size of all files of the branch.
- The recovery model stays as it is in the branch, as with `--keep-recovery-model`. No flag.
- The owner is not changed and no script login is made, as in a build without scripts.
- `requireThin` is ignored, as for builds.

*Alternative:* seal straight from the branch's files. Rejected: the log must be rebuilt, which needs an attached copy.

### D4. `--from-branch` clones directly and keeps the base

The new branch gets the source's clone and its base fields: `image`, `imageVersion`, `baseKnown`. So `image prune` keeps the version, `image rm` lists the branch, and older clients can read the record. `branch reset` goes back to that image, not to the source branch. The command says so in its output. Someone who wants to reset to the copied state takes a snapshot and creates from it.

Labels, time limit and `--copy` policy of the source are not inherited.

*Alternatives:*
- A named image. Rejected: that is `branch snapshot` plus `branch create`, two commands that already show what they leave.
- A hidden image. Rejected: it uses space nobody sees and needs its own removal rules.
- Refuse `reset` for such a branch. Rejected: the base is known and reset can work.

**Older records.** A record without `baseKnown` (format 1, or written by 0.2.x) is bound later by comparing `createdAt` with the image's `builtAt`. The copy is newer than its source, so it could be bound to an image built after the source. The new record therefore gets `baseCreatedAt`: the source's `baseCreatedAt`, else its `createdAt`. All five comparisons (`PoolUpgrader`, `BranchResetter`, two in `ImageCatalog`, `ImagePruner`) use it when present. It is not written when `baseKnown` is set. When 0.2.x resets such a branch it drops the field, which is right: the branch then holds the image of that moment.

### D5. Locks

No new lock names, and nothing waits.

| Command | Takes | Until |
|---|---|---|
| `branch snapshot` | source branch | writes have resumed |
| | target image, build id | the end |
| `branch create --from-branch` | new branch | the end |
| | source branch | the new record is written |

- After the locks, the pool format is read again, as in other commands. An unfinished upgrade refuses.
- `branch reset`, `rm` and a second snapshot of the source fail with `operation_failed` while its lock is held, and `branch prune` skips it. This also holds for `ResetAsync` and dispose in SqlBranch.Testing: dispose logs the branch, and a later prune removes it. On a thin pool the lock is held for a second or two.
- The snapshot releases the source's lock early, because the rest of the build does not read the source.
- For `--from-branch` no image lock is needed. The source's record keeps its base version from being pruned until the new record exists. An `image rm --force` in between leaves both branches with a removed base, as today.
- `pool upgrade` waits for the source's lock. It does not wait for the new branch, whose record is then bound when first needed, as for other new names.

### D6. State after a failure

The files of the source are only read. A committed row of the source cannot be lost by any step.

| Failure | Source branch | Left behind | Who repairs |
|---|---|---|---|
| Client killed during the pause | Writes resume at once | Build folder, or a folder of the new branch without a record | `status` lists it; delete it by hand, as for a killed build or create |
| Client killed later | Not affected | The same, and maybe `sqlbranch_build_<id>` | The same |
| Engine or machine stops | Online after `engine start` | The same | The same |
| Pool full during the clone or later | Writes resume; new writes may fail until there is room, as on any full pool | Nothing | Nobody |
| Pause ended by someone else | Not affected | Nothing | Run the command again |
| Ctrl+C | Writes resume | Nothing | Nobody |
| Client process suspended during the pause | **Writes wait** until it goes on or ends | Nothing | End the client, or run `ALTER DATABASE [b] SET SUSPEND_FOR_SNAPSHOT_BACKUP = OFF` |

A `cp` can run on in the engine after its client was killed. Its result is in a folder that is never published.

*Alternative for the last row:* a time limit in the engine. Rejected for now: the session that holds the pause is the one that would have to end it, and a copy-mode copy has no sensible limit.

### D7. Parent in the manifest

```json
"sourceType": "branch",
"parent": { "branch": "dev1", "image": "shop", "imageVersion": "shop@20261201T020000000Z" }
```

`imageVersion` is null on format 1 and for a base that is not known. `sourceDatabase` is the branch name. Backup, BACPAC and script fields are null or empty, also when the base image has post-scripts: they did not run on this state. The manifest format stays 1.

The parent is information only. Nothing looks it up, so removing or never importing the parent changes nothing. The files are complete on their own; on a thin pool they only share blocks.

*Alternative:* only the parent image's name. Rejected: after a refresh it would not say which data it was.

### D8. Output and exit codes

`branch snapshot` prints the `image` object of `image build` plus `branch.name`. Its text says that the image holds everything in the branch and that no post-scripts ran. In copy mode both commands first print to standard error that writes to the source wait until the copy ends.

| Case | Code | Exit |
|---|---|---|
| Missing `--as`; `--from-branch` with `--from` or `--copy`; source equals new name | `usage_error` | 2 |
| Bad name | `invalid_name` | 2 |
| Not a branch | `branch_not_found` | 1 |
| Image or branch name taken | `image_exists`, `branch_exists` | 1 |
| Older than SQL Server 2022, or a file or filegroup that cannot be sealed | `unsupported_feature` | 1 |
| No room | `pool_full` | 1 |
| Broken, offline, read-only or busy branch, a running backup, a lost pause | `operation_failed` | 1 |

## Risks / Trade-offs

- **Unmasked data.** A branch of a masked image can hold real data that someone loaded, and a snapshot can be exported. The documentation warns about it, also that deleted rows can still be in the files. The tool cannot check it.
- **Long pause in copy mode.** 82 s for 6.5 GiB on a Mac. The notice and the documentation say so.
- **More copy-on-write.** After a clone on a thin pool, the source's next writes to shared blocks need new space, as for any branch.

## Migration Plan

None. Rolling back to an earlier 0.3 build leaves ordinary images and branches.

## Open Questions

None that block the work. The proposal lists what is not verified.
