using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using SqlBranch.Core.Branches;
using SqlBranch.Core.Configuration;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Output;
using SqlBranch.Core.LogicalSources;
using SqlBranch.Core.Pools;
using SqlBranch.Core.Secrets;

namespace SqlBranch.Core.Images;

public enum ImageSource
{
    Backup,
    Scripts,

    /// <summary>A backup the engine reads from an <c>https://</c> or <c>s3://</c> URL (design D2).</summary>
    Url,

    /// <summary>The current state of a branch, for <c>branch snapshot</c>.</summary>
    Branch,
}

/// <summary>What <c>image build</c> is asked to do. The client has already checked the file.</summary>
/// <param name="Name">The image name, valid by <see cref="NameRules"/>.</param>
/// <param name="BackupHostPath">The backup on the client, as the user gave it (made absolute).</param>
/// <param name="BackupBytes">The backup's size on the client.</param>
/// <param name="EngineBackupPath">The backup's path in the engine when the user keeps it under the pool's import folder, else null and it is staged.</param>
/// <param name="BackupSet">The backup set to use, from 1.</param>
/// <param name="KeepRecoveryModel">Do not switch the database to SIMPLE.</param>
public sealed record ImageBuildRequest(
    string Name,
    string BackupHostPath,
    long BackupBytes,
    string? EngineBackupPath = null,
    int BackupSet = 1,
    bool KeepRecoveryModel = false)
{
    public IReadOnlyList<ImageScript> SourceScripts { get; init; } = [];
    public IReadOnlyList<ImageScript> PostScripts { get; init; } = [];
    public TimeSpan? ScriptTimeout { get; init; }
    public bool RunsScripts => SourceScripts.Count != 0 || PostScripts.Count != 0;

    /// <summary>The backup URL of a URL build; the engine reads it directly and nothing is staged.</summary>
    public BackupUrl? Url { get; init; }

    /// <summary>The storage secret of a URL build; it goes into one engine credential and nowhere else.</summary>
    public StorageSecrets? Secrets { get; init; }

    /// <summary>The branch a snapshot is made of; null for a build. Then there is no backup, no script and no replacement.</summary>
    public string? Branch { get; init; }

    /// <summary>The request of <c>branch snapshot</c>: the image keeps the recovery model the branch has.</summary>
    public static ImageBuildRequest Snapshot(string branch, string image) =>
        new(image, string.Empty, 0, KeepRecoveryModel: true) { Branch = branch };
}

/// <summary>A finished build.</summary>
/// <param name="Manifest">What was written to the pool.</param>
/// <param name="Mode">The pool's clone mode.</param>
public sealed record ImageBuildResult(ImageManifest Manifest, CloneMode Mode)
{
    /// <summary>The version ID of the published image on a format-2 pool; null on format 1.</summary>
    public string? Version { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<(string Name, TimeSpan Duration)> ScriptTimes { get; init; } = [];
}

/// <summary>A build that was cancelled and whose cleanup could not remove <see cref="Leftovers"/>.</summary>
public sealed class BuildCancelledException : OperationCanceledException
{
    public BuildCancelledException(IReadOnlyList<string> leftovers, CancellationToken token)
        : this($"The build was cancelled, but its cleanup could not remove {string.Join(" and ", leftovers)}. 'sqlbranch status' lists what is left.", leftovers, token)
    {
    }

    internal BuildCancelledException(string message, IReadOnlyList<string> leftovers, CancellationToken token)
        : base(message, token)
    {
        Leftovers = leftovers;
    }

    public IReadOnlyList<string> Leftovers { get; }
}

/// <summary>
/// Builds one image from a full backup as the ordered steps of design D4. Everything that
/// touches files runs inside the engine container; the client only copies the backup in.
/// Whatever the build created is removed when it fails, and the build folder is removed
/// when it succeeds too.
/// </summary>
public sealed partial class ImageBuilder
{
    private static readonly string[] SealSteps =
        ["post-scripts", "check-database", "recovery-model", "checkpoint", "detach", "rebuild-log", "seal", "manifest"];

