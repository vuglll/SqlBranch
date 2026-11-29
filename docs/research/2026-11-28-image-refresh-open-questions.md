# Image refresh open questions, 2026-11-28

Input for the F4 proposer, not a proposal. This is a local code and document
review. No build, tests, Docker run or network check was done. Earlier run
results below are reports from the cited notes, not new measurements.
Suggested defaults are recommendations, not accepted decisions.

## Open questions and facts to check

1. **Which commands require format 2?** Decide the behavior of `--replace`,
   `--versions`, `image prune` and `--latest` on format 1 and during an
   unfinished upgrade. This matters because `init` still makes format 1.
   Default: require a finished format 2 for the new surface, never upgrade
   implicitly, and retain ordinary format-1 commands. Reuse exit 3
   `pool_upgrade_required` with the explicit upgrade command. Before proposing,
   read the CLI validation and F4a error order. Include invalid input, stopped
   engine, newer format and unfinished upgrade cases in the proposal.

2. **What does replacement mean when the name is absent?** The nightly job
   needs a first run as well as later runs. Decide whether `--replace` is an
   upsert or requires an existing image. Upsert is a useful default for a
   repeatable job, but the draft says an existing image. Decide behavior after
   forced removal, with an empty catalog, and with a legacy image. Before
   proposing, read name reservation and sealing for build and import. Specify
   plain build/import still refusing an occupied name.

3. **Which sources can replace?** Default: local backup, backup URL, scripts
   and archive import; keep BACPAC replacement in its separate follow-up.
   Define `--replace` with each source flag, post-scripts, recovery-model
   options, `--as`, cloud credentials and invalid combinations. BACPAC already
   creates first versions; that is not permission to replace them. Read shared
   builder paths and CLI metadata before proposing. Plan Docker checks for
   every allowed source, including failed masking and checksum failure.

4. **When is a replacement visible?** Define the commit point and the meaning
   of newest: publication order, not backup age, archive `builtAt` or build
   start. Default: seal and verify in owned staging, allocate the local ID
   while serialized, then atomically replace the catalog's current pointer.
   Never overwrite old files. Decide whether identical imports still create a
   version; default yes, without adding deduplication. Read allocation,
   sealing and cleanup before proposing. During implementation, use a Docker
   kill matrix around allocation, file moves and catalog publication.

5. **Can two writers replace the same name?** Settle serialization, rejection
   or queued publication, and what happens if the name was removed and reused
   while a build ran. Completion order must not silently resurrect a removed
   name or publish against an unexpected generation. Default: serialize
   writers per name while allowing reads of existing versions. Read every
   image, build, branch and credential lock path before proposing. Specify
   races between build, import, rm, prune, adoption and upgrade. Exercise them
   with barriers and with Docker during implementation.

6. **Which locks protect readers and publication?** The existing exclusive
   image lock lasts through a build. Reusing it unchanged prevents creates
   and resets during the overnight build. Define a short catalog lock or an
   equivalent scheme, lock order, reader lifetime and session-loss behavior.
   Include export, listing, create, plain reset and latest reset. Default:
   long restore work must not exclude readers of sealed versions. A reader
   resolves and protects one version until it finishes using its files.
   Before proposing, read all lock callers. During implementation, run the
   three-session SQL application-lock fairness check from the old facts note.
   Measure whether polling exclusive acquisition delays new shared readers.

7. **What does `publishWait` bound?** Decide whether the deadline is per name,
   per command or per phase; whether rm and prune wait; how conflicts with
   another writer differ from active readers; and what cancellation reports.
   Default: one bounded publication/removal wait, progress on stderr and
   `catalog_busy` on expiry. Keep adoption non-waiting unless explicitly
   changing F4a. Read the existing parser, upgrade polling and error mappings
   before proposing. Use a fake clock for deadlines later, and Docker for
   lock release, starvation and engine restart. A dead network connection
   must not be assumed to release a lock in the measured process-kill time.

8. **What exactly does prune retain?** Define `--keep` scope, requiredness,
   integer range, zero, missing names, empty pools and ordering. Decide if a
   name filter and dry-run belong in this release. Default: require a positive
   count, keep the newest n published versions including current, plus all
   pins; no automatic prune during replace. Keep `.ids` even when nothing
   else remains. Read branch records and catalog readers before proposing.
   Specify deterministic output, retained reasons, reclaimed-size meaning
   and partial success when one name is busy or damaged.

