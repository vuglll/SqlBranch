# Image refresh fact checks, 2026-11-19 (re-checked 2026-11-24 and 2026-11-28; spikes run 2026-11-28)

On 2026-11-19 no network or Docker was available and no external source was
checked. On 2026-11-24 the code facts (now in the pool-format note linked below) were
re-checked against the current repository (version 0.2.2 in `Directory.Build.props`, the squashed
initial release). Docker is available on the maintainer's Linux machine, and
the platform spikes run as the first task group of `add-image-refresh` after
the change is approved. `add-image-refresh` now depends on
`add-pool-format-upgrade` (split out 2026-11-24), archived 2026-11-28.

## Prerequisites (checked 2026-11-24 against docs/roadmap.md)

- F1 `add-cloud-backup-source`: archived 2026-11-19
  (`openspec/changes/archive/2026-11-19-add-cloud-backup-source`).
- F3 `add-image-export-import`: archived 2026-11-19
  (`openspec/changes/archive/2026-11-19-add-image-export-import`).
- F2 `add-bacpac-source`: archived 2026-11-20
  (`openspec/changes/archive/2026-11-20-add-bacpac-source`).
- F4 needs "0.1 archived", met 2026-11-17, and since 2026-11-24
  `add-pool-format-upgrade` archived, met 2026-11-28. F4 has no spike
  gate.
- The follow-up draft `add-bacpac-replacement` in `docs/feature-drafts.md`
  needs "F2 archived and F4 version publication available". F2 is archived, so
  the open prerequisite is F4 itself.

## Platform questions (status after the 2026-11-28 spikes)

| Platform question | Status | Settled by |
|---|---|---|
| What peak space do staged and URL restores, script growth, sealing and retained versions consume on thin XFS and copy pools? Does each out-of-space path preserve the old image? | measured on thin and copy; see Spike 1.1 (outer-disk exhaustion exits `operation_failed`, not `pool_full`) | Spike 1.1, free-byte samples per phase and actual exhaustion results |
| Can an attached branch keep reading and committing during restore, masking and publication, and how much do latency and throughput change? | measured on thin: no lost writes or dropped sessions; commit p95 during restore is about 9 times the baseline (see Spike 1.2) | Spike 1.2, baseline versus refresh with the same workload |
| Does SQL Server queue a new shared application-lock request behind a waiting exclusive one, and does a publisher that polls with `@LockTimeout = 0` ever delay a new create? | verified: a waiting exclusive request queues a new shared request; a `@LockTimeout = 0` poller does not (Spike 1.2) | Spike 1.2, three-session lock test |
| Do same-pool rename, durable writes and engine-session locks yield a single complete catalog after process kill or engine restart on directory and loop-backed pools? Do surviving thin and copied branches retain their rows after unlink? | verified for writer kill plus container restart on directory (copy) and loop-xfs (thin) pools, not for power loss (Spike 1.3) | Spike 1.3, crash-point and branch-integrity matrix (the credentials-file rename moved to task 1.1 of `add-pool-format-upgrade`) |
| Do cron, a scheduled CI job, launchd and Windows Task Scheduler invoke the job under the intended account, working directory and secret environment, propagate failure and keep secrets out of logs and arguments? | launchd verified; cron, scheduled CI and Task Scheduler not verified (Spike 1.4) | Spike 1.4. Cron and scheduled CI run on Linux. launchd and Task Scheduler examples may ship marked "not verified" (maintainer decision, 2026-11-24) |

## Moved on 2026-11-24

The section "What a 0.2.2 client does on a pool upgraded to format 2", and the
credentials-file rename from spike 1.3, moved to
[2026-11-24-pool-format-upgrade-facts.md](2026-11-24-pool-format-upgrade-facts.md)
when `add-pool-format-upgrade` was split out of this change. Only release
0.2.2 was examined there. Its task 1.2 checks that 0.2.2 `image list` ignores
the new fields in `branch.json`, and its task 5.1 records what the released
0.2.2 tool and SqlBranch.Testing 0.2.2 print on an upgraded pool.

## Re-checked 2026-11-28, after F4a was archived

Local code and document review only; no build, Docker run or network check.
Sources: `openspec/changes/archive/2026-11-28-add-pool-format-upgrade/`, the
main specs, `src/SqlBranch.Core`, and the
[open-questions note](2026-11-28-image-refresh-open-questions.md).

- Prerequisite: F4a `add-pool-format-upgrade` is archived
  (`openspec/changes/archive/2026-11-28-add-pool-format-upgrade/`), and
  `docs/roadmap.md` row F4 says F4 can start. Met.
- Settled by F4a and reused, not re-verified here: the credentials-file rename
  under process kill and the release of session application locks of a killed
  client (free 30-102 ms after `kill -9`), both in
  [2026-11-24-pool-format-upgrade-facts.md](2026-11-24-pool-format-upgrade-facts.md)
  task 1.1, with its limits (process kill only, not power loss, and the XFS
  coverage note there); the behavior of released 0.2.0-0.2.2 tools and
  SqlBranch.Testing on an upgraded pool (same note, task 5.1 and the
  2026-11-28 `engine start` run).