    public static IReadOnlyList<string> StepNames(ImageSource source) => source switch
    {
        ImageSource.Backup => ["check-name", "check-backup-space", "stage", "inspect", "check-restore-space", "restore", .. SealSteps],
        ImageSource.Scripts => ["check-name", "check-scripts", "create-database", "run-scripts", .. SealSteps],
        ImageSource.Url => ["check-name", "check-source", "build-folder", "credential", "inspect", "check-restore-space", "restore", "drop-credential", .. SealSteps],
        ImageSource.Branch => ["check-name", "check-branch", "check-space", "build-folder", "clone", "attach", .. SealSteps],
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    /// <summary>The user and group of the engine inside its container; the files of an image belong to them.</summary>
    private const string EngineOwner = DirectoryPool.EngineOwner;

    private readonly IContainerRuntime _runtime;
    private readonly IEngineConnector _connector;
    private readonly SecretRedactor _redactor;
    private readonly string _engineName;
    private readonly TimeProvider _time;
    private readonly Func<string> _newId;

    public ImageBuilder(
        IContainerRuntime runtime,
        IEngineConnector connector,
        SecretRedactor redactor,
        string engineName = ContainerLabels.EngineName,
        TimeProvider? time = null,
        Func<string>? newId = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _engineName = engineName;
        _time = time ?? TimeProvider.System;
        _newId = newId ?? (() => Guid.NewGuid().ToString("N")[..12]);
    }

    /// <summary>Runs after each step with the step's name. A test throws here to fail a build at a chosen step.</summary>
    public Func<string, CancellationToken, Task>? AfterStep { get; init; }

    /// <summary>Gets one line for the user while the build runs, such as the wait for a credential name. It goes to standard error.</summary>
    public Action<string>? Progress { get; init; }

    /// <summary>How long a replacement waits for the exclusive catalog lock before publication.</summary>
    public TimeSpan PublishWait { get; init; } = SettingKeys.DefaultPublishWait;

    /// <summary>Waits between two tries for a credential lock. A test replaces it, so no test sleeps.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>How often a build that waits for a credential name tries again.</summary>
    public static readonly TimeSpan CredentialPoll = TimeSpan.FromSeconds(2);

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacters();

    /// <summary>The state of one build, kept so a failure can undo exactly what the build did.</summary>
    private sealed class State(ImageBuildRequest request, string id, bool replace = false)
    {
        /// <summary>The pool format read with the credentials: 1 or 2.</summary>
        public int PoolFormat { get; init; } = 1;

        /// <summary>The pool, so the format can be read again just before the image is published (design D6 step 2).</summary>
        public PoolLocation? Pool { get; init; }

        public ImageBuildRequest Request { get; } = request;

        public string Id { get; } = id;

        public string Database => ImagePaths.BuildDatabase(Id);

        public string BuildDirectory => ImagePaths.Build(Id);

        public bool Replace { get; } = replace;

        public string SealedDirectory => Replace ? BuildDirectory + "/sealed" : ImagePaths.Image(Request.Name);

        /// <summary>How far a replacement's publication got; the cleanup after it reads this.</summary>
        public ReplacementPublication Publication { get; } = new();

        /// <summary>The backup as the engine reads it.</summary>
        public string BackupPath { get; set; } = string.Empty;

        /// <summary>The copy of the backup this build staged and has not yet deleted.</summary>
        public string? StagedCopy { get; set; }

        /// <summary>The head file of the early size read, until it is deleted.</summary>
        public string? HeadFile { get; set; }

        /// <summary>The engine's <c>sa</c> password, for the second connection of the early size read.</summary>
        public string SaPassword { get; init; } = string.Empty;

        public IReadOnlyList<DatabaseTrigger> Triggers { get; set; } = [];

        public required EngineEndpoint Endpoint { get; init; }
        public string? LoginPassword { get; set; }
        public List<string> Warnings { get; } = [];
        public List<(string Name, TimeSpan Duration)> ScriptTimes { get; } = [];
        public long InitialLogBytes { get; set; }
        public string Broker { get; set; } = "disabled";

        public string BackupSha256 { get; set; } = string.Empty;

        public string EngineVersion { get; set; } = string.Empty;

        /// <summary>The engine container's image reference, as Docker reports it.</summary>
        public string EngineImage { get; set; } = string.Empty;

        public BackupInspection Inspection { get; set; } = null!;

        /// <summary>The build folder was made, so it is removed at the end.</summary>
        public bool BuildDirectoryCreated { get; set; }

        /// <summary>The temporary database may exist, so it is dropped on failure.</summary>
        public bool DatabaseMayExist { get; set; }

        /// <summary>The seal of this build; it knows whether this build made <c>/pool/images/&lt;name&gt;</c>, so only this build removes it on failure.</summary>
        public ImageSealer? Sealer { get; set; }

        /// <summary>The copy of a snapshot's files; cleanup sees that it has ended before the build folder goes.</summary>
        public SnapshotCopy? Copy { get; set; }

        public CloneMode? SnapshotMode { get; set; }

        public ImageParent? Parent { get; set; }

        public string? SnapshotCleanupNote { get; set; }

        /// <summary>The file name of the log of the branch a snapshot is made of; the image's log keeps it.</summary>
        public string? SourceLogFile { get; set; }

        /// <summary>Restored file name in the build folder, by logical name.</summary>
        public Dictionary<string, string> RestoredNames { get; } = new(StringComparer.Ordinal);

        public string OriginalRecoveryModel { get; set; } = string.Empty;

        public string SealedRecoveryModel { get; set; } = string.Empty;

        public IReadOnlyList<(string Logical, string Physical, string Type, long Bytes)> Sealed { get; set; } = [];

        public ImageManifest? Manifest { get; set; }

        /// <summary>The version ID published on a format-2 pool.</summary>
        public string? Version { get; set; }

        public BacpacProvenance? Bacpac { get; init; }
        public BacpacOwnership? Ownership { get; init; }
        public BacpacOperation? Operation { get; init; }

        /// <summary>Every step ran, so the image folder is the finished image and cleanup must keep it.</summary>
        public bool Succeeded { get; set; }

        /// <summary>The build holds the application lock of its credential name.</summary>
        public bool CredentialLockTaken { get; set; }

        /// <summary><c>CREATE CREDENTIAL</c> was sent, so a credential of the name may exist.</summary>
        public bool CredentialCreateSent { get; set; }

        /// <summary>The id and creation time of the credential this build made, read back after <c>CREATE</c>.</summary>
        public int? CredentialId { get; set; }

        public string? CredentialDate { get; set; }

        /// <summary>The credential is gone (dropped, or no longer the one this build made).</summary>
        public bool CredentialDropped { get; set; }

        /// <summary>A full marker is in the build folder and its credential still exists, so no cleanup may delete the marker.</summary>
        public bool MarkerMustStay => CredentialId is not null && !CredentialDropped;
    }

    /// <summary>Builds the image, or throws the first failure after undoing what the build did.</summary>
    public Task<ImageBuildResult> BuildAsync(FoundPool pool, int fallbackPort, ImageBuildRequest request, CancellationToken cancellationToken) =>
        BuildAsync(pool, fallbackPort, request, replace: false, cancellationToken);

    /// <summary>Builds the image, allowing a new version of an existing image on a format-2 pool when <paramref name="replace"/> is true.</summary>
    public async Task<ImageBuildResult> BuildAsync(
        FoundPool pool, int fallbackPort, ImageBuildRequest request, bool replace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(request);
        NameRules.ValidateImage(request.Name);
        if (request.Branch is not null)
        {
            NameRules.ValidateBranch(request.Branch);
        }

        var engine = pool.Engine ?? throw new SqlBranchException(ErrorCodes.NotInitialized,
            $"The pool {pool.Location} exists but the engine container does not. Run 'sqlbranch init' to create the engine again.");
        if (!engine.Running)
        {
            throw new SqlBranchException(ErrorCodes.EngineStopped, "The engine is stopped. Run 'sqlbranch engine start' to start it.");
        }

        var credentials = await EngineCredentials.ReadFileAsync(_runtime, engine.Image, pool.Location, cancellationToken).ConfigureAwait(false)
            ?? throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The engine credentials are missing from {pool.Location}. Run 'sqlbranch teardown --force' and 'sqlbranch init' to start again.");
        if (replace)
        {
            PoolUpgradeGuard.RequireFormat2(credentials);
        }

        var password = credentials.Password;
        _redactor.Register(password);

        await using var session = await _connector.ConnectKeptAsync(EngineEndpoint.Loopback(EngineStarter.PortOf(engine, fallbackPort)), password, cancellationToken).ConfigureAwait(false);
        await PoolUpgradeGuard.RequireWritableAsync(credentials, session, cancellationToken).ConfigureAwait(false);

        // Two builds of one name cannot both go on. The lock lasts as long as the session.
        if (replace)
        {
            // A replacement waits for a running prune, and meets a removal or another writer at once (design D6).
            await ImageWriterLocks.TakeForReplacementAsync(session, request.Name, PublishWait, Progress, _time,
                async token => PoolUpgradeGuard.RequireFormat2(await PoolUpgradeGuard.RecheckAsync(_runtime, _engineName, engine.Image, pool.Location, session, token).ConfigureAwait(false)),
                () => new SqlBranchException(ErrorCodes.ImageExists,
                    $"Another build or import of the image '{request.Name}' is running. Wait for it to finish, or choose another name."),
                cancellationToken).ConfigureAwait(false);
        }
        else if (!await EngineLocks.TryTakeAsync(session, EngineLocks.Image(request.Name), cancellationToken).ConfigureAwait(false))
        {
            throw new SqlBranchException(ErrorCodes.ImageExists,
                $"Another build of the image '{request.Name}' is running. Wait for it to finish, or choose another name.");
        }

        // A reset, a removal or another snapshot of the source meets this lock and fails at once (design D5).
        if (request.Branch is { } source && !await EngineLocks.TryTakeAsync(session, EngineLocks.Branch(source), cancellationToken).ConfigureAwait(false))
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"Another command is creating, resetting, removing or snapshotting the branch '{source}'. Wait for it to finish, then run the command again.");
        }