9. **What counts as a pin?** Include online, broken and expired branches until
   their records are removed. Decide how unreadable records, unknown bases
   and unadopted branches affect deletion. Default: fail or skip uncertain
   candidates with an explanation; never treat an unreadable record as proof
   that no pin exists. A legacy branch may still refer to the top-level
   version after current changes. Before proposing, read binding and listing
   code and settle whether refresh binds such branches before publication.
   During implementation, race prune against create, reset, branch removal,
   TTL pruning and fixture disposal.

10. **How is the first version deleted?** Its `dir` is `.`, so deleting its
    directory would delete the catalog and all later versions. Default: remove
    only its verified manifest and data, retaining catalog, versions and ID
    history. Define catalog removal versus file deletion order, tombstones,
    interrupted deletion, orphan discovery and retries. Read the current
    whole-name removal and status code before proposing. Run unlink and
    crash checks on directory and loop-xfs pools later. Confirm surviving
    thin and copied branches still read, write and pass integrity checks.

11. **Does `image rm` remove all versions?** Default: preserve its whole-name
    meaning and existing `--force` protection. Make clear that force can make
    pinned resets impossible even though branches stay online. Do not make
    `name@id` a valid image name by accident. Decide if explicit version
    export, create or removal is out of scope; default defer them. Read name
    validation and rm output before proposing. Cover reused names and pins
    to already removed versions when deciding which branches block removal.

12. **What can fail after publication?** A cleanup error or lost response may
    occur after current changed. The draft's unconditional failure promise
    needs a precise boundary. Default: pre-commit failure preserves current;
    post-commit failure reports the published ID and remaining cleanup, never
    rolls back a version another reader may have used. Define retry behavior,
    cancellation, disk-full during metadata writes and ambiguous rename
    results. Read builder/importer cleanup and runtime error handling before
    proposing. Plan phase-by-phase fault injection and Docker kills. Preserve
    only owned leftovers, and make `status` identify live work versus debris.

13. **How does `reset --latest` recover?** Decide whether it repairs unknown,
    removed and broken bases when the image has a current version. Default:
    yes, explicitly, while plain reset stays pinned. Preserve branch name,
    connection string, labels, expiry and explicit copy policy. Resolve and
    protect latest once, prepare files before dropping the database, and
    define the durable target for retry after a failed attach or record write.
    Before proposing, read `BranchResetter`'s drop/mark/attach/write sequence.
    During implementation, kill at each boundary, including after attach but
    before the new base is recorded. Test no-current and corrupt-record cases.

14. **What do list output and size mean?** Define the `--versions` row shape,
    sort order, current marker, publication time versus source build time,
    per-version branch count and handling of null or unreadable metadata.
    Default: keep ordinary list's per-name meaning and additive JSON fields;
    use logical file bytes for size and do not promise that many freed bytes.
    Define `outdated` independently of `imageRemoved`, with an explicit
    unknown state or documented false value for unbound bases. Read CLI
    renderers, manifest sizes and branch listing before proposing. Specify
    snapshot consistency during publication and pruning, and keep reads free
    of adoption writes.

15. **Can active branches tolerate refresh?** Separate uninterrupted SQL
    access from latency, throughput and CLI create/reset availability. The
    draft cannot promise zero slowdown without measurements. During
    implementation, use Docker with a fixed read/write workload, baseline
    latency percentiles and throughput, then restore, masking, seal, publish,
    export and prune. Check open transactions and new fixture creates on thin
    and copy pools. Decide a measurable acceptance limit before claiming the
    overnight work does not slow branches. No limit was established here.

16. **How much free space is needed?** Count the staged backup when used,
    restore files and log, script growth, sealing, retained versions, reset
    `next/`, archive transfer and metadata. Thin branches do not imply thin
    refresh versions. Default: early phase checks plus useful `pool_full`
    errors; never prune pins to make room. Read `PoolFreeSpace` and the fixed
    managed-pool size before proposing. During implementation, sample free
    bytes per phase and actually exhaust both pool types. Include outer host
    disk exhaustion for a loop-backed pool and concurrent growth. Test that
    the old current and branch data survive, including metadata-write failure.