- Still open for F4, unchanged: every row of the table above. F4a's results do
  not cover the version-folder move, the catalog rename, prune's unlink,
  lock fairness, branch workload during a refresh, or peak space. The
  "not verified" rows of the 2026-11-24 note that its later runs superseded
  are not carried forward.
- Settled by task 9.2 of `add-image-refresh` (phase 1 of the run below): 0.2.2
  `image list` and `image export` do show an image first built after the
  upgrade, contrary to F4a's proposal.

## Platform spikes, task group 1 (run 2026-11-28)

**Read this first.** Two results need the maintainer:

1. Design question 1: **commit p95 during restore was about 9 times the
   baseline** (20.7 ms against 2.3 ms; six runs gave 15.7 to 23.4 ms), and read
   p95 about 2.3 times (1.4 ms against 0.6 ms). Throughput fell by about a
   quarter (177 against 240 commits per second). Masking itself did not
   disturb the branch (p95 2.4 ms).
2. Prune's exclusive hold with 1,000 branch records was **19.9 s** under
   workload (19.1 s idle) when the records are read the way `ImageCatalog`
   reads them (one `base64` process per record). That is 0.1 s short of the
   "within 10 s of 30 s" line of task 1.2, so D6 was not revised, but there is
   no margin. The cost is the per-record process under x86-64 emulation on this
   Mac; reading all records with one `tail` or one `tar` process took 0.08 to
   0.17 s. Do not pick the per-record loop for prune.

Other deviations: outer-disk exhaustion exits 1 `operation_failed`, not
`pool_full` (Spike 1.1); cron, scheduled CI, Linux cron and Task Scheduler are
not verified (Spike 1.4).

### Environment

- Maintainer's Mac, macOS (Darwin 25.6.0), Docker Desktop 29.9.3 with an
  aarch64 Linux VM (10 CPUs, 7.7 GiB). **Not a Linux machine.** SQL Server
  `mcr.microsoft.com/mssql/server:2022-latest` (16.0.4325.4 Developer) runs
  under x86-64 emulation, so absolute times are not those of a Linux host.
  Work containers `ubuntu:24.04` (`SQLBRANCH_IT_IMAGE`).
- Build of this branch (`feat/add-image-refresh`, version 0.2.2), pool format 2
  by `SQLBRANCH_IT_POOL_FORMAT=2` (`pool upgrade --yes` after each `init`).
- Thin pool: managed loop-xfs file of 4 GB in the VM (clone mode `thin`).
  Copy pool: `SQLBRANCH_IT_POOL_BACKEND=plain`, a folder of the Mac's disk
  (clone mode `copy`); because that folder shares the Mac's disk, exhaustion
  on copy mode used a bounded ext4 file of 1,500 MiB instead (below). Free
  bytes of the plain pool are the Mac's and move with other activity; its
  prune and branch-removal rows are not reliable.
- Probe code, all tagged `Category=Integration`, run only with `SQLBRANCH_IT=1`:
  `tests/SqlBranch.IntegrationTests/ImageRefreshSpace11IntegrationTests.cs`,
  `ImageRefreshExhaust11IntegrationTests.cs`,
  `ImageRefreshWorkload12IntegrationTests.cs`,
  `ImageRefreshCrash13IntegrationTests.cs`, helper `ImageRefreshSpikeKit.cs`;
  scheduler scripts in `spike/refresh-1-4/`. Command shape:
  `SQLBRANCH_IT=1 SQLBRANCH_IT_IMAGE=ubuntu:24.04 SQLBRANCH_IT_POOL_FORMAT=2 [SQLBRANCH_IT_POOL_BACKEND=plain] SQLBRANCH_SPIKE_LOG=<file> dotnet test tests/SqlBranch.IntegrationTests --filter "FullyQualifiedName~ImageRefreshSpace11" --logger 'console;verbosity=detailed'`
  (and `~ImageRefreshExhaust11`, `~ImageRefreshWorkload12`, `~ImageRefreshCrash13`).
- `--replace`, `image prune` and the catalog lock do not exist yet, so the
  publication steps (version-folder `mv`, catalog temp file and rename, prune
  unlink) are shell commands run with `docker exec` in the test engine on a
  pool upgraded with this build's `pool upgrade --yes`. Builds, branches,
  `image list` and `status` are the real commands. The simulated publication
  rewrites the moved manifest's `name` to the target name, as a real
  replacement's seal would; without that, 0.2.2 `image list` does not list the
  image (a moved manifest still named `n-local`).
- Source for the lock behavior:
  <https://learn.microsoft.com/en-us/sql/relational-databases/system-stored-procedures/sp-getapplock-transact-sql>
  (checked 2026-11-28). It documents return codes 0, 1 and -1, that `0` as
  `@LockTimeout` returns -1 at once, and that session locks are released when
  the session logs out. It says nothing about queueing order; Spike 1.2
  measures that.

### Spike 1.1: free bytes per phase and exhaustion