        // The format may have changed since the first read (design D8); act on what it is now.
        credentials = await PoolUpgradeGuard.RecheckAsync(_runtime, _engineName, engine.Image, pool.Location, session, cancellationToken).ConfigureAwait(false);

        if (replace)
        {
            PoolUpgradeGuard.RequireFormat2(credentials);
        }

        if (credentials.Format >= 2)
        {
            await ImageWriterLocks.MarkAsync(session, request.Name, ImageWriterKind.Build, cancellationToken).ConfigureAwait(false);
        }

        var state = new State(request, _newId(), replace) { PoolFormat = credentials.Format, SaPassword = password, Pool = pool.Location, EngineImage = engine.Image, Endpoint = EngineEndpoint.Loopback(EngineStarter.PortOf(engine, fallbackPort)) };
        // The build lock is what lets status tell a running build from a dead one.
        if (!await EngineLocks.TryTakeAsync(session, EngineLocks.Build(state.Id), cancellationToken).ConfigureAwait(false))
        {
            throw new SqlBranchException($"The build id {state.Id} is in use. Try again.");
        }

        Exception? failure = null;
        var cancelled = false;
        try
        {
            if (request.RunsScripts)
            {
                await CredentialsProtection.ProtectBeforeBuildSqlAsync(_runtime, _engineName, pool.Location, Progress, cancellationToken).ConfigureAwait(false);
            }

            await RunStepsAsync(session, state, cancellationToken).ConfigureAwait(false);
            state.Succeeded = true;
        }
#pragma warning disable CA1031 // Whatever failed, the build undoes what it did and then reports the failure itself.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ex;
            cancelled = cancellationToken.IsCancellationRequested;
        }

        if (request.Branch is not null && !cancelled && !cancellationToken.IsCancellationRequested && failure is not null &&
            await SnapshotSpaceFailureAsync(failure).ConfigureAwait(false) is { } spaceFailure && !cancellationToken.IsCancellationRequested)
        {
            failure = new SqlBranchException(ErrorCodes.PoolFull,
                $"{spaceFailure} during the snapshot of branch {request.Branch}: {failure.Message}", failure);
        }

        var (cleanupSession, cleanupProblem) = request.Branch is not null && failure is not null && state.DatabaseMayExist
            ? await ReconnectIfLostAsync(session, state).ConfigureAwait(false)
            : (null, null);
        await using var reconnected = cleanupSession;
        var leftovers = await CleanupAsync(reconnected ?? session, state, cleanupProblem).ConfigureAwait(false);
        if (failure is not null && state.Publication is { Published: true, Id: { } published } && !failure.Message.Contains(published, StringComparison.Ordinal))
        {
            // Past the catalog rename the version is published and stays current; the failure is reported as such, never as a plain cancel.
            failure = new SqlBranchException(ErrorCodes.OperationFailed,
                $"The version {published} of the image '{request.Name}' is published and stays current, but the build failed afterwards: " +
                (failure is OperationCanceledException ? "the command was cancelled." : failure.Message));
        }
        else if (failure is not null && cancelled && state.Publication is { Published: false, Unknown: false })
        {
            // Ctrl+C also reaches the engine and the docker client, so a step can fail in other ways than a cancel (design D9).
            // A Ctrl+C during the cleanup does not hide why the build failed.
            failure = request.Branch is null ? new OperationCanceledException(cancellationToken)
                // The message of a cancelled pause says whether writes go on; it is kept.
                : failure is OperationCanceledException && failure.Message.StartsWith(SnapshotCancelled, StringComparison.Ordinal) ? failure
                : new OperationCanceledException($"{SnapshotCancelled}, so no image was created. Writes to branch {request.Branch} go on.", failure, cancellationToken);
        }