17. **What must older clients and fixtures do?** Default: keep the F4a fence
    and plain fixture reset semantics; do not add implicit fixture migration
    to latest. Decide whether a fixture API for latest is out of scope.
    Before proposing, read library exception mapping, disposal and availability
    behavior. Later, run an old fixture across refresh and a new fixture after
    it, then plain resets of both. Recheck old CLI list/export after a second
    version and after pruning the top-level version. The existing old-client
    runs only prove the first-version pool behavior. Warn that old packages
    can silently skip tests when their availability check returns false.

18. **How are corrupt metadata and late legacy writes handled?** Carry D11-D14
    forward, including removal as recovery for an unreadable catalog during a
    dead upgrade. Decide pruning behavior for bad catalogs, manifests, `.ids`
    and branch records. Default: refuse unsafe mutation and preserve evidence;
    never reset the high-water mark as ordinary refresh recovery. Read parser
    validation and all fallback paths before proposing. Add later cases for
    duplicate IDs, mismatched catalog names, invalid directories, missing
    current files, and a delayed format-1 writer. Do not claim the fence finds
    every old process. Stop old tools and test runs before the one-time upgrade.

19. **What is the nightly recipe's contract?** Default: explicit upgrade as a
    separate setup step; then build with replacement, mask, export only on
    success, import with replacement, and opt in to latest reset. Define
    archive overwrite policy, exact source object selection, overlapping jobs,
    retention and failure exit propagation. Read F1/F3 credential and archive
    contracts before proposing. During implementation, run cron and scheduled
    CI under the actual account, working directory and secret environment.
    Keep credentials out of command arguments and logs. Verify launchd and
    Task Scheduler, or label those examples unverified as already permitted.
    A real Azure Blob and real S3 run must cover the full recipe and failed
    transfer; local substitutes do not close the existing cloud release gates.
    Managed Instance source claims need the separately recorded real-source
    check. Do not add live export, scheduling services or BACPAC refresh here.

20. **What must the proposal and release docs change?** Read the archived F4a
    specs when available, not just the pre-split draft. Specify changed image
    uniqueness for build and import, version retention, reset/latest recovery,
    fixture guarantees, status, JSON/error output and command metadata. Update
    help and generated agent guidance as well as image, branch, testing,
    configuration and engine docs. Default: one 0.3 CHANGELOG entry for F4a
    and F4, with the fixed old-client error, skip risk and upgrade warning.
    Before proposing, confirm the F4a archive prerequisite and review status;
    implemented code is not proof that the change has been archived. Plan
    coverage for both pool formats and both clone modes without claiming the
    existing F4a suite proves multi-version behavior.

## The F4 draft against what F4a built

The comparisons below distinguish existing foundations from missing F4 work.
“Design D11-D14” is ambiguous: the numbered D11 section is the metadata-only
upgrade decision. Maintainer decisions D11-D14 are in D3. Both matter here.
References use repository paths and the line numbers read on this date.

1. **Format 2 is an explicit prerequisite, not a new refresh migration.**
   F4 only names F4a as a dependency at `docs/feature-drafts.md:181`.
   F4a's setup rule is at `docs/feature-drafts.md:136`, and its actual fence
   is in `src/SqlBranch.Core/Engine/EngineCredentials.cs:214`: format 2 nests
   `user` and `password` under `engine`, with upgrade state and a note.
   `src/SqlBranch.Core/Pools/PoolUpgrader.cs:116` writes running then done
   metadata; `src/SqlBranch.Core/Pools/DirectoryPool.cs:26` still has marker
   format 1. The marker is not the format-2 authority. Reuse this work and
   add explicit format-2 checks for F4 options. Do not change `init` or the
   credential shape. The current writable guard only rejects unfinished
   upgrades, not format 1:
   `src/SqlBranch.Core/Engine/PoolUpgradeGuard.cs:10`.

2. **The archive prerequisite is not recorded as met here.**
   `docs/feature-drafts.md:181` and `docs/roadmap.md:110` require F4a archived.
   `docs/research/2026-11-19-image-refresh-facts.md:19` says it is not met.
   F4a artifacts remain under the active change directory, including
   `openspec/changes/add-pool-format-upgrade/proposal.md:7`.
   The roadmap also requires joint shipment at `docs/roadmap.md:109`.
   The proposer should confirm archive completion and use its resulting main
   specs. Local implementation alone does not establish release or archive
   status (inferred).