A retained version `shop` (the 8 MiB-of-data Shop backup, whose files are 200
MiB logically) with one branch `b1`; the new content is a 1.9 MiB (compressed)
backup of a database whose data file restores to 200 MiB, taken from a local
file and from an Azurite Blob URL, and the Shop backup with a post-script that
inserts 20,000 rows of 7,000 bytes (about 160 MiB). Free bytes sampled every
0.4 s from `df` in the engine while the real `image build` ran.

Free bytes on entry to each sampled state of the thin pool (final run; the
state is what `/pool/build/<id>/` held), as a drop from the free bytes before
the build:

| State of the build folder | Local backup (3504.2 MiB free before) | Blob URL (3303.7 before) | Shop backup plus growing script (3102.2 before) |
|---|---|---|---|
| none yet | 0 | 0 | 0 |
| 64 MiB `.reserve`, then staged `backup.bak` (1.9 MiB) or `credential.json` | -65.8 | -65.0 | -67.2 |
| restored `Med.mdf`/`Med_log.ldf` (or `Shop.*`) | **-465.9** (lowest) | **-465.0** | -211.1, **-467.1 at the lowest** once the script has grown the database |
| sealing: log rebuilt, files moved into the image | -266.3 | -265.5 | -267.7 |
| after the build folder is removed (net use) | **-200.5** | **-201.5** | **-200.5** |
| elapsed (3 to 5 runs) | 3.4 to 3.8 s | 3.8 to 4.4 s | 2.6 to 4.3 s |