        if (failure is not null)
        {
            var message = failure.Message + state.SnapshotCleanupNote;
            if (failure is OperationCanceledException && leftovers.Count > 0)
            {
                throw request.Branch is null
                    ? new BuildCancelledException(leftovers, cancellationToken)
                    : new BuildCancelledException(
                        $"{message} The cleanup could not remove {string.Join(" and ", leftovers)}. 'sqlbranch status' lists what is left.",
                        leftovers, cancellationToken);
            }

            if (leftovers.Count > 0 || state.SnapshotCleanupNote is not null)
            {
                // The build's own failure stays the headline; what the cleanup could not remove is added to it.
                var detail = leftovers.Count == 0
                    ? message
                    : $"{message} The cleanup could not remove {string.Join(" and ", leftovers)}. 'sqlbranch status' lists what is left.";
                if (failure is OperationCanceledException cancel)
                {
                    throw new OperationCanceledException(detail, cancel, cancel.CancellationToken);
                }

                throw new SqlBranchException(failure is SqlBranchException known ? known.Code : ErrorCodes.OperationFailed, detail);
            }

            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (leftovers.Count > 0)
        {
            throw new SqlBranchException(ErrorCodes.OperationFailed,
                $"The image '{request.Name}' was built{(state.Version is null ? string.Empty : $" and published as {state.Version}")}, but the build could not remove {string.Join(" and ", leftovers)}. 'sqlbranch status' lists what is left.");
        }

        // The image exists from here on, so a cancel must not end the command as if nothing had been built.
        var mode = state.SnapshotMode ?? await CloneProbe.ProbeInEngineAsync(_runtime, CancellationToken.None, _engineName).ConfigureAwait(false);
        return new ImageBuildResult(state.Manifest!, mode) { ScriptTimes = state.ScriptTimes, Warnings = state.Warnings, Version = state.Version };
    }

    private async Task RunStepsAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var request = state.Request;