3. **The timestamp and layout are already concrete.**
   `docs/feature-drafts.md:168` leaves `<timestamp>` and storage vague.
   `openspec/changes/add-pool-format-upgrade/design.md:31` places first-version
   files at `.` and later files at `versions/<id>/` inside the name directory.
   `src/SqlBranch.Core/Images/ImageCatalogFile.cs:12` implements a catalog
   whose own `format` is 1, even though the pool format is 2. It stores name,
   current and `{id, dir}` entries. Reuse this layout; do not create sibling
   image names containing `@`, or move upgraded data as part of refresh setup.
   The metadata-only upgrade rule is already explicit at
   `openspec/changes/add-pool-format-upgrade/design.md:115`.

4. **IDs and durable high-water marks need no reinvention.**
   Against the loose ID sketch at `docs/feature-drafts.md:168`,
   `src/SqlBranch.Core/Images/ImageVersions.cs:15` fixes the UTC format to
   `<name>@<yyyyMMddTHHmmssfffZ>`, and line 42 takes the clock or last + 1 ms.
   Line 67 reads `/pool/images/.ids/<name>` and line 55 writes it by temp file
   and rename. Removal leaves this directory outside the removed name.
   The contract forbids IDs as command image names at
   `openspec/changes/add-pool-format-upgrade/specs/images/spec.md:70`.
   Reuse allocation under serialization, preserve gaps on failure and history
   across prune/rm/reuse, and define publication order rather than `builtAt`.
   Import preserves source build time at
   `src/SqlBranch.Core/Images/ImageImporter.cs:283`.

5. **First-version publication already covers more sources than F4 refresh.**
   `docs/feature-drafts.md:165` covers backup/scripts replacement, and line
   173 covers import replacement. F4a already gives first versions to every
   source, including BACPAC:
   `openspec/changes/add-pool-format-upgrade/specs/images/spec.md:44`.
   The build and import call the existing publisher at
   `src/SqlBranch.Core/Images/ImageBuilder.cs:334` and
   `src/SqlBranch.Core/Images/ImageImporter.cs:289`.
   That publisher constructs only a one-entry `dir: "."` catalog:
   `src/SqlBranch.Core/Images/ImageVersions.cs:89`.
   Add later-version publication; do not call this helper unchanged and
   replace the old catalog's version list. Keep BACPAC replacement deferred,
   as `docs/feature-drafts.md:196` says.

6. **The uniqueness spec note is too narrow for the current baseline.**
   `docs/feature-drafts.md:185` names backup/scripts uniqueness, but the F4a
   requirement now covers build AND import with catalog-based existence:
   `openspec/changes/add-pool-format-upgrade/specs/images/spec.md:3`.
   Current refusals are at `src/SqlBranch.Core/Images/ImageBuilder.cs:291`
   and `src/SqlBranch.Core/Images/ImageImporter.cs:247`.
   The proposal should modify the merged requirement for explicit supported
   replacements while preserving plain-command refusals and corrupt-catalog
   handling. It must settle absent-name behavior and BACPAC exclusion too.

7. **Sealing and failure cleanup assume the name directory is new.**
   F4 promises an unchanged current image on failed build at
   `docs/feature-drafts.md:165`.
   `src/SqlBranch.Core/Images/ImageSealer.cs:34` creates the name directory,
   writes its manifest at line 64 and removes its owned directory at line 76.
   This is first-image machinery, not replacement staging. Also, a successful
   publication can be followed by a cleanup error in
   `src/SqlBranch.Core/Images/ImageBuilder.cs:277` and
   `src/SqlBranch.Core/Images/ImageImporter.cs:235`.
   The proposal needs owned per-version staging, an explicit commit point and
   accurate post-commit errors. “Every nonzero exit leaves current unchanged”
   is not supplied by the existing pipeline (inferred).

8. **Long build locks conflict with concurrent branch operations.**
   `docs/feature-drafts.md:192` asks that overnight builds not block branches;
   `docs/research/2026-11-19-image-refresh-facts.md:32` leaves fairness open.
   `src/SqlBranch.Core/Images/ImageBuilder.cs:235` holds the exclusive image
   lock through the build. Reset takes that lock shared at
   `src/SqlBranch.Core/Branches/BranchResetter.cs:73`; all acquisition SQL
   uses timeout zero at `src/SqlBranch.Core/Engine/EngineLocks.cs:45`.
   There is no separate catalog lock in that class. Attached branch SQL need
   not acquire these CLI locks (inferred), but new creates and resets conflict.
   F4 must define the new locking protocol and measure resource contention.
   F4a supplies session locks, not nonblocking multi-version publication.