On the copy pool (the Mac's disk) the same builds peaked at 467.6, 465.7 and
468.1 MiB, and the net use after the build was 467.6 and 465.7 MiB (the third
run's net figure is dominated by other activity of the Mac's disk and is not
usable): in copy mode the image kept the whole restored size where thin kept
200.5 MiB. Treat the copy-pool rows as indicative because that folder is the
Mac's own disk through a bind mount.

Peak use on thin is about 2.3 times the net size of the image (restored data
and log files, the reserve and the staged copy exist together before the log is
rebuilt and the build folder goes). The restore check asks for **400 MiB** for a 200 MiB data file
(the message below), which covers the peak.

Publication, simulated: moving the sealed folder into `versions/<id>/` and
renaming the catalog took 0.2 s and **changed free bytes by 0.0 MiB** on both
pools (same-pool rename). `image list` then showed `shop` once with the new
version, and `status` had no mismatch.

Prune of the first version, simulated (catalog rewritten without `dir` ".",
data files and manifest unlinked), with branch `b1` still attached:

| Pool | Free before | Free after | Freed | After `branch rm b1` |
|---|---|---|---|---|
| thin | 2901.7 MiB | 2907.0 MiB | **5.3 MiB** (blocks shared with `b1`) | +3.4 MiB more |
| copy (Mac disk, unreliable) | 142,179.6 | 142,179.7 | 0.1 | -0.2 |

`b1` kept reading 100 rows after its image version was deleted. The first
version is mostly empty, so the byte counts are small; the point is that on a
thin pool deleting a version frees only the blocks no branch shares.

Exhaustion, with `fallocate` of a reservation file leaving the stated free
space, then the real `image build` (the replacement's rules of D12 are the
build's own rules). Each run: exit 1, no build folder left, **old version
checksums unchanged, branch reads succeed**, `status` exit 0.

| Case | Pool | Free left | Result |
|---|---|---|---|
| before staging (less than the backup) | thin, loop-xfs 4 GB | 1 MiB | `pool_full`: "too full for the staged copy of Med.bak: it needs 1.88 MiB and 1 MiB is available" |
| before staging | thin | 20 MiB | `pool_full`: "restored database files: it needs 400 MiB and 18.14 MiB is available" |
| before restore, local backup | thin | 60 MiB | `pool_full`: "needs 400 MiB and 58.12 MiB is available" |
| before restore, Blob URL | thin | 60 MiB | `pool_full`: "needs 400 MiB and 60 MiB is available" |
| during growth (post-script) | thin | 90 MiB | exit 1 `script_failed`: SQL Server "could not allocate space for object 'dbo.Grow' ... filegroup is full" (code is not `pool_full`) |
| the four cases above | copy, ext4 file of 1,500 MiB under a plain pool (`ImageRefreshExhaust11IntegrationTests`) | 1, 20, 60, 90 MiB | the same codes and the same message shapes; checksums and branch rows unchanged |
| outer disk full, once | thin, pool file of 800 MiB on a 1,200 MiB ext4 file mounted in the VM, 60 MiB left under it | real space ran out during the restore | exit 1 **`operation_failed`**: "The restore failed: Write on ... failed: 31(A device attached to the system is not functioning.)". The VM kernel logged `XFS (loop1): Failing async write on buffer ... Retrying async write`; the pool stayed writable; after the space came back, old checksums were unchanged, `b2` read 100 rows and `status` exited 0 |

So the pre-checks name measured free and required bytes (D12), a growing
post-script fails as `script_failed` with SQL Server's text, and a full outer
disk is **not** classified as `pool_full` (the pool still shows free bytes);
the old version and branches survived in every case. A copy-mode URL case was
not run on the bounded pool (it needs the Blob fixture, which is on the thin
world); it passes through the same restore-space check as the local case
(shown above on thin).

Cleanup: every test world and the outer ext4 image were removed; `docker ps -a`,
`docker volume ls` and `/var/lib/sqlbranch` in the VM were empty afterwards.

### Spike 1.2: workload, lock fairness and prune hold (thin pool)

Workload: two sessions on branch `b1` (Shop clone), a closed loop of one
autocommit insert and one point read, 5 ms apart, over four phases of one
test run. Latencies are client-measured.

| Window | Length | Commits/s | Commit p50 / p95 | Read p50 / p95 |
|---|---|---|---|---|
| baseline, alone | 40 s | 240.1 | 1.6 / **2.3 ms** | 0.5 / 0.6 ms |
| during 3 builds of a 700 MiB-data-file backup (stage, restore, seal, `image rm`; builds of 5.7, 4.8, 4.7 s) | 18.2 s | 176.9 | 2.2 / **20.7 ms** (max 157 ms) | 0.6 / 1.4 ms |
| during masking, the post-script held in `WAITFOR` (build 49.4 s, restore done) | 29 s | 237.5 | 1.6 / 2.4 ms | 0.5 / 0.6 ms |

Across the six runs of the restore window the commit p95 was 15.7, 17.3, 18.6,
20.7, 20.8 and 23.4 ms and the baseline 2.0 to 2.3 ms: **p95 above twice the
baseline, as reported at the top.** Reads stay under 2 ms. The barrier is a
post-script `WAITFOR DELAY '00:00:45'`, because the restricted script login may
not create databases, and the test detects it in `sys.dm_exec_requests`. An
independent `branch create ind-1 --from shop` during the barrier took 2.0 s,
the same as with no refresh running (1.9 to 2.0 s), and the branch read 100
rows. The builds in this spike are builds of other names, so a lock on `shop`
itself was not exercised (the catalog lock does not exist yet).

Integrity: 63,494 acknowledged commits, **0 lost**, **0 session errors**
(re-counted per writer from `dbo.Spike`).

Lock test, on `sqlbranch:catalog:shop` in `master`, session-owned:

- (a) a session holds `Shared`; a second session issues `Exclusive` with
  `@LockTimeout = -1` (seen as one `WAIT` row in `sys.dm_tran_locks`); a third
  requests `Shared` with a 3,000 ms timeout, five times: **return -1 after
  3,004 to 3,016 ms every time**. So a waiting exclusive request **does queue
  a new shared request**. When the holder released, the waiter got the lock
  (return 1).
- (b) the same holder; the second session instead polls `Exclusive` with
  `@LockTimeout = 0` every 250 ms (15 polls, all -1); a third requests
  `Shared` with `@LockTimeout = 0` twenty times at random moments: **return 0
  (granted) every time, in 1 to 2 ms**. After the holder released, the poller
  got the exclusive lock within the next poll (about 173 ms). No application
  locks were left afterwards. D6's polling design holds.

Prune's exclusive hold, simulated as one exec that reads every
`/pool/branches/*/branch.json` (226 bytes each) plus one exec that rewrites
the catalog by temp file, flush and rename, with fake records copied from a
real one (five runs each; the hold is the sum):

| Branch records | Per-record `base64` loop (ImageCatalog style), idle | Median / longest |
|---|---|---|
| 10 | 430 to 476 ms | 452 / 476 ms |
| 100 | 2,100 to 2,192 ms | 2,114 / 2,192 ms |
| 1,000 | 19,047 to 19,464 ms | 19,091 / 19,464 ms |
| 1,000, workload running | 19,795 to 19,936 ms | 19,885 / **19,936 ms** |

The 30-second retry of D6 minus 10 s is 20 s, and 19.9 s is under it by 0.1 s.
The per-record process spawn costs about 19 ms under emulation. Reading the
same 1,000 records with one process: `tail -n +1 */branch.json` 78 to 118 ms,
`tar cf - | base64` 87 to 97 ms (thin); 100 records took 70 to 86 ms; on the
copy pool the figures were 150 to 178 ms for 1,000 records. Task 6 or 7 should
read records with a single process.

### Spike 1.3: crash matrix (kill the writer and restart the engine)

Method and limits. The writer is a shell script in the engine that kills
itself with SIGKILL at a numbered step (the product's publication and prune do
not exist yet); at the same time a test connection holds the exclusive
`sqlbranch:image:shop` session lock as the writer would. After the kill the
test ends that session with `KILL <spid>` (the engine's view of a client that
died; a real `kill -9` of a client process was timed by F4a at 30 to 102 ms and
is not repeated), then runs `docker restart -t 30` on the engine and waits for
a login. **This is a process kill and a container restart. It is not power
loss and the XFS or ext4 file system was not remounted.** The "next writer
cleans" and "next prune finishes" rules are applied by the test as shell
commands: the next replacement removes folders under `versions/` that the
catalog does not list, `catalog.json.new` and its own build folder; the next
prune removes the data files, `data/` and `manifest.json` of an unlisted first
version. Neither rule is product code yet. Each point was run on the thin
loop-xfs pool and on the plain directory pool (copy); the results were
identical except for the rows noted. Setup: `shop` (first version at `.`),
a sealed copy to publish, branch `bt` (clone of the pool) and `bc`
(`--copy`).

- Dead client's lock free: 26 to 56 ms after its session ended, at all 23
  points on both pools (zero application locks remained).
- Engine restart to the first login: 34.4 to 36.5 s (emulated engine).
- At every point: exactly one complete current version (checksums of the
  manifest and data files match the expected set), `image list` exit 0, and
  both branches online and reading 100 rows.

Publication (`V1` is the existing first version, `V2` the new one at
`versions/<id>/`):

| Kill point (step number) | Current after restart | Leftovers a probe sees |
|---|---|---|
| 1 before the folder move | V1 | build folder `bx` |
| 2 after the move, before its flush | V1 | unlisted `versions/V2`, `bx` |
| 3 after the folder flush, before the catalog temp file | V1 | unlisted `versions/V2`, `bx` |
| 4 catalog temp file written, not flushed | V1 | + `catalog.json.new`, unlisted `versions/V2`, `bx` |
| 5 temp file flushed, before the rename | V1 | same as 4 |
| 6 after the catalog rename, before the directory flush | **V2** | `bx` |
| 7 after the directory flush, before build cleanup | V2 | `bx` |
| 8 control: after cleanup | V2 | none |

The existing `status` lists the leftover build folder (`kind` `build_folder`,
exit 1) at points 1 to 7; it knows nothing of unlisted version folders or
`catalog.json.new` (task 4.4 adds those kinds). After the simulated next
writer's cleanup every row ended with the one complete current version and no
unlisted folder, no temporary file and no build folder. The catalog rename
was atomic at every point: there was never a torn or empty catalog.

Prune of the first version (`dir` "."), current is V2 at `versions/<id>/`:

| Kill point | Catalog after restart | What is left at the top of the image folder |
|---|---|---|
| 1 before the rewrite | V1 and V2 listed | nothing new |
| 2 temp catalog written | V1, V2 | `catalog.json.new` |
| 3 temp catalog flushed, before rename | V1, V2 | `catalog.json.new` |
| 4 after the rename, before any unlink | V2 only | `manifest.json`, `data/` with 2 files: a first-version leftover |
| 5 after the first data file removed | V2 only | `manifest.json`, `data/` with 1 file |
| 6 data files and `data/` removed | V2 only | `manifest.json` |
| 7 and 8 complete | V2 only | nothing |

A probe tells these apart: a top-level `manifest.json` in a directory whose
catalog has no `.` entry. The simulated next prune finished each of 4 to 6 and
left V2 complete; a simulated replacement leaves them alone (no rule of its
touches the top level). Prune of a nested version: killed before or at the
catalog rewrite the catalog still lists it (a temp file in one case); killed
after the rename and during the unlink the folder `versions/<id>/` is
unlisted with its files partly gone, and the next writer's rule removes it;
killed at the end nothing is left. Branches `bt` and `bc` read their 100 rows
after each of these kills and after the whole first version was deleted
(thin clones keep their blocks, copies are independent).

The thin run finished its last check (both branches read 100 rows and `bt` took a write after the whole first version was deleted). On the copy pool the 23 points all ran and passed; the test's closing write used a column that the Shop table does not have, so it stopped there, and it was fixed and rerun on thin only. The deletion-then-read of the branches on copy was covered by the prune points before it (kill 8, a full prune followed by a restart, read both branches).

Not verified here: power loss and write ordering across a host crash
(file-system flush semantics were not tested), a dead network connection to the
engine, and behavior of the product's own publication code.

### Spike 1.4: schedulers

A stub nightly job (`spike/refresh-1-4/stub-job.sh`) stands in for
`sqlbranch image build shop --replace --from-bak <url> --post-script mask.sql`.
Modes: `ok` and `fail` call a stub `sqlbranch` (success; a masking failure
printing `script_failed`, exit 1); `real` calls the 0.2.2 tool installed with
`dotnet tool install` from this branch's package, with an invalid image name
(exit 2 before any Docker call). A sentinel `SENTINEL-<random>` is the Azure
SAS token in the environment. The job logs user, working directory, `PATH`,
tool and `dotnet` discovery, the length (never the value) of the secret, and
its own `ps` argument line.

| Scheduler | Result |
|---|---|
| launchd (user LaunchAgent, `run-launchd.sh`) | verified 2026-11-28. Runs as the user (uid 501). **Working directory** is the plist's `WorkingDirectory`. **Tool discovery**: the default `PATH` is `/usr/bin:/bin`, so `sqlbranch` and `dotnet` are not found (job exit 127); with `PATH` in `EnvironmentVariables` the stub (exit 0), the failing stub (exit 1) and the real tool (`0.2.2`; exit 2 for the invalid name; `dotnet` found at `/usr/local/share/dotnet`) ran. **Exit propagation**: launchd's `last exit code` was 127, 0, 1, 2. **Secret injection**: via `EnvironmentVariables` the job saw the secret (length 25) in its environment. **No secret in argv or logs**: the sentinel is in no job log and no launchd stdout or stderr file; the job's `ps` line and the stub's argv hold only the state folder and mode. But the sentinel is in clear text in the plist and in `launchctl print` of the job: a launchd example must say so (or source a mode-600 file inside the job instead, as the cron half of the script does). |
| cron on this Mac | **not verified**. `crontab -` (and `crontab -e` with an editor command) hung without installing anything and the user crontab stayed empty (`crontab -l`: no crontab); `com.vix.cron` was not running. The setuid helper most likely waits for a macOS privacy prompt that needs the maintainer to answer. `run-cron.sh` is written but has not run to completion. |
| cron on Linux | not verified on Linux (no Linux machine in this run) |
| scheduled CI job (GitHub Actions `schedule`) | not verified (needs a push) |
| Windows Task Scheduler | not verified (no machine) |

Per task 1.4's wording, launchd and Task Scheduler examples ship with the
"not verified" mark where they were not run; here launchd was run, the rest were
not, so task 9.1's examples for cron, scheduled CI and Task Scheduler ship
marked "not verified". The launchd result also shows what a cron example must
set explicitly: `PATH` (cron's default is just as small), the working
directory, and a secret source that is not the crontab line or the job's
argument list.

## Older clients, task 9.2 (run 2026-11-28)

Design D13 says a 0.2.2 `image list` and `image export` keep running on a
refreshed pool and read the top-level files. Checked with a 0.2.2 tool built
from the git tag `v0.2.2` (`dotnet publish -c Release` of a `git archive`; its
`--help` has no `pool` command and `image` has no `prune`, and its `image list`
header has no VERSION column) and this build (HEAD 9ed5077). Both print
`0.2.2` for `--version`, since the version number is the same, so the commands
were told apart by absolute path (`OLD` and `NEW` below). A first attempt the
same day used the wrong binary (a 0.2.2-numbered build that already had `pool`
and printed a VERSION column) and is discarded.

Environment: macOS aarch64, Docker Desktop, engine under emulation, loop-xfs
pool, clone mode thin, a fresh pool made by `NEW init` and `NEW pool upgrade
--yes` (nothing to upgrade). The first image was built after the upgrade. The
scripts folder `db` inserts 2 rows into `dbo.t`; `db2` inserts 5.

Setup, NEW: `image build shop --from-scripts db` (exit 0, version
`shop@20261128T224809070Z`), `branch create b1 --from shop` (exit 0).

Pool files, read inside the engine container (`/pool/images/shop`):

| Phase | `ls` | `versions/` | Top-level `manifest.json` | `catalog.json` |
|---|---|---|---|---|
| 1, first version | `catalog.json`, `data/`, `manifest.json` | none | name `shop`, builtAt `22:48:08` | current `...224809070Z` (`dir` ".") |
| 2, after refresh | `catalog.json`, `data/`, `manifest.json`, `versions/` | `shop@20261128T224816063Z` | unchanged (first version) | current `...224816063Z`; entries "." and `versions/...224816063Z` |
| 3, after prune | `catalog.json`, `versions/` | `shop@20261128T224816063Z` | file gone | only the new version |

OLD results (exit codes as recorded in the run; the NEW build and branch reset commands exited 0, the `chk1` and `chk2` imports have no recorded exit code, which is "not recorded"):

| Phase | `image list` | `image export shop --to f.sbimg`, text and `--format json` |
|---|---|---|
| 1 | exit 0, header `NAME SOURCE SOURCE DATABASE SIZE BUILT BRANCHES`, `shop` with BUILT 22:48, 1 branch | exit 0, both formats |
| 2, `NEW image build shop --from-scripts db2 --replace`, b1 still on the first version | exit 0, same row; JSON `builtAt` `22:48:08Z` and the script hash of `db` (the first version) | exit 0, both formats |
| 3, `NEW image prune --keep 1` printed "Nothing to prune." while b1 was pinned to the first version; after `NEW branch reset b1 --latest`, prune printed "Removed shop@20261128T224809070Z." (exit 0) | exit 0, "No images. Build one with 'sqlbranch image build <name> --from-bak <file>'."; JSON `images: []` | exit 1, "There is no image named 'shop'. 'sqlbranch image list' shows the images."; JSON `ok: false`, `error.code` `image_not_found` |

What the phase 2 export holds: the archives of phases 1 and 2 hold the same
log file name (`sqlbranch_build_5b2b205bffb0_log.ldf`). Importing them with NEW
as `chk1` and `chk2` and counting rows in `dbo.t` of a branch of each gave 2
rows for both. The first version has 2 rows, the refreshed one 5 (b1 after
`reset --latest` read 5). So 0.2.2 exports the first, older version after a
refresh while it is retained, as D13 says, and once prune removes it the name
disappears from list and export fails with `image_not_found`.

Cleanup: `NEW teardown --force` (exit 0) removed the engine container, the
databases and the pool file. `docker ps -a` and `docker volume ls` were empty
and `/var/lib/sqlbranch` was gone. No `sqlbranch-it-*` container was touched.

## Integration checks, task group 10 (run 2026-11-29)

Environment for `add-image-refresh` was macOS aarch64 with Docker Desktop.
Each matrix leg ran `dotnet test` on the whole solution at `c671ca8` with
`SQLBRANCH_IT=1`, `SQLBRANCH_IT_IMAGE=ubuntu:24.04` and
`SQLBRANCH_IT_POOL_FORMAT=1` or `2`. The default backend was managed loop-xfs
(thin). The copy legs set `SQLBRANCH_IT_POOL_BACKEND=plain`.

### 10.2 Full-suite matrix at `c671ca8`

| Pool format | Backend (clone mode) | Integration passed | Skipped | Failed | Integration duration | Log |
|---|---|---:|---:|---:|---|---|
| 1 | loop-xfs (thin) | 198 | 10 | 0 | 1 h 20 m | `matrix-f1-default.log` |
| 1 | plain (copy) | 175 | 32 | 1 | 54 m 1 s | `matrix-f1-plain.log` |
| 2 | loop-xfs (thin) | 197 | 8 | 3 | 1 h 47 m | `matrix-f2-default.log` |
| 2 | plain (copy) | 175 | 30 | 3 | 1 h 29 m | `matrix-f2-plain.log` |

In every leg `SqlBranch.Core.Tests` passed 1,809 with 1 skipped, and
`SqlBranch.Testing.Tests` passed all 15. The three sample projects
(`XunitSample`, `MSTestSample`, `NUnitSample`) failed in the suite because they
need a default engine with a `shop` image.

**Task 10.3 (run 2026-11-29 at `f6d43fe`, from a clean tree).** `git clean -xfd`
left no untracked file; `dotnet clean`, then `dotnet build -warnaserror` gave
0 warnings and 0 errors; `dotnet test` without Docker passed Core.Tests 1809
(1 skipped) and Testing.Tests 15. A Release publish of this build ran `init` on
the default managed loop-xfs pool (thin, 60 GB pool file) and built `shop` from a
one-script folder. With `SQLBRANCH_IT=1` the three samples passed 1 of 1 each
(`XunitSample`, `MSTestSample`, `NUnitSample`). Bench, `tools/bench/clone-bench.sh
shop 5` with `SQLBRANCH` pointing at the published binary, thin mode, engine
under emulation on aarch64:

| Pool format | Creates | Average | Pool growth |
|---|---|---|---|
| 1 | 5 | 1.52 s (1.46-1.64 s) | 1.3 MiB, 260 KiB per branch |
| 2 (after `pool upgrade --yes`) | 5 | 1.55 s (1.40-1.71 s) | 1.2 MiB, 248 KiB per branch |

`XunitSample` passed again on the upgraded pool. `teardown --force` exited 0, and
no SqlBranch container or volume remained. The full integration suite with
`SQLBRANCH_IT=1` was not run a fifth time for 10.3: the four matrix legs above and
the targeted rerun at `c0ac69b` cover it.

#### Failures and fixes

The integration failures came from test expectations, timing and fixtures.

- Both copy legs failed `Spike_1_1_outer_disk_exhaustion_under_a_loop_xfs_pool_file`
  because `[IntegrationFact]` reported its `SkipTestException` as a failure.
  `[IntegrationThinFact]` lets the test report the managed-pool requirement
  as a skip (`2f392e2`).
- Both format-2 legs hit the legacy busy-text assertion in
  `BranchCreateIntegrationTests`. The revised test expects `catalog_busy` and
  the format-2 message from `image rm`, and checks that `branch create` can
  take the shared catalog lock while the image lock is held exclusively and
  records the current `imageVersion` (D6/D9, `b019d47`, `9ded863`).
- On format-2 thin, the `KilledBuildIntegrationTests` kill landed after
  publication under load. The test uses a larger restore, checks the whole
  image after a late attempt (including the catalog on format 2), retries
  once and skips if both attempts are late (`9ded863`, `34eefc5`).
- On both format-2 legs, `AzuriteSourceIntegrationTests` failed the Blob
  build. `ImageRefreshCrash13IntegrationTests` restarts the shared engine
  container, which regenerates `/etc/hosts`. The crash probe now restores the
  Azurite host entry after each restart (`c0ac69b`).
- The earlier full run at `bcb11e9` also had refresh probes asserting format 2
  in a format-1 run (gated with `IntegrationFormat2Fact` in `2c94816`) and a
  `ManagedPoolIntegrationTests` no-helper-container failure caused by a
  container from a parallel run. Matrix runs must be serial.

#### Format-specific tests

The four logs' `[SKIP]` lines match the format gates below. The skip reasons
come from the test attributes and helpers. The four real-cloud opt-in cases
were skipped in every leg.

| Required starting format | Tests | Reason |
|---|---|---|
| 1 | `PoolUpgradeIntegrationTests.A_format_1_pool_with_images_and_branches_upgrades_without_touching_data_and_reports_format_2` | Verifies the upgrade of existing images and branches. The format-2 fixture would already be upgraded. |
| 1 | `Walk_other_commands_do_not_upgrade_then_throughput_then_list_and_export_on_format_2` in `PoolFormatRecheckThinIntegrationTests` and `PoolFormatRecheckCopyIntegrationTests` | Checks that ordinary commands leave format 1 intact, measures throughput before and after the upgrade, then checks list and export on format 2. |
| 2 | `NightlyRoundTripIntegrationTests.MinIO_nightly_round_trip` and `Azurite_nightly_round_trip` | Both pools must already support versioned replacement, prune and `reset --latest`. |
| 2 | `ImageRefreshSpace11IntegrationTests.Spike_1_1_phase_table_and_pool_exhaustion` | Measures space and exhaustion for the refresh phases on an upgraded pool. |
| 2 | `ImageRefreshWorkload12IntegrationTests.Spike_1_2_workload_locks_and_prune_hold` | Exercises the refresh workload, catalog locking and prune hold on an upgraded pool. |
| 2 | `ImageRefreshCrash13IntegrationTests.Spike_1_3_crash_matrix` | Exercises version publication and prune crash points on an upgraded pool. |

`ReplaceBuildIntegrationTests`, `ResetLatestIntegrationTests` and
`ImagePruneIntegrationTests` call `RequireFormat2` to upgrade in the test, so
they run in both requested formats. `CatalogLockIntegrationTests`,
`Format2BuildIntegrationTests`, `FixtureFormat2IntegrationTests`,
`PoolAdoptionIntegrationTests` and `UnreadableCatalogIntegrationTests` also
prepare format 2 when needed. `RefreshGateIntegrationTests` and the unfinished
upgrade case in `PoolUpgradeTeardownIntegrationTests` use dedicated format-1
pools. The `RequestedPoolFormat` branches in `BranchCreateIntegrationTests`
and `KilledBuildIntegrationTests` select assertions for each format.

#### Thin-only and managed-pool skips in copy mode

- `BranchCreateIntegrationTests` (12 in `BranchThinIntegrationTests.cs`)
  covers thin clone isolation and growth, branch list/connect/remove/reset
  and prune, survival after image removal, `DBCC CHECKDB`, and copy branches
  on a thin pool.
- `BranchCopyModeIntegrationTests` deliberately reports the thin growth
  assertion as skipped in its own copy fixture in all four legs.
- `EngineInitIntegrationTests` (4) checks managed init and doctor output,
  the 8 KiB copy-on-write hint and ownership, and remount on engine start.
- `ManagedPoolIntegrationTests` checks thin mode and helper cleanup.
  `LargePoolIntegrationTests` checks 100 GB managed pool sizing on Docker
  Desktop.
- `TeardownIntegrationTests` (2), `TeardownWithImagesIntegrationTests` and
  `PoolUpgradeTeardownIntegrationTests` check managed-pool teardown,
  including unmounted pools, images and an interrupted upgrade.
- `ImageRefreshExhaust11IntegrationTests` needs managed loop-xfs for the
  outer-disk exhaustion probe. Both copy legs recorded it as a failure at
  `c671ca8`. The skip fix is `2f392e2`.

#### Targeted rerun at c0ac69b

The classes changed after `c671ca8` and every class that shares the cloud
source fixture, run serially with nothing else on Docker (filter: BranchCreate,
KilledBuild, ImageRefreshExhaust11, ImageRefreshCrash13, ImageRefreshSpace11,
ImageRefreshWorkload12, AzuriteSource, MinioSource, MinioSecretLeak,
BacpacProvider, ImageArchive*, ImageCloudArchive, ImageFileArchive,
NightlyRoundTrip). No SqlBranch container was left afterwards.

| Pool format | Backend (clone mode) | Result |
|---|---|---|
| 1 | loop-xfs (thin) | 55 passed, 7 skipped, 0 failed (15 m 6 s) |
| 1 | plain (copy) | 42 passed, 20 skipped, 0 failed (10 m 6 s) |
| 2 | loop-xfs (thin) | 60 passed, 2 skipped, 0 failed (44 m 16 s) |
| 2 | plain (copy) | 47 passed, 15 skipped, 0 failed (37 m 53 s) |

### 10.1 Nightly round trip at `c671ca8`

`NightlyRoundTripIntegrationTests` passed both MinIO and Azurite cases on
format 2 thin (2/2, 2 m 22 s) and format 2 copy (2/2, 1 m 43 s).
Each case builds and masks a cloud backup, exports and imports with
`--replace` into a second pool, and checks prune and masked consumer rows.
The branch keeps its edits until reset. Plain reset restores the pinned
version and `reset --latest` restores the refreshed version. The wrong-secret
cases check cleanup and preservation of the published version.

The tests checked text and JSON output, errors, manifests, logs and child
argv for sentinel secrets. They also scanned both pools for every sentinel
using `grep -rlF -f - /pool` as root with patterns on stdin, and searched
the exported archive bytes. The real Azure Blob and S3 release gates stay
open.