        // Resolve the name under the writer reservation before staging anything.
        if (state.Replace)
        {
            var (catalog, legacy) = await ImageCatalog.ReadNameAsync(_runtime, _engineName, request.Name, cancellationToken).ConfigureAwait(false);
            if (legacy)
            {
                await ImageVersions.PublishAsync(_runtime, _engineName, request.Name, _time, cancellationToken).ConfigureAwait(false);
            }
            else if (catalog is not null)
            {
                // A temporary catalog a dead writer left; this writer holds the reservation (F4a D11).
                await ImageVersions.RemoveCatalogTemporaryAsync(_runtime, _engineName, request.Name, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (await ImageCatalog.NameExistsAsync(_runtime, _engineName, request.Name, state.PoolFormat, cancellationToken).ConfigureAwait(false))
        {
            throw new SqlBranchException(ErrorCodes.ImageExists, $"The image '{request.Name}' already exists. Remove it with 'sqlbranch image rm {request.Name}' or choose another name.");
        }

        await StepDoneAsync("check-name", cancellationToken).ConfigureAwait(false);

        if (request.RunsScripts)
        {
            await CheckGuestAsync(session, cancellationToken).ConfigureAwait(false);
        }

        // What dead builds left behind is removed by builds; a snapshot touches nothing but what it makes.
        if (request.Branch is null)
        {
            await CleanLeftoverLoginsAsync(session, state, cancellationToken).ConfigureAwait(false);
            await SweepCredentialsAsync(session, state, null, takeLock: true, cancellationToken).ConfigureAwait(false);
            await RemoveDeadStagedCopiesAsync(session, state, cancellationToken).ConfigureAwait(false);
        }

        if (request.Branch is not null)
        {
            await BuildSnapshotSourceAsync(session, state, cancellationToken).ConfigureAwait(false);
        }
        else if (request.Url is not null)
        {
            await BuildUrlSourceAsync(session, state, cancellationToken).ConfigureAwait(false);
        }
        else if (request.SourceScripts.Count == 0)
        {
            await BuildBackupSourceAsync(session, state, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await CreateScriptDatabaseAsync(session, state, cancellationToken).ConfigureAwait(false);
        }

        if (request.RunsScripts)
        {
            DatabaseTriggerCatalog.RequirePostScriptsAllowed(state.Triggers);
            await PrepareScriptLoginAsync(session, state, cancellationToken).ConfigureAwait(false);
            await RunScriptsAsync(state, cancellationToken).ConfigureAwait(false);
        }

        await FinishImageAsync(session, state, cancellationToken).ConfigureAwait(false);

        // The manifest is written last: an image exists once it has one.
        await WriteManifestAsync(state, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("manifest", cancellationToken).ConfigureAwait(false);

        if (state.Replace)
        {
            var credentials = await PoolUpgradeGuard.RecheckAsync(_runtime, _engineName, state.EngineImage, state.Pool!, session, cancellationToken).ConfigureAwait(false);
            PoolUpgradeGuard.RequireFormat2(credentials);
            state.Version = await new CatalogLocks(_time).WithExclusiveAsync(session, request.Name, PublishWait, Progress,
                token => ImageVersions.PublishReplacementAsync(_runtime, _engineName, request.Name, state.SealedDirectory, _time, state.Publication, token),
                cancellationToken).ConfigureAwait(false);
            await StepDoneAsync("catalog", cancellationToken).ConfigureAwait(false);
            return;
        }

        // On a finished format-2 pool the first version is published through the catalog, after the seal (design D3, D4). The format is
        // read again here: an upgrade may have started or finished since the build began, and an upgrade that is not finished leaves
        // the image in the format-1 layout for a later command to adopt (design D6 step 2, D7).
        if (state.Pool is { } pool && await PoolUpgradeGuard.PublishesThroughCatalogAsync(_runtime, _engineName, state.EngineImage, pool, cancellationToken).ConfigureAwait(false))
        {
            state.Version = await ImageVersions.PublishAsync(_runtime, _engineName, request.Name, _time, cancellationToken).ConfigureAwait(false);
            await StepDoneAsync("catalog", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task BuildBackupSourceAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var request = state.Request;
        // 2 and 3. Copy the backup in, after checking the room it needs, unless the user keeps it in the import folder.
        if (request.EngineBackupPath is { } imported)
        {
            await StepDoneAsync("check-backup-space", cancellationToken).ConfigureAwait(false);
            await MakeBuildFolderAsync(state, cancellationToken).ConfigureAwait(false);
            state.BackupPath = imported;
        }
        else
        {
            await StageBackupAsync(session, state, cancellationToken).ConfigureAwait(false);
        }

        var hash = await ShellAsync($"echo SQLBRANCH_SHA256=$(sha256sum {Quoting.Shell(state.BackupPath)} | cut -d' ' -f1)", "hashing the backup", cancellationToken).ConfigureAwait(false);
        state.BackupSha256 = ValueOf(hash, "SQLBRANCH_SHA256=") ?? throw new SqlBranchException("Could not compute the backup's SHA-256 inside the engine.");
        await StepDoneAsync("stage", cancellationToken).ConfigureAwait(false);

        // 4. What is in the backup. Only the engine reads it.
        (state.EngineVersion, _) = await EngineStarter.ReadVersionAsync(session, cancellationToken).ConfigureAwait(false);
        state.Inspection = await BackupInspector.InspectAsync(session, state.BackupPath, request.BackupSet, state.EngineVersion, cancellationToken, Path.GetFileName(request.BackupHostPath)).ConfigureAwait(false);
        await StepDoneAsync("inspect", cancellationToken).ConfigureAwait(false);

        // 5. Room for the restored files. A copy that is in the pool counts against the free space.
        await RequireRestoreSpaceAsync(state, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("check-restore-space", cancellationToken).ConfigureAwait(false);

        // 6. Restore under the temporary name with the files in the build folder. The copy goes at once: msdb now shows its
        // path to every login, so nothing is read from the restored database before it is gone.
        await RestoreAsync(session, state, cancellationToken).ConfigureAwait(false);
        await DeleteStagedCopyAsync(state).ConfigureAwait(false);
        state.Triggers = await DatabaseTriggerCatalog.ReadAsync(session, state.Database, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("restore", cancellationToken).ConfigureAwait(false);
    }

    private async Task FinishImageAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var request = state.Request;
        await StepDoneAsync("post-scripts", cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Logical, string Physical, string Type, long Bytes)>? restored = null;
        if (request.RunsScripts)
        {
            restored = await FreezeAndCheckAsync(session, state, cancellationToken).ConfigureAwait(false);
        }
        else if (request.Branch is not null)
        {
            // An attach turns Service Broker off, and the image is sealed that way.
            state.Broker = "disabled";
        }
        else
        {
            state.Broker = await session.ScalarAsync($"SELECT is_broker_enabled FROM sys.databases WHERE name={Quoting.Literal(state.Database)}", cancellationToken).ConfigureAwait(false) is true ? "enabled" : "disabled";
        }

        // 7. Record the recovery model, then SIMPLE so a branch's log stays small.
        if (state.OriginalRecoveryModel.Length == 0)
        {
            state.OriginalRecoveryModel = await ReadRecoveryModelAsync(session, state, cancellationToken).ConfigureAwait(false);
        }
        state.SealedRecoveryModel = state.OriginalRecoveryModel;
        await StepDoneAsync("check-database", cancellationToken).ConfigureAwait(false);
        if (!request.KeepRecoveryModel)
        {
            await session.ExecuteAsync($"ALTER DATABASE {Quoting.Identifier(state.Database)} SET RECOVERY SIMPLE;", cancellationToken).ConfigureAwait(false);
            state.SealedRecoveryModel = "SIMPLE";
        }

        await StepDoneAsync("recovery-model", cancellationToken).ConfigureAwait(false);

        // 8. Everything in the log is in the data files, so the detach is clean.
        await session.ExecuteAsync($"EXEC {Quoting.Identifier(state.Database)}.sys.sp_executesql N'CHECKPOINT';", cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("checkpoint", cancellationToken).ConfigureAwait(false);
        restored ??= await FilesAsync(session, state, cancellationToken).ConfigureAwait(false);

        if (state.Ownership is { } ownership)
        {
            await ownership.BeginSealAsync(state.Operation!, cancellationToken).ConfigureAwait(false);
        }
        await DetachAsync(session, state, cancellationToken).ConfigureAwait(false);
        if (state.Ownership is null)
        {
            await DropBuildLoginAsync(session, state, cancellationToken).ConfigureAwait(false);
        }
        await StepDoneAsync("detach", cancellationToken).ConfigureAwait(false);

        // 9. A new, minimal log, so that creating a branch does not rewrite the source's log.
        await RebuildLogAsync(session, state, restored, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("rebuild-log", cancellationToken).ConfigureAwait(false);

        // 10. Move the files into the image folder and make them read-only.
        await SealAsync(state, cancellationToken).ConfigureAwait(false);
        await StepDoneAsync("seal", cancellationToken).ConfigureAwait(false);

    }

    private static async Task<string> ReadRecoveryModelAsync(IEngineSession session, State state, CancellationToken token)
    {
        var recovery = await session.ScalarAsync("SELECT recovery_model_desc FROM sys.databases WHERE name = @n",
            new Dictionary<string, object?> { ["n"] = state.Database }, token).ConfigureAwait(false);
        return Convert.ToString(recovery, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private async Task StepDoneAsync(string step, CancellationToken cancellationToken)
    {
        if (AfterStep is { } hook)
        {
            await hook(step, cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- restore ----

    private static async Task RestoreAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var url = state.Request.Url;
        var parameters = new Dictionary<string, object?> { [BackupInspector.BackupParameter] = state.BackupPath };
        if (url is null)
        {
            parameters[BackupInspector.FileParameter] = state.Inspection.Set.Position;
        }
        var moves = new StringBuilder();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var file in state.Inspection.Files)
        {
            var name = UniqueFileName(file.PhysicalName, index, used);
            state.RestoredNames[file.LogicalName] = name;
            parameters[$"l{index}"] = file.LogicalName;
            parameters[$"p{index}"] = $"{state.BuildDirectory}/{name}";
            moves.Append(CultureInfo.InvariantCulture, $", MOVE @l{index} TO @p{index}");
            index++;
        }

        state.DatabaseMayExist = true;
        // A URL restore takes no FILE (set 1 only) and, for S3, names the region.
        var sql = url is null
            ? $"RESTORE DATABASE {Quoting.Identifier(state.Database)} FROM DISK = @bak WITH FILE = @file{moves}, STATS = 10;"
            : $"RESTORE DATABASE {Quoting.Identifier(state.Database)} FROM URL = @bak WITH {(moves.Length > 2 ? moves.ToString()[2..] + ", " : string.Empty)}STATS = 10{(BackupInspector.UrlOptions(url) is { Length: > 0 } options ? ", " + options : string.Empty)};";
        try
        {
            await session.ExecuteAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineSqlException ex)
        {
            throw BackupInspector.MapError(ex, state.BackupPath, BackupStage.Restore, state.EngineVersion, url);
        }
    }

    /// <summary>A file name that is safe in a shell and a path, the same name as in the backup where possible, and unique in the folder.</summary>
    public static string UniqueFileName(string physicalName, int index, HashSet<string> used)
    {
        var slash = Math.Max(physicalName.LastIndexOf('/'), physicalName.LastIndexOf('\\'));
        var baseName = UnsafeCharacters().Replace(physicalName[(slash + 1)..], "_").TrimStart('.');
        if (baseName.Length == 0)
        {
            baseName = $"file{index.ToString(CultureInfo.InvariantCulture)}";
        }

        if (baseName.Length > 100)
        {
            baseName = baseName[^100..];
        }

        var name = baseName;
        if (used.Add(name))
        {
            return name;
        }

        var prefix = index.ToString(CultureInfo.InvariantCulture);
        name = $"{prefix}_{baseName}";
        for (var attempt = 2; !used.Add(name); attempt++)
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{prefix}_{attempt}_{baseName}");
        }

        return name;
    }

    private static async Task<IReadOnlyList<(string Logical, string Physical, string Type, long Bytes)>> FilesAsync(
        IEngineSession session, State state, CancellationToken cancellationToken)
    {
        var rows = await session.QueryRowsAsync(
            "SELECT name, physical_name, type_desc, CAST(size AS bigint) * 8192 AS bytes FROM sys.master_files WHERE database_id = DB_ID(@n) ORDER BY file_id",
            new Dictionary<string, object?> { ["n"] = state.Database }, cancellationToken).ConfigureAwait(false);
        return
        [
            .. rows.Select(r => (
                Convert.ToString(r["name"], CultureInfo.InvariantCulture) ?? string.Empty,
                Convert.ToString(r["physical_name"], CultureInfo.InvariantCulture) ?? string.Empty,
                Convert.ToString(r["type_desc"], CultureInfo.InvariantCulture) ?? string.Empty,
                Convert.ToInt64(r["bytes"], CultureInfo.InvariantCulture))),
        ];
    }

    private static async Task DetachAsync(IEngineSession session, State state, CancellationToken cancellationToken)
    {
        await session.ExecuteAsync("EXEC master.sys.sp_detach_db @dbname = @n, @skipchecks = 'true';",
            new Dictionary<string, object?> { ["n"] = state.Database }, cancellationToken).ConfigureAwait(false);
        state.DatabaseMayExist = false;
    }

    // ---- the log ----

    private async Task RebuildLogAsync(
        IEngineSession session,
        State state,
        IReadOnlyList<(string Logical, string Physical, string Type, long Bytes)> restored,
        CancellationToken cancellationToken)
    {
        var data = restored.Where(f => f.Type != "LOG").ToList();
        var logs = restored.Where(f => f.Type == "LOG").ToList();
        if (logs.Count > 0)
        {
            if (state.Ownership is { } ownership)
            {
                await ownership.RemoveOriginalLogAsync(state.Operation!, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ShellAsync("rm -f " + string.Join(' ', logs.Select(l => Quoting.Shell(l.Physical))), "deleting the old log", cancellationToken).ConfigureAwait(false);
            }
        }

        // The data files are listed as they are; the engine writes a new log next to them.
        var files = string.Join(", ", data.Select(f => $"(FILENAME = {Quoting.Literal(f.Physical)})"));
        state.DatabaseMayExist = true;
        await session.ExecuteAsync($"CREATE DATABASE {Quoting.Identifier(state.Database)} ON {files} FOR ATTACH_REBUILD_LOG;", state.Ownership is null ? cancellationToken : CancellationToken.None).ConfigureAwait(false);

        if (state.Ownership is { } rebuiltOwner)
        {
            await rebuiltOwner.RecordRebuiltAsync(state.Operation!).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        var rebuilt = await FilesAsync(session, state, cancellationToken).ConfigureAwait(false);
        // The new log is named after the temporary database. Give it the name the source's log had.
        if (logs.Count > 0 && rebuilt.FirstOrDefault(f => f.Type == "LOG") is { } newLog && newLog.Logical != logs[0].Logical)
        {
            try
            {
                await session.ExecuteAsync(
                    $"ALTER DATABASE {Quoting.Identifier(state.Database)} MODIFY FILE (NAME = {Quoting.Identifier(newLog.Logical)}, NEWNAME = {Quoting.Identifier(logs[0].Logical)});",
                    cancellationToken).ConfigureAwait(false);
                rebuilt = await FilesAsync(session, state, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The name is cosmetic; keep the generated one rather than fail the build over it.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                // Intentionally empty.
            }
        }

        // The engine resets the recovery model of a database attached with a new log. The image keeps the model
        // the manifest records, so set it again; the value is one of three fixed words, never user input.
        if (state.SealedRecoveryModel is "FULL" or "BULK_LOGGED" or "SIMPLE")
        {
            await session.ExecuteAsync($"ALTER DATABASE {Quoting.Identifier(state.Database)} SET RECOVERY {state.SealedRecoveryModel};", cancellationToken).ConfigureAwait(false);
        }

        // Builds without scripts can retain imported ownership triggers. Leave those triggers untouched.
        if (state.Request.RunsScripts || (state.Ownership is not null &&
            !state.Triggers.Any(trigger => trigger.Enabled && trigger.HandlesOwnershipChange)))
        {
            // The change of owner fires ALTER_AUTHORIZATION_DATABASE triggers as sa. The restricted login
            // can no longer connect and the detach ended every session, so this final comparison also
            // catches triggers planted in the background before detach.
            await RequireTriggersUnchangedAsync(session, state, cancellationToken).ConfigureAwait(false);
            await session.ExecuteAsync($"ALTER AUTHORIZATION ON DATABASE::{Quoting.Identifier(state.Database)} TO [sa];", cancellationToken).ConfigureAwait(false);
        }
        if (state.Ownership is { } detachOwner)
        {
            await detachOwner.VerifyTargetAsync(state.Operation!, cancellationToken).ConfigureAwait(false);
        }
        await DetachAsync(session, state, cancellationToken).ConfigureAwait(false);
        state.Sealed = rebuilt;
    }

    // ---- seal ----

    private async Task SealAsync(State state, CancellationToken cancellationToken)
    {
        var name = state.Request.Name;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var final = new List<(string Logical, string FileName, string Type, long Bytes, string Source)>();
        var firstLogName = state.Inspection?.Files.FirstOrDefault(f => f.Type == "L") is { } log ? state.RestoredNames[log.LogicalName] : state.SourceLogFile;
        var index = 0;
        foreach (var file in state.Sealed)
        {
            var isLog = file.Type == "LOG";
            var fileName = isLog && firstLogName is not null && used.Add(firstLogName)
                ? firstLogName
                : UniqueFileName(file.Physical, index, used);
            final.Add((file.Logical, fileName, isLog ? "log" : "data", file.Bytes, file.Physical));
            index++;
        }

        var files = final.Select(f => new SealFile(f.Source, f.FileName)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        if (state.Ownership is { } ownership)
        {
            await ownership.StageImageAsync(state.Operation!, files, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            state.Sealer ??= new ImageSealer(_runtime, _engineName, state.SealedDirectory);
            await state.Sealer.SealAsync(files, cancellationToken).ConfigureAwait(false);
        }

        var manifest = new ImageManifest(
            ImageManifest.CurrentFormat,
            name,
            state.Inspection?.Set.DatabaseName ?? state.Request.Branch ?? name,
            state.EngineVersion,
            [.. final.Select(f => new ImageFile(f.Logical, f.FileName, f.Type, f.Bytes))],
            state.OriginalRecoveryModel,
            state.SealedRecoveryModel,
            state.Inspection?.LogBytes ?? state.InitialLogBytes,
            LogRebuilt: true,
            _time.GetUtcNow(),
            state.Inspection is null ? null : state.Request.Url?.BackupFile ?? Path.GetFileName(state.Request.BackupHostPath),
            state.Inspection is null || state.Request.Url is not null ? null : state.BackupSha256,
            new Dictionary<string, string>(),
            state.EngineImage) {
                DdlTriggers = state.Triggers.Select(t => t.Name).ToArray(),
                ServiceBroker = state.Broker,
                SourceType = state.Request.Branch is not null ? "branch" : state.Bacpac is not null ? "bacpac" : state.Inspection is null ? "scripts" : "backup",
                BacpacFile = state.Bacpac?.File,
                BacpacSha256 = state.Bacpac?.Sha256,
                BacpacUrl = state.Bacpac?.Url,
                BackupUrl = state.Inspection is null ? null : state.Request.Url?.Url,
                Scripts = state.Request.SourceScripts.Select(s => s.File).ToArray(),
                PostScripts = state.Request.PostScripts.Select(s => s.File).ToArray(),
                Parent = state.Parent,
            };
        state.Manifest = manifest;
    }

    private static Task WriteManifestAsync(State state, CancellationToken cancellationToken) =>
        state.Sealer!.WriteManifestAsync(state.Manifest!, cancellationToken);

    // ---- cleanup ----

    /// <summary>
    /// Removes what the build created: the staged backup, the temporary database, the build folder,
    /// and on failure the image folder this build made. Returns what it could not remove, each with the reason.
    /// </summary>
    private async Task<IReadOnlyList<string>> CleanupAsync(IEngineSession session, State state, string? cleanupProblem)
    {
        var problems = new List<string>();

        // A failed build may have filled the pool: free the reserve before any SQL, so master's log has room to grow.
        if (cleanupProblem is null && state.BuildDirectoryCreated && !state.Succeeded)
        {
            await FreeReserveAsync(state).ConfigureAwait(false);
        }

        // The credential goes first: whatever else stays behind, a secret must not.
        await DropCredentialInCleanupAsync(session, state, problems).ConfigureAwait(false);

        try
        {
            await DeleteStagedCopyAsync(state).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Reported with the build's result.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            problems.Add($"the staged backup of build {state.Id} ({ex.Message})");
        }

        if (state.HeadFile is { } head)
        {
            try
            {
                await StagingFolder.DeleteAsync(_runtime, _engineName, head, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Reported with a failed build; a build that works removes it next time.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (!state.Succeeded)
                {
                    problems.Add($"the backup head file of build {state.Id} ({ex.Message})");
                }
            }
        }

        if (cleanupProblem is not null)
        {
            problems.Add($"the temporary database {state.Database} and its build folder {state.BuildDirectory} ({cleanupProblem})");
        }
        else if (state.DatabaseMayExist)
        {
            try
            {
                var name = Quoting.Identifier(state.Database);
                var literal = Quoting.Literal(state.Database);
                if (state.LoginPassword is not null)
                {
                    await session.ExecuteAsync($"ALTER LOGIN {name} DISABLE", CancellationToken.None).ConfigureAwait(false);
                    await KillSessionsAsync(session, state, CancellationToken.None).ConfigureAwait(false);
                }
                await session.ExecuteAsync($"IF DB_ID({literal}) IS NOT NULL AND DATABASEPROPERTYEX({literal}, 'Status') = 'ONLINE' ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;", CancellationToken.None).ConfigureAwait(false);
                var files = state.Request.RunsScripts || state.Request.Branch is not null
                    ? await FilesAsync(session, state, CancellationToken.None).ConfigureAwait(false) : [];
                if (state.Request.Branch is not null && files.Count == 0 &&
                    await session.ScalarAsync("SELECT DB_ID(@n)", new Dictionary<string, object?> { ["n"] = state.Database }, CancellationToken.None).ConfigureAwait(false) is not (null or DBNull))
                {
                    throw new SqlBranchException("The database exists but its file list is empty, so its files could not be verified.");
                }

                var outside = files.Where(f => !InsideBuildDirectory(state, f.Physical)).Select(f => f.Physical).ToArray();
                if (outside.Length == 0)
                {
                    await session.ExecuteAsync($"IF DB_ID({literal}) IS NOT NULL DROP DATABASE {name};", CancellationToken.None).ConfigureAwait(false);
                    state.DatabaseMayExist = false;
                }
                else
                {
                    await DetachAsync(session, state, CancellationToken.None).ConfigureAwait(false);
                    if (state.Request.Branch is { } branch)
                    {
                        state.SnapshotCleanupNote = $" These files belong to branch {branch}, were not touched and must not be deleted: {string.Join(", ", outside)}.";
                    }
                    else
                    {
                        problems.Add($"outside files left in place: {string.Join(", ", outside)}");
                    }
                }
            }
#pragma warning disable CA1031 // A failed cleanup is reported with the build's result; it must not hide the build's own failure.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                problems.Add($"the temporary database {state.Database} and its build folder {state.BuildDirectory} ({ex.Message})");
            }
        }

        if (state.LoginPassword is not null)
        {
            try
            {
                await DropBuildLoginAsync(session, state, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"the build login {state.Database} ({ex.Message})");
            }
        }

        // After the exclusive catalog lock is released, and while the writer reservation is still held (design D5): a version folder
        // that the catalog never listed goes; a published replacement also clears older unlisted folders of the name.
        if (state.Publication is { Published: false, Unknown: false, UnpublishedPath: { } unpublished })
        {
            problems.AddRange(await ImageVersions.RemoveUnpublishedAsync(_runtime, _engineName, state.Request.Name, state.Publication.Id, unpublished).ConfigureAwait(false));
        }
        else if (state.Publication.Published)
        {
            problems.AddRange(await ImageVersions.RemoveUnlistedAsync(_runtime, _engineName, state.Request.Name).ConfigureAwait(false));
        }

        // The image folder is removed only after a failure, and only when this build made it.
        if (state.Sealer is { ImageDirectoryCreated: true } sealer && !state.Succeeded && !state.Publication.Published)
        {
            problems.AddRange(await sealer.RemoveCreatedAsync().ConfigureAwait(false));
        }

        if (state.BuildDirectoryCreated && !state.DatabaseMayExist && !state.Succeeded && state.Copy is { Started: true } copy &&
            !await copy.EnsureGoneAsync().ConfigureAwait(false))
        {
            problems.Add($"{state.BuildDirectory} (the copy into it could not be seen to have ended, so the folder was kept)");
        }
        else if (state.BuildDirectoryCreated && !state.DatabaseMayExist)
        {
            // A marker whose credential still exists stays, so that status lists it and the next build drops it.
            problems.AddRange(state.MarkerMustStay
                ? await TryRemoveAsync(state.BuildDirectory, keepMarker: true).ConfigureAwait(false)
                : await TryRemoveAsync(state.BuildDirectory).ConfigureAwait(false));
        }

        return problems;
    }

    private async Task FreeReserveAsync(State state)
    {
        try
        {
            await ShellAsync($"rm -f {Quoting.Shell(ImagePaths.BuildReserve(state.BuildDirectory))}", "freeing the build's space reserve", CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best effort: the build folder's own removal reports anything that stays.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private Task<IEnumerable<string>> TryRemoveAsync(string path, bool keepMarker = false) =>
        EngineShell.TryRemoveAsync(_runtime, _engineName, path, keepMarker);

    // ---- shell and space ----

    private Task<string> ShellAsync(string script, string what, CancellationToken cancellationToken) =>
        EngineShell.RunAsync(_runtime, _engineName, script, what, cancellationToken);

    private static string? ValueOf(string output, string prefix) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
}