9. **The wait setting and error codes already exist, but waits are incomplete.**
   F4's concurrency question at `docs/feature-drafts.md:192` and its earlier
   polling question at
   `docs/research/2026-11-19-image-refresh-facts.md:32` must build on
   `src/SqlBranch.Core/Configuration/Settings.cs:55` and line 71: default
   `10m`, `SQLBRANCH_PUBLISH_WAIT`, range 1-1440 minutes or 1-24 hours.
   `src/SqlBranch.Core/Output/ErrorCode.cs:125` already defines `catalog_busy`
   as exit 1 and line 128 defines `pool_upgrade_required` as exit 3.
   Upgrade polling exists at `src/SqlBranch.Core/Pools/PoolUpgrader.cs:181`.
   Removal still tries once at `src/SqlBranch.Core/Images/ImageRemover.cs:62`.
   Add publication/removal policy, not another setting or duplicate errors.
   Preserve the error order in
   `openspec/changes/add-pool-format-upgrade/specs/engine/spec.md:106`.

10. **Pinned creation and plain reset are already implemented.**
    `docs/feature-drafts.md:169` and line 170 describe them as F4 behavior.
    Creation records `ImageVersion` and `BaseKnown` at
    `src/SqlBranch.Core/Branches/BranchCreator.cs:220`.
    Reset resolves the recorded ID at
    `src/SqlBranch.Core/Branches/BranchResetter.cs:235` and refuses unknown
    or removed bases before cloning or dropping at line 223.
    `src/SqlBranch.Core/Branches/BranchRecord.cs:19` distinguishes pinned,
    known-but-removed, unknown and absent legacy fields.
    Reuse this foundation and prove it with two versions. Do not treat all
    null IDs as the same state. New F4 work is latest reset and outdated
    reporting, not replacing plain reset semantics.

11. **Latest reset needs a durable recovery target.**
    The short behavior at `docs/feature-drafts.md:175` omits failure rules.
    Existing reset prepares `next/`, drops, marks broken and attaches at
    `src/SqlBranch.Core/Branches/BranchResetter.cs:142`; it writes the new
    base only after attach at line 184. Its broken marker retains the old
    record at line 166. With a different target, a retry could therefore
    resolve the old base unless the design changes (inferred).
    Modify reset recovery explicitly. Say when the target is pinned, how
    prune protects it, and what plain retry does after an interrupted latest
    reset. Preserve prepare-before-drop, branch ownership and copy checks.

12. **Fixture resets already share the pinned core path.**
    Against `docs/feature-drafts.md:170`,
    `src/SqlBranch.Testing/FixtureHost.cs:87` calls `BranchResetter`.
    `openspec/changes/add-pool-format-upgrade/specs/test-fixtures/spec.md:3`
    already requires preserving name, connection string, expiry and labels.
    F4 should add refresh-under-running-fixture coverage, not rebuild the
    fixture reset API. Decide whether latest is CLI-only. The library clears
    its client pool before core reset at
    `src/SqlBranch.Testing/SqlBranchDatabase.cs:73`; do not confuse unchanged
    server-side branch data with a promise of no client-pool side effects.

13. **Legacy adoption is implemented, but assumes one current version.**
    The unconditional pinned-language sketch at `docs/feature-drafts.md:169`
    omits late 0.2.2-layout items. F4a defines them at
    `openspec/changes/add-pool-format-upgrade/design.md:91`.
    `src/SqlBranch.Core/Images/ImageAdoption.cs:62` adopts under a temporary
    exclusive lock, then rechecks after reacquiring shared access. It uses
    existing local ID allocation; reads never adopt.
    `src/SqlBranch.Core/Branches/BranchResetter.cs:209` resolves current for a
    legacy branch and line 214 rejects it unless its directory is `.` and
    its build time is old enough. After refresh, current can be nested while
    the correct top-level base still exists (inferred). F4 must bind legacy
    branches against the top-level entry or bind them before switching, with
    a safe pruning rule. Do not silently pin them to the new current version.

14. **In-flight format-1 work has a special publication path.**
    `docs/feature-drafts.md:181` names the upgrade prerequisite but does not
    describe this race. F4a explicitly allows new-name work during upgrade at
    `openspec/changes/add-pool-format-upgrade/design.md:74`.
    `src/SqlBranch.Core/Engine/PoolUpgradeGuard.cs:44` returns false during
    an unfinished upgrade, allowing an already-running first build/import to
    publish the legacy layout for later adoption. Reuse that compatibility
    path for ordinary work. Require replacement to start on finished format
    2; never use this fallback to overwrite a versioned name.

15. **Version listing needs new counts, not just another column.**
    `docs/feature-drafts.md:171` asks for each version's size and branch count.
    Current list already emits the current version and `catalogReadable` at
    `src/SqlBranch.Cli/Commands/ImageCommands.cs:530`, and has a VERSION column
    at line 505. But `src/SqlBranch.Core/Images/ImageCatalog.cs:233` counts
    branches by image name alone. The proposal must add per-ID counts and
    define legacy/unknown rows without changing ordinary name totals by
    accident. Branch listing already computes removed bases at
    `src/SqlBranch.Core/Branches/BranchLister.cs:177`; it has no outdated field
    in the entry construction at line 190. Add that separately from removed.

16. **Prune cannot reuse whole-name removal as version deletion.**
    `docs/feature-drafts.md:172` leaves storage and GC unspecified.
    `src/SqlBranch.Core/Images/ImageRemover.cs:106` renames the entire name
    directory and line 125 deletes it, returning all IDs at line 134.
    Its branch protection counts by name at line 98. The proposal needs
    per-version deletion, pin checks and retryable cleanup, especially for
    `dir: "."`. Keep whole-name rm semantics and its force warning distinct
    from prune, which promises to keep every pinned version.

17. **Export resolves current, but does not protect a long read.**
    F4's nightly export recipe is at `docs/feature-drafts.md:178`.
    `src/SqlBranch.Core/Images/ImageExporter.cs:118` resolves the catalog
    entry's manifest and directory, so current-version routing is already
    built. Export then streams at line 100 without an image application lock.
    Prune or rm can race that read (inferred). Define protection for the whole
    export and its wait interaction. Preserve the F3 archive format and local
    import IDs; refreshing is not a reason to put catalog or credentials into
    an archive. Decide how the recipe exports the version its own build made
    if another job publishes between build and export.

18. **D11-D14 supply recovery rules absent from the F4 sketch.**
    `docs/feature-drafts.md:164` through line 175 say nothing about corrupt
    metadata. Maintainer D11 at
    `openspec/changes/add-pool-format-upgrade/design.md:33` lists an unreadable
    catalog but blocks use; code does so at
    `src/SqlBranch.Core/Images/ImageCatalog.cs:201` and line 335.
    D12 at design line 37 prevents a format-1 fallback for corrupt credentials
    when format-2 content exists; code is at
    `src/SqlBranch.Core/Images/ImageCatalog.cs:156`.
    D13 at design line 35 permits broken-catalog removal during an unfinished
    upgrade; `src/SqlBranch.Core/Images/ImageRemover.cs:87` limits this to a
    dead upgrade, not a live one. Carry that narrower code rule forward and
    reconcile the broad wording. D14 at design line 39 leaves unreadable
    branch records untouched with a warning; code is at
    `src/SqlBranch.Core/Pools/PoolUpgrader.cs:239`.
    The proposal must preserve these rules in replace/list/prune/latest and
    explicitly decide what unknown pins prevent. F4a's general write-fence
    language has exceptions; do not copy it without them.

19. **Ordinary refresh leftovers need their own status ownership rules.**
    The crash question at
    `docs/research/2026-11-19-image-refresh-facts.md:33` remains broader than
    F4a's numbered D11 at
    `openspec/changes/add-pool-format-upgrade/design.md:115`.
    `src/SqlBranch.Core/Engine/UpgradeTemporaryFiles.cs:23` only classifies
    catalog, ID and branch temporary files as upgrade leftovers while an
    upgrade is unfinished. A finished format-2 pool's refresh debris needs
    separate handling (inferred). Define live publication detection, orphan
    version reporting and cleanup under locks. Do not treat every `.new`
    file or every unlisted directory as safe to delete.

20. **Some old “not verified” claims have dated evidence now.**
    `docs/research/2026-11-19-image-refresh-facts.md:33` leaves rename and
    session-lock behavior open, and line 42 says only 0.2.2 was examined.
    F4a reports directory and loop-xfs credential kill results at
    `docs/research/2026-11-24-pool-format-upgrade-facts.md:61` and line 95,
    process-kill lock release at line 122, and unknown-field compatibility
    at line 144. The same note records all three released package versions
    at line 346, and the stopped-engine 0.2.2 start check at line 394.
    Cite these as completed, with their limits at lines 91 and 138. They do
    not prove F4 catalog/file publication crash safety, fairness, power-loss
    durability or survival after version unlink. Keep those F4 checks open.
    Earlier “still not verified” rows in that note at line 285 are superseded
    by its later run results; do not carry them forward as fresh blockers.

21. **Old clients are not universally fenced out.**
    `docs/feature-drafts.md:145` broadly says old tools fail; the old refresh
    note points to old-client work at
    `docs/research/2026-11-19-image-refresh-facts.md:38`.
    The measured exception is list/export while the engine runs:
    `docs/research/2026-11-24-pool-format-upgrade-facts.md:379`.
    Stopped-engine correction is at line 445. F4a's proposal already warns
    that old readers see top-level files at
    `openspec/changes/add-pool-format-upgrade/proposal.md:53`.
    That proposal also says old clients do not list images first built after
    upgrade. Current first publication still uses `dir: "."` at
    `src/SqlBranch.Core/Images/ImageVersions.cs:90`, with top-level sealing at
    `src/SqlBranch.Core/Images/ImageSealer.cs:42`. Such first images can remain
    visible to old readers (inferred), unlike that proposal claim. Recheck
    this case and correct the future documentation.
    Once F4 publishes nested versions, stale export is possible while the
    first version is retained (inferred); behavior after pruning it needs a
    new run. The proposal and release docs must retain this limitation and
    the fixed credentials-error text, plus the fixture skip risk recorded at
    the pool-format facts note line 374. Do not claim new fencing of old
    list/export or all destructive commands such as teardown.

22. **Space and performance are still open, not covered by F4a measurements.**
    `docs/feature-drafts.md:190` and
    `docs/research/2026-11-19-image-refresh-facts.md:30` ask about peak space.
    `src/SqlBranch.Core/Pools/PoolFreeSpace.cs:44` checks a requested byte
    amount; it is not a reservation against concurrent growth.
    `src/SqlBranch.Core/Pools/PoolProvisioner.cs:139` enforces fixed pool size.
    The F4a create/dispose timings at
    `docs/research/2026-11-24-pool-format-upgrade-facts.md:292` do not measure
    a refresh workload. Keep phase-space, actual exhaustion and branch-load
    experiments in F4. Do not infer a slowdown bound or reclaimed physical
    bytes from manifest sizes or those fixture timings.

23. **The nightly documentation needs explicit replacement and latest steps.**
    `docs/feature-drafts.md:176` asks for four schedules and the full recipe.
    `docs/roadmap.md:128` still says import and reset without the new flags.
    Plain import refuses existing names at
    `src/SqlBranch.Core/Images/ImageImporter.cs:247`; plain reset pins at
    `src/SqlBranch.Core/Branches/BranchResetter.cs:235`.
    The proposer should call for `import --replace` and explicit
    `reset --latest`, with the one-time opt-in upgrade outside the scheduled
    job. Retain the permission to mark launchd/Task Scheduler unverified at
    `docs/research/2026-11-19-image-refresh-facts.md:34`. Carry forward real
    cloud release gates from `docs/roadmap.md:31`; archived F1/F3 does not
    mean those gates passed. Ship the shared CHANGELOG entry required by
    `openspec/changes/add-pool-format-upgrade/proposal.md:14`.

F4a already provides the opt-in format fence and resumable upgrade; format
read/recheck paths; the catalog model and current-version lookup; first-version
publication for all sources; UTC millisecond allocation and persistent `.ids`;
branch base records and pinned core/fixture resets; late-image adoption;
version fields and removed-base output; `publishWait` parsing and both error
codes; and the corruption/recovery rules above. F4 should extend these, with
multi-version publication, retention, concurrency and latest-reset guarantees.
