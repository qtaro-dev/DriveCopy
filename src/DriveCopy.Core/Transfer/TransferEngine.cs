using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Verification;

namespace DriveCopy.Core.Transfer;

/// <summary>
/// Orchestrates level-by-level parallel folder creation and a deadlock-free 3-stage bounded pipeline
/// (Stage 1: reserve quota + single-pass hashing download + download validation;
/// Stage 2: zero-copy stream slice resumable upload + upload uncertainty recovery;
/// Stage 3: independent parallel 3-point SHA-256 verification + transactional SQLite log + cleanup).
/// </summary>
public sealed class TransferEngine
{
    private sealed record PreparedUploadItem(
        TransferItemRecord FileRecord,
        DriveFileMetadata SourceBefore,
        string DestParentId,
        string DestName,
        QuotaReservationTicket Ticket,
        ComputedHashes LocalHashes,
        string DownloadStatusLabel,
        DateTimeOffset ItemStartedUtc,
        DateTimeOffset DownloadStartedUtc,
        DateTimeOffset DownloadEndedUtc,
        double DownloadDurationMs,
        double? AvgDownloadBps,
        double DownloadWaitMs);

    private sealed record UploadedVerificationItem(
        PreparedUploadItem Prepared,
        DriveFileMetadata UploadedMeta,
        string UploadStatusLabel,
        DateTimeOffset UploadStartedUtc,
        DateTimeOffset UploadEndedUtc,
        double UploadDurationMs,
        double? AvgUploadBps,
        double UploadWaitMs);

    private sealed record ItemLogTimings(
        DateTimeOffset? DownloadStartedUtc = null,
        DateTimeOffset? DownloadEndedUtc = null,
        double? DownloadDurationMs = null,
        double? AvgDownloadBps = null,
        DateTimeOffset? UploadStartedUtc = null,
        DateTimeOffset? UploadEndedUtc = null,
        double? UploadDurationMs = null,
        double? AvgUploadBps = null,
        DateTimeOffset? VerifyStartedUtc = null,
        DateTimeOffset? VerifyEndedUtc = null,
        double? VerifyDurationMs = null,
        double? TotalDurationMs = null,
        double? WaitDurationMs = null,
        double? DownloadWaitMs = null,
        double? UploadWaitMs = null,
        double? VerifyWaitMs = null,
        double? AvgVerifyBps = null);

    private readonly IGoogleDriveClient _sourceClient;
    private readonly IGoogleDriveClient _destClient;
    private readonly TempQuotaManager _quotaManager;
    private readonly IHashVerificationService _verifier;
    private readonly ISecretStore? _secretStore;
    private readonly SqliteJobRepository? _repository;
    private readonly Func<TransferItemRecord, CancellationToken, Task>? _onItemPersistedAsync;
    private readonly AdaptiveConcurrencyController? _externalConcurrencyController;

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _pauseGate = new(1, 1);
    private volatile bool _isPaused;
    private CancellationTokenSource? _activeCts;
    private TransferProgressTracker? _activeTracker;

    public TransferEngine(
        IGoogleDriveClient sourceClient,
        IGoogleDriveClient destClient,
        TempQuotaManager quotaManager,
        IHashVerificationService? verifier = null,
        Func<TransferItemRecord, CancellationToken, Task>? onItemPersistedAsync = null,
        ISecretStore? secretStore = null,
        SqliteJobRepository? repository = null,
        AdaptiveConcurrencyController? concurrencyController = null)
    {
        _sourceClient = sourceClient ?? throw new ArgumentNullException(nameof(sourceClient));
        _destClient = destClient ?? throw new ArgumentNullException(nameof(destClient));
        _quotaManager = quotaManager ?? throw new ArgumentNullException(nameof(quotaManager));
        _verifier = verifier ?? new HashVerificationService();
        _onItemPersistedAsync = onItemPersistedAsync;
        _secretStore = secretStore;
        _repository = repository;
        _externalConcurrencyController = concurrencyController;
    }

    public bool IsPaused => _isPaused;

    public void Pause()
    {
        lock (_stateLock)
        {
            if (_isPaused)
            {
                return;
            }

            _isPaused = true;
            _activeTracker?.PauseTimer();
            if (_pauseGate.CurrentCount > 0)
            {
                _pauseGate.Wait(0);
            }
        }
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (!_isPaused)
            {
                return;
            }

            _isPaused = false;
            _activeTracker?.ResumeTimer();
            if (_pauseGate.CurrentCount == 0)
            {
                _pauseGate.Release();
            }
        }
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _activeCts;
        }

        cts?.Cancel();
        Resume();
    }

    public Task<TransferExecutionResult> ExecuteAsync(
        ScanSummary scanSummary,
        string destinationParentFolderId,
        TransferOptions? options = null,
        IProgress<TransferProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scanSummary);
        if (string.IsNullOrWhiteSpace(destinationParentFolderId))
        {
            throw new ArgumentException("Destination parent folder ID must not be empty.", nameof(destinationParentFolderId));
        }

        var destInfo = new ResolvedFolderInfo(
            destinationParentFolderId,
            destinationParentFolderId,
            destinationParentFolderId,
            new DriveFileMetadata { Id = destinationParentFolderId, Name = destinationParentFolderId, MimeType = DriveFileMetadata.FolderMimeType });

        return ExecuteAndPersistAsync(scanSummary, destInfo, options, progress, cancellationToken);
    }

    public async Task<TransferExecutionResult> ExecuteAndPersistAsync(
        ScanSummary scanSummary,
        ResolvedFolderInfo destinationRoot,
        TransferOptions? options = null,
        IProgress<TransferProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scanSummary);
        ArgumentNullException.ThrowIfNull(destinationRoot);

        var effectiveOptions = ValidateOptions(options ?? new TransferOptions());

        var records = scanSummary.Items
            .Select(item =>
            {
                if (item.Kind == ItemTransferKind.ScanFailed)
                {
                    return new TransferItemRecord
                    {
                        Item = item,
                        State = TransferItemState.Failed,
                        HoldReason = item.HoldReason,
                        ErrorMessage = item.HoldReason
                    };
                }

                return new TransferItemRecord
                {
                    Item = item,
                    State = item.IsHold ? TransferItemState.OnHold : TransferItemState.Pending,
                    HoldReason = item.HoldReason
                };
            })
            .ToList();

        if (_repository is not null)
        {
            await _repository.MarkSupersededRunningJobsCancelledAsync(
                scanSummary.SourceRoot.Id,
                destinationRoot.Id,
                effectiveOptions.JobId,
                cancellationToken).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var persistedJob = new PersistedJobRecord(
                JobId: effectiveOptions.JobId,
                SourceFolderId: scanSummary.SourceRoot.Id,
                SourceFolderName: scanSummary.SourceRoot.Name,
                SourceFolderPath: scanSummary.SourceRoot.FullPath,
                DestParentId: destinationRoot.Id,
                DestFolderName: destinationRoot.Name,
                DestFolderPath: destinationRoot.FullPath,
                TempDir: _quotaManager.WorkspaceDirectory,
                MaxQuotaBytes: _quotaManager.MaxQuotaBytes,
                MaxParallelism: effectiveOptions.MaxParallelism,
                OversizePolicy: effectiveOptions.OversizePolicy,
                ConflictPolicy: effectiveOptions.ConflictPolicy,
                Status: JobStatus.Running,
                CreatedAtUtc: now,
                UpdatedAtUtc: now,
                DownloadParallelism: effectiveOptions.EffectiveDownloadParallelism,
                UploadParallelism: effectiveOptions.EffectiveUploadParallelism,
                VerifyParallelism: effectiveOptions.EffectiveVerifyParallelism);

            var persistedItems = records
                .Select(r => PersistedJobItemRecord.FromTransferItemRecord(effectiveOptions.JobId, r))
                .ToList();

            await _repository.CreateJobWithItemsAsync(persistedJob, persistedItems, cancellationToken).ConfigureAwait(false);

            foreach (var nonTransferable in records.Where(r => r.State is TransferItemState.OnHold or TransferItemState.Failed))
            {
                var statusLabel = nonTransferable.State == TransferItemState.Failed
                    ? CoreStrings.LogStatusFailed
                    : CoreStrings.LogStatusOnHold;

                await PersistItemAndLogAsync(
                    effectiveOptions.JobId,
                    nonTransferable,
                    CoreStrings.LogStatusSkipped,
                    CoreStrings.LogStatusSkipped,
                    statusLabel,
                    new ItemLogTimings(),
                    effectiveOptions,
                    concurrency: null,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return await RunRecordsAsync(
            records,
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal),
            destinationRoot.Id,
            effectiveOptions,
            isResuming: false,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TransferExecutionResult> ResumeJobAsync(
        string jobId,
        TransferOptions? overrideOptions = null,
        IProgress<TransferProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_repository is null)
        {
            throw new InvalidOperationException("SqliteJobRepository is required to resume a persisted job.");
        }

        var job = await _repository.GetJobAsync(jobId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(CoreStrings.Format(CoreStrings.JobNotFound, jobId));

        var persistedItems = await _repository.GetJobItemsAsync(jobId, cancellationToken).ConfigureAwait(false);

        var options = ValidateOptions(overrideOptions ?? new TransferOptions
        {
            JobId = job.JobId,
            MaxParallelism = job.MaxParallelism,
            DownloadParallelism = job.DownloadParallelism,
            UploadParallelism = job.UploadParallelism,
            VerifyParallelism = job.VerifyParallelism,
            OversizePolicy = job.OversizePolicy,
            ConflictPolicy = job.ConflictPolicy
        });

        var records = persistedItems.Select(p => p.ToTransferItemRecord()).ToList();
        var folderMap = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        foreach (var rec in records)
        {
            if (rec.Item.Kind == ItemTransferKind.Folder &&
                rec.State == TransferItemState.Verified &&
                !string.IsNullOrWhiteSpace(rec.DestinationId))
            {
                folderMap[rec.Item.Metadata.Id] = rec.DestinationId;
            }
            else if (rec.Item.Kind == ItemTransferKind.ScanFailed)
            {
                rec.State = TransferItemState.Failed;
            }
            else if (rec.State is TransferItemState.InProgress or TransferItemState.Failed or TransferItemState.Cancelled)
            {
                rec.State = TransferItemState.Pending;
                rec.ErrorMessage = null;
                rec.HoldReason = null;
            }
        }

        await _repository.UpdateJobStatusAsync(job.JobId, JobStatus.Running, cancellationToken).ConfigureAwait(false);

        return await RunRecordsAsync(
            records,
            folderMap,
            job.DestParentId,
            options,
            isResuming: true,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TransferExecutionResult> RetryFailedAsync(
        TransferExecutionResult previousResult,
        string destinationParentFolderId,
        TransferOptions? options = null,
        IProgress<TransferProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previousResult);
        var effectiveOptions = ValidateOptions(options ?? new TransferOptions { JobId = previousResult.JobId });

        var records = previousResult.Records.ToList();
        foreach (var rec in records)
        {
            if (rec.Item.Kind == ItemTransferKind.ScanFailed)
            {
                rec.State = TransferItemState.Failed;
                continue;
            }

            if (rec.State is TransferItemState.Failed or TransferItemState.Cancelled or TransferItemState.InProgress)
            {
                rec.State = TransferItemState.Pending;
                rec.ErrorMessage = null;
                rec.HoldReason = null;
            }
        }

        if (_repository is not null)
        {
            await _repository.UpdateJobStatusAsync(effectiveOptions.JobId, JobStatus.Running, cancellationToken).ConfigureAwait(false);
        }

        var folderMap = new ConcurrentDictionary<string, string>(previousResult.FolderIdMap, StringComparer.Ordinal);
        return await RunRecordsAsync(
            records,
            folderMap,
            destinationParentFolderId,
            effectiveOptions,
            isResuming: true,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TransferExecutionResult> RunRecordsAsync(
        List<TransferItemRecord> records,
        ConcurrentDictionary<string, string> folderIdMap,
        string destinationParentFolderId,
        TransferOptions options,
        bool isResuming,
        IProgress<TransferProgressSnapshot>? progress,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var ownsConcurrency = _externalConcurrencyController is null;
        var concurrency = _externalConcurrencyController ?? new AdaptiveConcurrencyController(
            options.EffectiveDownloadParallelism,
            options.EffectiveUploadParallelism,
            options.EffectiveVerifyParallelism);

        concurrency.AttachCoordinator((_sourceClient as GoogleDriveApiClient)?.RateLimitCoordinator);
        concurrency.AttachCoordinator((_destClient as GoogleDriveApiClient)?.RateLimitCoordinator);

        var tracker = new TransferProgressTracker(records, _quotaManager, progress, options, concurrency);

        lock (_stateLock)
        {
            _activeCts = linkedCts;
            _activeTracker = tracker;
            if (_isPaused)
            {
                tracker.PauseTimer();
            }
        }

        var ct = linkedCts.Token;
        var existingNamesCache = new ConcurrentDictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var parentLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        var wasCancelled = false;

        try
        {
            tracker.ReportNow();

            // 1. Folder creation phase: level-by-level (Depth ascending), bounded parallelism per depth level
            await CreateFoldersByDepthAsync(
                records,
                folderIdMap,
                destinationParentFolderId,
                existingNamesCache,
                parentLocks,
                options,
                isResuming,
                concurrency,
                tracker,
                ct).ConfigureAwait(false);

            // 2. File pipeline phase: independent 3-stage bounded pipeline (Download -> Upload -> Verify)
            var pendingFiles = records
                .Where(r => r.Item.Kind == ItemTransferKind.BinaryFile && r.State == TransferItemState.Pending)
                .ToList();

            if (pendingFiles.Count > 0)
            {
                await RunThreeStageFilePipelineAsync(
                    pendingFiles,
                    folderIdMap,
                    existingNamesCache,
                    parentLocks,
                    options,
                    isResuming,
                    concurrency,
                    tracker,
                    ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            foreach (var rec in records.Where(r => r.State is TransferItemState.Pending or TransferItemState.InProgress))
            {
                rec.State = TransferItemState.Cancelled;
                rec.ErrorMessage = CoreStrings.TransferCancelled;
                rec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistItemStateOnlyAsync(options.JobId, rec, CancellationToken.None).ConfigureAwait(false);
                tracker.CompleteItem(rec, forceReport: false);
            }
        }
        finally
        {
            foreach (var sem in parentLocks.Values)
            {
                sem.Dispose();
            }

            lock (_stateLock)
            {
                _activeCts = null;
                _activeTracker = null;
            }
        }

        var audit = JobCompletionAuditor.Audit(records, folderIdMap, wasCancelled);
        var isFullyVerified = audit.Outcome == JobCompletionOutcome.CompleteSuccess;

        if (isFullyVerified)
        {
            _quotaManager.CleanupJobTempFiles(options.JobId);
        }

        tracker.ReportNow();

        if (ownsConcurrency)
        {
            concurrency.Dispose();
        }

        if (_repository is not null)
        {
            var finalJobStatus = wasCancelled
                ? JobStatus.Cancelled
                : isFullyVerified
                    ? JobStatus.CompletedVerified
                    : JobStatus.CompletedWithIssues;
            await _repository.UpdateJobStatusAsync(options.JobId, finalJobStatus, CancellationToken.None).ConfigureAwait(false);
        }

        return new TransferExecutionResult(
            options.JobId,
            isFullyVerified,
            wasCancelled,
            records,
            folderIdMap,
            audit.SummaryMessage,
            audit);
    }

    private async Task CreateFoldersByDepthAsync(
        List<TransferItemRecord> records,
        ConcurrentDictionary<string, string> folderIdMap,
        string destinationParentFolderId,
        ConcurrentDictionary<string, HashSet<string>> existingNamesCache,
        ConcurrentDictionary<string, SemaphoreSlim> parentLocks,
        TransferOptions options,
        bool isResuming,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var depthGroups = records
            .Where(r => r.Item.Kind == ItemTransferKind.Folder && r.State == TransferItemState.Pending)
            .GroupBy(r => r.Item.Depth)
            .OrderBy(g => g.Key)
            .ToList();

        var folderConcurrency = Math.Min(Math.Max(options.EffectiveUploadParallelism, options.MaxParallelism), 4);

        foreach (var group in depthGroups)
        {
            await WaitIfPausedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var groupItems = group.ToList();
            if (groupItems.Count == 1 || folderConcurrency == 1)
            {
                foreach (var folderRec in groupItems)
                {
                    await WaitIfPausedAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    await ProcessSingleFolderAsync(
                        folderRec,
                        folderIdMap,
                        destinationParentFolderId,
                        existingNamesCache,
                        parentLocks,
                        options,
                        isResuming,
                        concurrency,
                        tracker,
                        ct).ConfigureAwait(false);
                }
            }
            else
            {
                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = folderConcurrency,
                    CancellationToken = ct
                };

                await Parallel.ForEachAsync(groupItems, parallelOpts, async (folderRec, token) =>
                {
                    await WaitIfPausedAsync(token).ConfigureAwait(false);
                    await ProcessSingleFolderAsync(
                        folderRec,
                        folderIdMap,
                        destinationParentFolderId,
                        existingNamesCache,
                        parentLocks,
                        options,
                        isResuming,
                        concurrency,
                        tracker,
                        token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessSingleFolderAsync(
        TransferItemRecord folderRec,
        ConcurrentDictionary<string, string> folderIdMap,
        string destinationParentFolderId,
        ConcurrentDictionary<string, HashSet<string>> existingNamesCache,
        ConcurrentDictionary<string, SemaphoreSlim> parentLocks,
        TransferOptions options,
        bool isResuming,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var folderStarted = DateTimeOffset.UtcNow;
        try
        {
            string destParentId;
            if (folderRec.Item.Depth == 0)
            {
                destParentId = destinationParentFolderId;
            }
            else if (!folderIdMap.TryGetValue(folderRec.Item.SourceParentId, out destParentId!))
            {
                folderRec.State = TransferItemState.Failed;
                folderRec.ErrorMessage = CoreStrings.Format(CoreStrings.FolderNotFound, folderRec.Item.SourceParentId);
                folderRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistItemAndLogAsync(
                    options.JobId,
                    folderRec,
                    CoreStrings.LogStatusSkipped,
                    CoreStrings.LogStatusFailed,
                    CoreStrings.LogStatusFailed,
                    new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - folderStarted).TotalMilliseconds),
                    options,
                    concurrency,
                    CancellationToken.None).ConfigureAwait(false);
                tracker.CompleteItem(folderRec);
                return;
            }

            if (isResuming)
            {
                var existingJobFolder = await FindExistingJobItemOnDestinationAsync(
                    destParentId,
                    options.JobId,
                    folderRec.Item.Metadata.Id,
                    folderRec.DestinationId,
                    ct).ConfigureAwait(false);

                if (existingJobFolder is not null && existingJobFolder.IsFolder)
                {
                    folderIdMap[folderRec.Item.Metadata.Id] = existingJobFolder.Id;
                    folderRec.DestinationId = existingJobFolder.Id;
                    folderRec.DestinationName = existingJobFolder.Name;
                    folderRec.State = TransferItemState.Verified;
                    folderRec.UpdatedAtUtc = DateTimeOffset.UtcNow;

                    var parentLock = parentLocks.GetOrAdd(destParentId, _ => new SemaphoreSlim(1, 1));
                    await parentLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var names = await LoadExistingChildNamesUnlockedAsync(destParentId, existingNamesCache, ct).ConfigureAwait(false);
                        names.Add(existingJobFolder.Name);
                    }
                    finally
                    {
                        parentLock.Release();
                    }

                    await PersistItemAndLogAsync(
                        options.JobId,
                        folderRec,
                        CoreStrings.LogStatusDeduplicated,
                        CoreStrings.LogStatusDeduplicated,
                        CoreStrings.LogStatusCompleted,
                        new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - folderStarted).TotalMilliseconds),
                        options,
                        concurrency,
                        ct).ConfigureAwait(false);
                    tracker.CompleteItem(folderRec);
                    return;
                }
            }

            string? resolvedName;
            var pLock = parentLocks.GetOrAdd(destParentId, _ => new SemaphoreSlim(1, 1));
            await pLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var existingNames = await LoadExistingChildNamesUnlockedAsync(destParentId, existingNamesCache, ct).ConfigureAwait(false);
                resolvedName = ResolveDestinationName(
                    folderRec.Item.Metadata.Name,
                    folderRec.Item.Metadata.Id,
                    isFolder: true,
                    existingNames,
                    options.ConflictPolicy,
                    out var conflictHoldReason);

                if (conflictHoldReason is not null)
                {
                    folderRec.State = TransferItemState.OnHold;
                    folderRec.HoldReason = conflictHoldReason;
                    folderRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await PersistItemAndLogAsync(
                        options.JobId,
                        folderRec,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusOnHold,
                        new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - folderStarted).TotalMilliseconds),
                        options,
                        concurrency,
                        ct).ConfigureAwait(false);
                    tracker.CompleteItem(folderRec);
                    return;
                }

                existingNames.Add(resolvedName!);
            }
            finally
            {
                pLock.Release();
            }

            folderRec.State = TransferItemState.InProgress;
            var appProps = DriveAppPropertiesHelper.CreateForFolder(options.JobId, folderRec.Item.Metadata.Id);

            var createdFolder = await _destClient.CreateFolderAsync(
                resolvedName!,
                destParentId,
                appProps,
                ct).ConfigureAwait(false);

            // Newly created folder starts empty: pre-seed cache so we avoid a wasted files.list call later
            existingNamesCache.TryAdd(createdFolder.Id, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            folderIdMap[folderRec.Item.Metadata.Id] = createdFolder.Id;

            folderRec.DestinationId = createdFolder.Id;
            folderRec.DestinationName = createdFolder.Name;
            folderRec.State = TransferItemState.Verified;
            folderRec.UpdatedAtUtc = DateTimeOffset.UtcNow;

            await PersistItemAndLogAsync(
                options.JobId,
                folderRec,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusCompleted,
                CoreStrings.LogStatusCompleted,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - folderStarted).TotalMilliseconds),
                options,
                concurrency,
                ct).ConfigureAwait(false);
            tracker.CompleteItem(folderRec);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LocalFileSkipException skipEx)
        {
            folderRec.State = TransferItemState.Failed;
            folderRec.ErrorMessage = skipEx.Message;
            folderRec.HoldReason = skipEx.Message;
            folderRec.RetryCount++;
            folderRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistItemAndLogAsync(
                options.JobId,
                folderRec,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusSkipped,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - folderStarted).TotalMilliseconds),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);
            tracker.CompleteItem(folderRec);
        }
        catch (Exception ex)
        {
            folderRec.State = TransferItemState.Failed;
            folderRec.ErrorMessage = SecretRedactor.RedactException(ex);
            folderRec.RetryCount++;
            folderRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistItemAndLogAsync(
                options.JobId,
                folderRec,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusFailed,
                CoreStrings.LogStatusFailed,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - folderStarted).TotalMilliseconds),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);
            tracker.CompleteItem(folderRec);
        }
    }

    private async Task RunThreeStageFilePipelineAsync(
        List<TransferItemRecord> pendingFiles,
        ConcurrentDictionary<string, string> folderIdMap,
        ConcurrentDictionary<string, HashSet<string>> existingNamesCache,
        ConcurrentDictionary<string, SemaphoreSlim> parentLocks,
        TransferOptions options,
        bool isResuming,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var downloadQueue = new ConcurrentQueue<TransferItemRecord>(pendingFiles);
        var uploadChannel = Channel.CreateBounded<PreparedUploadItem>(new BoundedChannelOptions(Math.Max(2, options.EffectiveUploadParallelism * 2))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false
        });
        var verifyChannel = Channel.CreateBounded<UploadedVerificationItem>(new BoundedChannelOptions(Math.Max(2, options.EffectiveVerifyParallelism * 2))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false
        });

        var verifiedGuard = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        // Stage 1: Download & local SHA-256/MD5 validation workers
        var stage1Workers = Enumerable.Range(0, options.EffectiveDownloadParallelism).Select(_ => Task.Run(async () =>
        {
            while (downloadQueue.TryDequeue(out var fileRec))
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var prepared = await RunStage1DownloadAndValidateAsync(
                    fileRec,
                    folderIdMap,
                    existingNamesCache,
                    parentLocks,
                    options,
                    isResuming,
                    concurrency,
                    tracker,
                    ct).ConfigureAwait(false);

                if (prepared is null)
                {
                    continue;
                }

                try
                {
                    await uploadChannel.Writer.WriteAsync(prepared, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Preserve downloaded temp file on cancel/abort so resume can reuse it
                    prepared.Ticket.Dispose();
                    throw;
                }
            }
        }, ct)).ToArray();

        // Stage 2: Resumable upload workers (immediately pass uploaded items to Stage 3)
        var stage2Workers = Enumerable.Range(0, options.EffectiveUploadParallelism).Select(_ => Task.Run(async () =>
        {
            await foreach (var prepared in uploadChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var uploaded = await RunStage2UploadWithRecoveryAsync(
                    prepared,
                    options,
                    concurrency,
                    tracker,
                    ct).ConfigureAwait(false);

                if (uploaded is null)
                {
                    continue;
                }

                try
                {
                    await verifyChannel.Writer.WriteAsync(uploaded, ct).ConfigureAwait(false);
                }
                catch
                {
                    uploaded.Prepared.Ticket.Dispose();
                    throw;
                }
            }
        }, ct)).ToArray();

        // Stage 3: Independent parallel 3-point verification + SQLite commit + temp cleanup workers
        var stage3Workers = Enumerable.Range(0, options.EffectiveVerifyParallelism).Select(_ => Task.Run(async () =>
        {
            await foreach (var uploaded in verifyChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (!verifiedGuard.TryAdd(uploaded.Prepared.FileRecord.Item.Metadata.Id, 0))
                {
                    uploaded.Prepared.Ticket.Dispose();
                    continue;
                }

                await RunStage3VerifyPersistCleanupAsync(
                    uploaded,
                    options,
                    concurrency,
                    tracker,
                    ct).ConfigureAwait(false);
            }
        }, ct)).ToArray();

        var stage1Completion = Task.WhenAll(stage1Workers).ContinueWith(t =>
        {
            uploadChannel.Writer.TryComplete(t.IsFaulted ? t.Exception?.GetBaseException() : null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var stage2Completion = Task.WhenAll(stage2Workers).ContinueWith(t =>
        {
            verifyChannel.Writer.TryComplete(t.IsFaulted ? t.Exception?.GetBaseException() : null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            await Task.WhenAll(stage1Completion, stage2Completion, Task.WhenAll(stage3Workers)).ConfigureAwait(false);
        }
        finally
        {
            uploadChannel.Writer.TryComplete();
            verifyChannel.Writer.TryComplete();

            while (uploadChannel.Reader.TryRead(out var leftoverUpload))
            {
                leftoverUpload.Ticket.Dispose();
                if (leftoverUpload.FileRecord.State is TransferItemState.InProgress or TransferItemState.Pending)
                {
                    leftoverUpload.FileRecord.State = TransferItemState.Cancelled;
                    leftoverUpload.FileRecord.ErrorMessage = CoreStrings.TransferCancelled;
                    leftoverUpload.FileRecord.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await PersistItemStateOnlyAsync(options.JobId, leftoverUpload.FileRecord, CancellationToken.None).ConfigureAwait(false);
                    tracker.CompleteItem(leftoverUpload.FileRecord);
                }
            }

            while (verifyChannel.Reader.TryRead(out var leftoverVerify))
            {
                leftoverVerify.Prepared.Ticket.Dispose();
                if (leftoverVerify.Prepared.FileRecord.State is TransferItemState.InProgress or TransferItemState.Pending)
                {
                    leftoverVerify.Prepared.FileRecord.State = TransferItemState.Cancelled;
                    leftoverVerify.Prepared.FileRecord.ErrorMessage = CoreStrings.TransferCancelled;
                    leftoverVerify.Prepared.FileRecord.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await PersistItemStateOnlyAsync(options.JobId, leftoverVerify.Prepared.FileRecord, CancellationToken.None).ConfigureAwait(false);
                    tracker.CompleteItem(leftoverVerify.Prepared.FileRecord);
                }
            }
        }
    }

    private async Task<PreparedUploadItem?> RunStage1DownloadAndValidateAsync(
        TransferItemRecord fileRec,
        ConcurrentDictionary<string, string> folderIdMap,
        ConcurrentDictionary<string, HashSet<string>> existingNamesCache,
        ConcurrentDictionary<string, SemaphoreSlim> parentLocks,
        TransferOptions options,
        bool isResuming,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var itemStarted = DateTimeOffset.UtcNow;

        if (!folderIdMap.TryGetValue(fileRec.Item.SourceParentId, out var destParentId))
        {
            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = CoreStrings.Format(CoreStrings.FolderNotFound, fileRec.Item.SourceParentId);
            fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                CoreStrings.LogStatusFailed,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusFailed,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);
            tracker.CompleteItem(fileRec);
            return null;
        }

        var sourceId = fileRec.Item.Metadata.Id;
        QuotaReservationTicket? ticket = null;

        try
        {
            // Step 1: Deduplication check on resume or retry
            if (isResuming || !string.IsNullOrWhiteSpace(fileRec.DestinationId) || !string.IsNullOrWhiteSpace(fileRec.EncryptedUploadSessionKey))
            {
                var existingDest = await FindExistingJobItemOnDestinationAsync(
                    destParentId,
                    options.JobId,
                    sourceId,
                    fileRec.DestinationId,
                    ct).ConfigureAwait(false);

                if (existingDest is not null && !existingDest.IsFolder)
                {
                    var verStart = DateTimeOffset.UtcNow;
                    tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDestination, 0);
                    var sourceLatest = await _sourceClient.GetFileMetadataAsync(sourceId, ct).ConfigureAwait(false);

                    if (HashVerificationService.HasSourceChanged(fileRec.Item.Metadata, sourceLatest))
                    {
                        fileRec.State = TransferItemState.OnHold;
                        fileRec.HoldReason = CoreStrings.VerificationSourceModified;
                        fileRec.ErrorMessage = CoreStrings.VerificationSourceModified;
                        fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        await PersistItemAndLogAsync(
                            options.JobId,
                            fileRec,
                            CoreStrings.LogStatusDeduplicated,
                            CoreStrings.LogStatusDeduplicated,
                            CoreStrings.LogStatusOnHold,
                            new ItemLogTimings(
                                VerifyStartedUtc: verStart,
                                VerifyEndedUtc: DateTimeOffset.UtcNow,
                                VerifyDurationMs: (DateTimeOffset.UtcNow - verStart).TotalMilliseconds,
                                TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                            options,
                            concurrency,
                            ct).ConfigureAwait(false);
                        tracker.CompleteItem(fileRec);
                        return null;
                    }

                    var hashesForDedupe = await ResolveHashesForExistingDestinationAsync(fileRec, sourceLatest, ct).ConfigureAwait(false);
                    if (hashesForDedupe is not null)
                    {
                        var dedupeVerification = await _verifier.VerifyThreePointAsync(
                            fileRec.Item.Metadata,
                            sourceLatest,
                            hashesForDedupe,
                            existingDest,
                            streamSourceToSinkAsync: (id, sink, token) => _sourceClient.DownloadToStreamAsync(id, sink, cancellationToken: token),
                            streamDestinationToSinkAsync: (id, sink, token) => _destClient.DownloadToStreamAsync(id, sink, cancellationToken: token),
                            cancellationToken: ct).ConfigureAwait(false);

                        var verEnd = DateTimeOffset.UtcNow;
                        if (dedupeVerification.IsVerified)
                        {
                            fileRec.DestinationId = existingDest.Id;
                            fileRec.DestinationName = existingDest.Name;
                            fileRec.AlgorithmUsed = dedupeVerification.AlgorithmUsed;
                            fileRec.LocalSha256 = hashesForDedupe.Sha256Hex;
                            fileRec.LocalMd5 = hashesForDedupe.Md5Hex;
                            fileRec.RemoteChecksum = dedupeVerification.ActualChecksum;
                            fileRec.State = TransferItemState.Verified;
                            fileRec.ErrorMessage = null;
                            fileRec.UpdatedAtUtc = verEnd;

                            var dedupeVerMs = Math.Max(0, (verEnd - verStart).TotalMilliseconds);
                            double? dedupeVerBps = dedupeVerMs > 0 && hashesForDedupe.ByteCount > 0
                                ? hashesForDedupe.ByteCount / (dedupeVerMs / 1000.0)
                                : null;

                            await PersistItemAndLogAsync(
                                options.JobId,
                                fileRec,
                                CoreStrings.LogStatusDeduplicated,
                                CoreStrings.LogStatusDeduplicated,
                                CoreStrings.LogStatusCompleted,
                                new ItemLogTimings(
                                    VerifyStartedUtc: verStart,
                                    VerifyEndedUtc: verEnd,
                                    VerifyDurationMs: dedupeVerMs,
                                    TotalDurationMs: (verEnd - itemStarted).TotalMilliseconds,
                                    AvgVerifyBps: dedupeVerBps),
                                options,
                                concurrency,
                                CancellationToken.None).ConfigureAwait(false);

                            await CleanupSessionAndTempAfterVerifyAsync(options.JobId, fileRec, ticket: null, CancellationToken.None).ConfigureAwait(false);
                            tracker.CompleteItem(fileRec);
                            return null;
                        }
                    }
                }
            }

            // Step 1b: Resolve destination name safely under per-parent lock
            string? resolvedDestName;
            var pLock = parentLocks.GetOrAdd(destParentId, _ => new SemaphoreSlim(1, 1));
            await pLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var existingNames = await LoadExistingChildNamesUnlockedAsync(destParentId, existingNamesCache, ct).ConfigureAwait(false);
                resolvedDestName = ResolveDestinationName(
                    fileRec.Item.Metadata.Name,
                    sourceId,
                    isFolder: false,
                    existingNames,
                    options.ConflictPolicy,
                    out var holdReason);

                if (holdReason is not null)
                {
                    fileRec.State = TransferItemState.OnHold;
                    fileRec.HoldReason = holdReason;
                    fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await PersistItemAndLogAsync(
                        options.JobId,
                        fileRec,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusOnHold,
                        new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                        options,
                        concurrency,
                        ct).ConfigureAwait(false);
                    tracker.CompleteItem(fileRec);
                    return null;
                }

                existingNames.Add(resolvedDestName!);
            }
            finally
            {
                pLock.Release();
            }

            var fileSize = fileRec.Item.Metadata.Size!.Value;
            fileRec.State = TransferItemState.InProgress;
            fileRec.DestinationName = resolvedDestName;

            // Avoid redundant pre-download GetFileMetadataAsync on fresh scan; always re-fetch on resume
            DriveFileMetadata sourceBefore;
            if (isResuming)
            {
                sourceBefore = await _sourceClient.GetFileMetadataAsync(sourceId, ct).ConfigureAwait(false);
                if (HashVerificationService.HasSourceChanged(fileRec.Item.Metadata, sourceBefore))
                {
                    fileRec.State = TransferItemState.OnHold;
                    fileRec.HoldReason = CoreStrings.VerificationSourceModified;
                    fileRec.ErrorMessage = CoreStrings.VerificationSourceModified;
                    fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await PersistItemAndLogAsync(
                        options.JobId,
                        fileRec,
                        CoreStrings.LogStatusFailed,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusOnHold,
                        new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                        options,
                        concurrency,
                        ct).ConfigureAwait(false);
                    tracker.CompleteItem(fileRec);
                    return null;
                }
            }
            else
            {
                sourceBefore = fileRec.Item.Metadata;
            }

            // Oversized files (> MaxQuotaBytes) are either held or streamed chunk-by-chunk
            if (fileSize > _quotaManager.MaxQuotaBytes)
            {
                if (options.OversizePolicy == OversizeFilePolicy.Hold)
                {
                    fileRec.State = TransferItemState.OnHold;
                    fileRec.HoldReason = CoreStrings.HoldReasonExceedsTempLimit;
                    fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await PersistItemAndLogAsync(
                        options.JobId,
                        fileRec,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusOnHold,
                        new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                        options,
                        concurrency,
                        ct).ConfigureAwait(false);
                    tracker.CompleteItem(fileRec);
                    return null;
                }

                await TransferOversizedChunkedAsync(
                    fileRec,
                    sourceBefore,
                    destParentId,
                    resolvedDestName!,
                    options,
                    itemStarted,
                    concurrency,
                    tracker,
                    ct).ConfigureAwait(false);
                return null;
            }

            // Step 2: Quota reservation + Single-pass hashing download (or reuse intact existing temp file)
            var waitStart = DateTimeOffset.UtcNow;
            var downloadStatusLabel = CoreStrings.LogStatusCompleted;
            ComputedHashes? localHashes = null;

            var candidateTempPath = !string.IsNullOrWhiteSpace(fileRec.TempFilePath)
                ? fileRec.TempFilePath
                : _quotaManager.BuildSafeTempFilePath(options.JobId, sourceBefore.Id);

            ticket = _quotaManager.TryAcquireExistingTempFile(candidateTempPath, fileSize);
            if (ticket is null && _quotaManager.FileExists(candidateTempPath))
            {
                _quotaManager.DeleteOwnedTempFileIfExists(candidateTempPath);
            }

            DateTimeOffset dlStart;
            DateTimeOffset dlEnd;
            double dlWaitMs = 0;

            if (ticket is not null)
            {
                dlStart = DateTimeOffset.UtcNow;
                tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDownload, 0);
                ComputedHashes candidateHashes;
                await using (var existingReadStream = _quotaManager.OpenReadStream(ticket.TempFilePath))
                {
                    candidateHashes = await _verifier.ComputeHashesAsync(existingReadStream, ct).ConfigureAwait(false);
                }

                if (IsLocalHashValidForSource(sourceBefore, candidateHashes, fileRec.LocalSha256))
                {
                    localHashes = candidateHashes;
                    downloadStatusLabel = CoreStrings.LogStatusReusedTemp;
                    dlEnd = DateTimeOffset.UtcNow;
                    tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Downloading, fileSize);
                }
                else
                {
                    ticket.MarkVerifiedAndDelete();
                    ticket = null;
                    dlStart = default;
                    dlEnd = default;
                }
            }
            else
            {
                dlStart = default;
                dlEnd = default;
            }

            if (ticket is null)
            {
                tracker.StartOrUpdateStage(fileRec.Item, TransferStage.WaitingQuota, 0);
                ticket = await _quotaManager.WaitAndReserveAsync(
                    options.JobId,
                    sourceBefore.Id,
                    fileSize,
                    cancellationToken: ct).ConfigureAwait(false);

                using var dlLease = await concurrency.AcquireAsync(PipelineStage.Download, ct).ConfigureAwait(false);

                dlStart = DateTimeOffset.UtcNow;
                dlWaitMs = Math.Max(0, (dlStart - waitStart).TotalMilliseconds);
                fileRec.TempFilePath = ticket.TempFilePath;
                tracker.StartOrUpdateStage(
                    fileRec.Item,
                    TransferStage.Downloading,
                    0,
                    isRetryingOrThrottled: concurrency.IsThrottlingActive);

                var dlProgress = new SynchronousProgress<long>(bytes =>
                    tracker.StartOrUpdateStage(
                        fileRec.Item,
                        TransferStage.Downloading,
                        bytes,
                        isRetryingOrThrottled: concurrency.IsThrottlingActive));

                await using (var quotaStream = _quotaManager.OpenQuotaEnforcingWriteStream(ticket))
                await using (var hashingWrite = _verifier.CreateHashingWriteStream(quotaStream, leaveOpen: false))
                {
                    await _sourceClient.DownloadToStreamAsync(
                        sourceBefore.Id,
                        hashingWrite.Stream,
                        bytesDownloadedProgress: dlProgress,
                        cancellationToken: ct).ConfigureAwait(false);

                    await hashingWrite.Stream.FlushAsync(ct).ConfigureAwait(false);
                    localHashes = hashingWrite.GetComputedHashes();
                }

                concurrency.ReportSuccess(PipelineStage.Download);
                dlEnd = DateTimeOffset.UtcNow;
                tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Downloading, fileSize);
            }

            // Step 3: Download validation BEFORE Stage 2 upload
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDownload, 0);
            ValidateDownloadedHashesBeforeUpload(sourceBefore, localHashes!);
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDownload, fileSize);

            fileRec.TempFilePath = ticket.TempFilePath;
            fileRec.LocalSha256 = localHashes!.Sha256Hex;
            fileRec.LocalMd5 = localHashes.Md5Hex;

            var dlMs = Math.Max(0, (dlEnd - dlStart).TotalMilliseconds);
            double? avgDlBps = dlMs > 0 && fileSize > 0 ? fileSize / (dlMs / 1000.0) : null;

            return new PreparedUploadItem(
                FileRecord: fileRec,
                SourceBefore: sourceBefore,
                DestParentId: destParentId,
                DestName: resolvedDestName!,
                Ticket: ticket,
                LocalHashes: localHashes,
                DownloadStatusLabel: downloadStatusLabel,
                ItemStartedUtc: itemStarted,
                DownloadStartedUtc: dlStart,
                DownloadEndedUtc: dlEnd,
                DownloadDurationMs: dlMs,
                AvgDownloadBps: avgDlBps,
                DownloadWaitMs: dlWaitMs);
        }
        catch (OperationCanceledException)
        {
            ticket?.Dispose();
            throw;
        }
        catch (LocalFileSkipException skipEx)
        {
            ticket?.Dispose();
            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = skipEx.Message;
            fileRec.HoldReason = skipEx.Message;
            fileRec.RetryCount++;
            fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusSkipped,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);
            tracker.CompleteItem(fileRec);
            return null;
        }
        catch (Exception ex)
        {
            ticket?.Dispose();
            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = SecretRedactor.RedactException(ex);
            fileRec.RetryCount++;
            fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                CoreStrings.LogStatusFailed,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusFailed,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStarted).TotalMilliseconds),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);
            tracker.CompleteItem(fileRec);
            return null;
        }
    }

    private async Task<UploadedVerificationItem?> RunStage2UploadWithRecoveryAsync(
        PreparedUploadItem prepared,
        TransferOptions options,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var fileRec = prepared.FileRecord;
        var sourceBefore = prepared.SourceBefore;
        var fileSize = sourceBefore.Size!.Value;
        var ticket = prepared.Ticket;
        var uploadStatusLabel = CoreStrings.LogStatusCompleted;

        var ulWaitStart = DateTimeOffset.UtcNow;
        DateTimeOffset? ulStart = null;
        DateTimeOffset? ulEnd = null;
        double ulWaitMs = 0;

        try
        {
            using var ulLease = await concurrency.AcquireAsync(PipelineStage.Upload, ct).ConfigureAwait(false);

            ulStart = DateTimeOffset.UtcNow;
            ulWaitMs = Math.Max(0, (ulStart.Value - ulWaitStart).TotalMilliseconds);
            tracker.StartOrUpdateStage(
                fileRec.Item,
                TransferStage.Uploading,
                0,
                isRetryingOrThrottled: concurrency.IsThrottlingActive);

            Uri? sessionUri = null;
            long startOffset = 0;
            DriveFileMetadata? uploadedMeta = null;

            if (!string.IsNullOrWhiteSpace(fileRec.EncryptedUploadSessionKey) && _secretStore is not null)
            {
                var savedUriStr = await _secretStore.LoadSecretAsync(fileRec.EncryptedUploadSessionKey, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(savedUriStr) && Uri.TryCreate(savedUriStr, UriKind.Absolute, out var savedUri))
                {
                    try
                    {
                        var queryStatus = await _destClient.QueryUploadSessionAsync(savedUri, fileSize, ct).ConfigureAwait(false);
                        if (queryStatus.IsCompleted && queryStatus.CompletedFile is not null)
                        {
                            uploadedMeta = queryStatus.CompletedFile;
                            uploadStatusLabel = CoreStrings.LogStatusResumedUpload;
                        }
                        else if (queryStatus.BytesCommitted <= fileSize)
                        {
                            sessionUri = savedUri;
                            startOffset = queryStatus.BytesCommitted;
                            uploadStatusLabel = CoreStrings.LogStatusResumedUpload;
                        }
                    }
                    catch (DriveApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    {
                        sessionUri = null;
                    }
                }
            }

            if (uploadedMeta is null)
            {
                if (sessionUri is null)
                {
                    var appProps = DriveAppPropertiesHelper.CreateForFile(options.JobId, sourceBefore.Id, sourceBefore.ModifiedTime);
                    sessionUri = await _destClient.InitiateResumableUploadAsync(
                        prepared.DestName,
                        prepared.DestParentId,
                        sourceBefore.MimeType,
                        fileSize,
                        appProps,
                        ct).ConfigureAwait(false);

                    // Skip DPAPI session file I/O when file fits in a single chunk (appProperties already deduplicates)
                    if (_secretStore is not null && fileSize > options.UploadChunkSizeBytes)
                    {
                        var sessionKey = BuildUploadSessionSecretKey(options.JobId, sourceBefore.Id);
                        await _secretStore.SaveSecretAsync(sessionKey, sessionUri.AbsoluteUri, ct).ConfigureAwait(false);
                        fileRec.EncryptedUploadSessionKey = sessionKey;
                        fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        await PersistItemStateOnlyAsync(options.JobId, fileRec, ct).ConfigureAwait(false);
                    }
                }

                try
                {
                    uploadedMeta = await UploadFromLocalFileStreamAsync(
                        sessionUri,
                        ticket.TempFilePath,
                        startOffset,
                        fileSize,
                        options.UploadChunkSizeBytes,
                        bytesUploaded => tracker.StartOrUpdateStage(
                            fileRec.Item,
                            TransferStage.Uploading,
                            bytesUploaded,
                            isRetryingOrThrottled: concurrency.IsThrottlingActive),
                        ct).ConfigureAwait(false);
                }
                catch (Exception uploadEx) when (
                    options.EnableInlineUncertainUploadRecovery &&
                    !ct.IsCancellationRequested &&
                    (uploadEx is HttpRequestException or TimeoutException ||
                     (uploadEx is DriveApiException dae && !dae.IsPermanent)))
                {
                    // Upload result uncertainty recovery: query the active upload session and destination appProperties before failing
                    uploadedMeta = await TryRecoverUncertainUploadAsync(
                        sessionUri,
                        prepared,
                        options,
                        fileSize,
                        tracker,
                        ct).ConfigureAwait(false);

                    if (uploadedMeta is null)
                    {
                        throw;
                    }

                    uploadStatusLabel = CoreStrings.LogStatusResumedUpload;
                }
            }

            concurrency.ReportSuccess(PipelineStage.Upload);
            ulEnd = DateTimeOffset.UtcNow;
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Uploading, fileSize);

            var ulMs = Math.Max(0, (ulEnd.Value - ulStart.Value).TotalMilliseconds);
            double? avgUlBps = ulMs > 0 && fileSize > 0 ? fileSize / (ulMs / 1000.0) : null;

            return new UploadedVerificationItem(
                Prepared: prepared,
                UploadedMeta: uploadedMeta,
                UploadStatusLabel: uploadStatusLabel,
                UploadStartedUtc: ulStart.Value,
                UploadEndedUtc: ulEnd.Value,
                UploadDurationMs: ulMs,
                AvgUploadBps: avgUlBps,
                UploadWaitMs: ulWaitMs);
        }
        catch (OperationCanceledException)
        {
            ticket.Dispose();
            throw;
        }
        catch (LocalFileSkipException skipEx)
        {
            var now = DateTimeOffset.UtcNow;
            double? ulMs = ulStart.HasValue ? Math.Max(0, ((ulEnd ?? now) - ulStart.Value).TotalMilliseconds) : null;
            var totMs = Math.Max(0, (now - prepared.ItemStartedUtc).TotalMilliseconds);

            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = skipEx.Message;
            fileRec.HoldReason = skipEx.Message;
            fileRec.RetryCount++;
            fileRec.UpdatedAtUtc = now;

            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                prepared.DownloadStatusLabel,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusSkipped,
                new ItemLogTimings(
                    DownloadStartedUtc: prepared.DownloadStartedUtc,
                    DownloadEndedUtc: prepared.DownloadEndedUtc,
                    DownloadDurationMs: prepared.DownloadDurationMs,
                    AvgDownloadBps: prepared.AvgDownloadBps,
                    UploadStartedUtc: ulStart,
                    UploadEndedUtc: ulEnd ?? (ulStart.HasValue ? now : null),
                    UploadDurationMs: ulMs,
                    TotalDurationMs: totMs,
                    WaitDurationMs: prepared.DownloadWaitMs + ulWaitMs,
                    DownloadWaitMs: prepared.DownloadWaitMs,
                    UploadWaitMs: ulWaitMs),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);

            ticket.Dispose();
            tracker.CompleteItem(fileRec);
            return null;
        }
        catch (Exception ex)
        {
            var now = DateTimeOffset.UtcNow;
            double? ulMs = ulStart.HasValue ? Math.Max(0, ((ulEnd ?? now) - ulStart.Value).TotalMilliseconds) : null;
            var totMs = Math.Max(0, (now - prepared.ItemStartedUtc).TotalMilliseconds);

            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = SecretRedactor.RedactException(ex);
            fileRec.RetryCount++;
            fileRec.UpdatedAtUtc = now;

            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                prepared.DownloadStatusLabel,
                CoreStrings.LogStatusFailed,
                CoreStrings.LogStatusFailed,
                new ItemLogTimings(
                    DownloadStartedUtc: prepared.DownloadStartedUtc,
                    DownloadEndedUtc: prepared.DownloadEndedUtc,
                    DownloadDurationMs: prepared.DownloadDurationMs,
                    AvgDownloadBps: prepared.AvgDownloadBps,
                    UploadStartedUtc: ulStart,
                    UploadEndedUtc: ulEnd ?? (ulStart.HasValue ? now : null),
                    UploadDurationMs: ulMs,
                    TotalDurationMs: totMs,
                    WaitDurationMs: prepared.DownloadWaitMs + ulWaitMs,
                    DownloadWaitMs: prepared.DownloadWaitMs,
                    UploadWaitMs: ulWaitMs),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);

            ticket.Dispose();
            tracker.CompleteItem(fileRec);
            return null;
        }
    }

    private async Task<DriveFileMetadata?> TryRecoverUncertainUploadAsync(
        Uri sessionUri,
        PreparedUploadItem prepared,
        TransferOptions options,
        long fileSize,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        try
        {
            var queryStatus = await _destClient.QueryUploadSessionAsync(sessionUri, fileSize, ct).ConfigureAwait(false);
            if (queryStatus.IsCompleted && queryStatus.CompletedFile is not null)
            {
                return queryStatus.CompletedFile;
            }

            if (queryStatus.BytesCommitted > 0 && queryStatus.BytesCommitted < fileSize)
            {
                return await UploadFromLocalFileStreamAsync(
                    sessionUri,
                    prepared.Ticket.TempFilePath,
                    queryStatus.BytesCommitted,
                    fileSize,
                    options.UploadChunkSizeBytes,
                    bytesUploaded => tracker.StartOrUpdateStage(prepared.FileRecord.Item, TransferStage.Uploading, bytesUploaded),
                    ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fall through to destination appProperties lookup
        }

        try
        {
            var existing = await FindExistingJobItemOnDestinationAsync(
                prepared.DestParentId,
                options.JobId,
                prepared.SourceBefore.Id,
                null,
                ct).ConfigureAwait(false);

            if (existing is not null && !existing.IsFolder && existing.Size == fileSize)
            {
                return existing;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Could not recover
        }

        return null;
    }

    private async Task RunStage3VerifyPersistCleanupAsync(
        UploadedVerificationItem uploaded,
        TransferOptions options,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var prepared = uploaded.Prepared;
        var fileRec = prepared.FileRecord;
        var sourceBefore = prepared.SourceBefore;
        var fileSize = sourceBefore.Size!.Value;
        var ticket = prepared.Ticket;
        var localHashes = prepared.LocalHashes;

        var verWaitStart = DateTimeOffset.UtcNow;
        DateTimeOffset? verStart = null;
        DateTimeOffset? verEnd = null;
        double verWaitMs = 0;

        try
        {
            VerificationResult verification;
            DriveFileMetadata destMeta;

            using (var verLease = await concurrency.AcquireAsync(PipelineStage.Verify, ct).ConfigureAwait(false))
            {
                verStart = DateTimeOffset.UtcNow;
                verWaitMs = Math.Max(0, (verStart.Value - verWaitStart).TotalMilliseconds);
                tracker.StartOrUpdateStage(
                    fileRec.Item,
                    TransferStage.VerifyingDestination,
                    0,
                    isRetryingOrThrottled: concurrency.IsThrottlingActive);

                var sourceAfter = await _sourceClient.GetFileMetadataAsync(sourceBefore.Id, ct).ConfigureAwait(false);
                var hasCompleteDestMeta = uploaded.UploadedMeta.Size.HasValue &&
                    (!string.IsNullOrWhiteSpace(uploaded.UploadedMeta.Sha256Checksum) || !string.IsNullOrWhiteSpace(uploaded.UploadedMeta.Md5Checksum));
                destMeta = hasCompleteDestMeta
                    ? uploaded.UploadedMeta
                    : await _destClient.GetFileMetadataAsync(uploaded.UploadedMeta.Id, ct).ConfigureAwait(false);

                verification = await _verifier.VerifyThreePointAsync(
                    sourceBefore,
                    sourceAfter,
                    localHashes,
                    destMeta,
                    streamSourceToSinkAsync: (id, sink, token) => _sourceClient.DownloadToStreamAsync(id, sink, cancellationToken: token),
                    streamDestinationToSinkAsync: (id, sink, token) => _destClient.DownloadToStreamAsync(id, sink, cancellationToken: token),
                    cancellationToken: ct).ConfigureAwait(false);

                concurrency.ReportSuccess(PipelineStage.Verify);
                verEnd = DateTimeOffset.UtcNow;
                tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDestination, fileSize);
            }

            fileRec.DestinationId = destMeta.Id;
            fileRec.AlgorithmUsed = verification.AlgorithmUsed;
            fileRec.RemoteChecksum = verification.ActualChecksum;
            fileRec.UpdatedAtUtc = verEnd.Value;

            var verMs = Math.Max(0, (verEnd.Value - verStart.Value).TotalMilliseconds);
            var totMs = Math.Max(0, (verEnd.Value - prepared.ItemStartedUtc).TotalMilliseconds);
            var totalWaitMs = prepared.DownloadWaitMs + uploaded.UploadWaitMs + verWaitMs;
            double? avgVerBps = verMs > 0 && fileSize > 0 ? fileSize / (verMs / 1000.0) : null;

            var timings = new ItemLogTimings(
                DownloadStartedUtc: prepared.DownloadStartedUtc,
                DownloadEndedUtc: prepared.DownloadEndedUtc,
                DownloadDurationMs: prepared.DownloadDurationMs,
                AvgDownloadBps: prepared.AvgDownloadBps,
                UploadStartedUtc: uploaded.UploadStartedUtc,
                UploadEndedUtc: uploaded.UploadEndedUtc,
                UploadDurationMs: uploaded.UploadDurationMs,
                AvgUploadBps: uploaded.AvgUploadBps,
                VerifyStartedUtc: verStart,
                VerifyEndedUtc: verEnd,
                VerifyDurationMs: verMs,
                TotalDurationMs: totMs,
                WaitDurationMs: totalWaitMs,
                DownloadWaitMs: prepared.DownloadWaitMs,
                UploadWaitMs: uploaded.UploadWaitMs,
                VerifyWaitMs: verWaitMs,
                AvgVerifyBps: avgVerBps);

            // Persist state + timing log in SQLite transaction BEFORE deleting temp file
            if (verification.IsVerified)
            {
                fileRec.State = TransferItemState.Verified;
                fileRec.ErrorMessage = null;
                await PersistItemAndLogAsync(
                    options.JobId,
                    fileRec,
                    prepared.DownloadStatusLabel,
                    uploaded.UploadStatusLabel,
                    CoreStrings.LogStatusCompleted,
                    timings,
                    options,
                    concurrency,
                    CancellationToken.None).ConfigureAwait(false);

                // Delete job-owned temp file & DPAPI upload session secret ONLY after DB commit succeeds
                await CleanupSessionAndTempAfterVerifyAsync(options.JobId, fileRec, ticket, CancellationToken.None).ConfigureAwait(false);
                ticket = null;
            }
            else
            {
                fileRec.State = TransferItemState.Failed;
                fileRec.ErrorMessage = verification.Message;
                fileRec.RetryCount++;
                await PersistItemAndLogAsync(
                    options.JobId,
                    fileRec,
                    prepared.DownloadStatusLabel,
                    uploaded.UploadStatusLabel,
                    CoreStrings.LogStatusFailed,
                    timings,
                    options,
                    concurrency,
                    ct).ConfigureAwait(false);
            }

            tracker.CompleteItem(fileRec);
        }
        catch (OperationCanceledException)
        {
            ticket?.Dispose();
            throw;
        }
        catch (LocalFileSkipException skipEx)
        {
            var now = DateTimeOffset.UtcNow;
            double? verMs = verStart.HasValue ? Math.Max(0, ((verEnd ?? now) - verStart.Value).TotalMilliseconds) : null;
            var totMs = Math.Max(0, (now - prepared.ItemStartedUtc).TotalMilliseconds);
            var totalWaitMs = prepared.DownloadWaitMs + uploaded.UploadWaitMs + verWaitMs;

            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = skipEx.Message;
            fileRec.HoldReason = skipEx.Message;
            fileRec.RetryCount++;
            fileRec.UpdatedAtUtc = now;

            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                prepared.DownloadStatusLabel,
                uploaded.UploadStatusLabel,
                CoreStrings.LogStatusSkipped,
                new ItemLogTimings(
                    DownloadStartedUtc: prepared.DownloadStartedUtc,
                    DownloadEndedUtc: prepared.DownloadEndedUtc,
                    DownloadDurationMs: prepared.DownloadDurationMs,
                    AvgDownloadBps: prepared.AvgDownloadBps,
                    UploadStartedUtc: uploaded.UploadStartedUtc,
                    UploadEndedUtc: uploaded.UploadEndedUtc,
                    UploadDurationMs: uploaded.UploadDurationMs,
                    AvgUploadBps: uploaded.AvgUploadBps,
                    VerifyStartedUtc: verStart,
                    VerifyEndedUtc: verEnd ?? (verStart.HasValue ? now : null),
                    VerifyDurationMs: verMs,
                    TotalDurationMs: totMs,
                    WaitDurationMs: totalWaitMs,
                    DownloadWaitMs: prepared.DownloadWaitMs,
                    UploadWaitMs: uploaded.UploadWaitMs,
                    VerifyWaitMs: verWaitMs),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);

            tracker.CompleteItem(fileRec);
        }
        catch (Exception ex)
        {
            var now = DateTimeOffset.UtcNow;
            double? verMs = verStart.HasValue ? Math.Max(0, ((verEnd ?? now) - verStart.Value).TotalMilliseconds) : null;
            var totMs = Math.Max(0, (now - prepared.ItemStartedUtc).TotalMilliseconds);
            var totalWaitMs = prepared.DownloadWaitMs + uploaded.UploadWaitMs + verWaitMs;

            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = SecretRedactor.RedactException(ex);
            fileRec.RetryCount++;
            fileRec.UpdatedAtUtc = now;

            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                prepared.DownloadStatusLabel,
                uploaded.UploadStatusLabel,
                CoreStrings.LogStatusFailed,
                new ItemLogTimings(
                    DownloadStartedUtc: prepared.DownloadStartedUtc,
                    DownloadEndedUtc: prepared.DownloadEndedUtc,
                    DownloadDurationMs: prepared.DownloadDurationMs,
                    AvgDownloadBps: prepared.AvgDownloadBps,
                    UploadStartedUtc: uploaded.UploadStartedUtc,
                    UploadEndedUtc: uploaded.UploadEndedUtc,
                    UploadDurationMs: uploaded.UploadDurationMs,
                    AvgUploadBps: uploaded.AvgUploadBps,
                    VerifyStartedUtc: verStart,
                    VerifyEndedUtc: verEnd ?? (verStart.HasValue ? now : null),
                    VerifyDurationMs: verMs,
                    TotalDurationMs: totMs,
                    WaitDurationMs: totalWaitMs,
                    DownloadWaitMs: prepared.DownloadWaitMs,
                    UploadWaitMs: uploaded.UploadWaitMs,
                    VerifyWaitMs: verWaitMs),
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);

            tracker.CompleteItem(fileRec);
        }
        finally
        {
            ticket?.Dispose();
        }
    }

    private async Task TransferOversizedChunkedAsync(
        TransferItemRecord fileRec,
        DriveFileMetadata sourceBefore,
        string destParentId,
        string destName,
        TransferOptions options,
        DateTimeOffset itemStartedUtc,
        AdaptiveConcurrencyController concurrency,
        TransferProgressTracker tracker,
        CancellationToken ct)
    {
        var totalSize = sourceBefore.Size!.Value;
        var align = GoogleDriveApiClient.RequiredChunkAlignmentBytes;

        var snapshot = _quotaManager.GetSnapshot();
        var perWorkerBudget = _quotaManager.MaxQuotaBytes / Math.Max(1, options.EffectiveDownloadParallelism);
        var maxFit = Math.Min(options.UploadChunkSizeBytes, Math.Min(perWorkerBudget, snapshot.RemainingAllowanceBytes));
        if (maxFit < align)
        {
            maxFit = Math.Min(options.UploadChunkSizeBytes, Math.Min(_quotaManager.MaxQuotaBytes, snapshot.RemainingAllowanceBytes));
        }

        var chunkSize = (int)((maxFit / align) * align);

        if (chunkSize < align)
        {
            fileRec.State = TransferItemState.OnHold;
            fileRec.HoldReason = CoreStrings.TempQuotaChunkTooSmall;
            fileRec.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusSkipped,
                CoreStrings.LogStatusOnHold,
                new ItemLogTimings(TotalDurationMs: (DateTimeOffset.UtcNow - itemStartedUtc).TotalMilliseconds),
                options,
                concurrency,
                ct).ConfigureAwait(false);
            tracker.CompleteItem(fileRec);
            return;
        }

        var appProps = DriveAppPropertiesHelper.CreateForFile(options.JobId, sourceBefore.Id, sourceBefore.ModifiedTime);
        var sessionUri = await _destClient.InitiateResumableUploadAsync(
            destName,
            destParentId,
            sourceBefore.MimeType,
            totalSize,
            appProps,
            ct).ConfigureAwait(false);

        if (_secretStore is not null)
        {
            var sessionKey = BuildUploadSessionSecretKey(options.JobId, sourceBefore.Id);
            await _secretStore.SaveSecretAsync(sessionKey, sessionUri.AbsoluteUri, ct).ConfigureAwait(false);
            fileRec.EncryptedUploadSessionKey = sessionKey;
            await PersistItemStateOnlyAsync(options.JobId, fileRec, ct).ConfigureAwait(false);
        }

        using var runningSha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var runningMd5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var dlStart = DateTimeOffset.UtcNow;
        var ulStart = dlStart;
        long offset = 0;
        var chunkIndex = 0;
        DriveFileMetadata? completedMeta = null;

        while (offset < totalSize)
        {
            await WaitIfPausedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var thisChunkLen = (int)Math.Min(chunkSize, totalSize - offset);
            var endInclusive = offset + thisChunkLen - 1;

            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.WaitingQuota, offset);
            await using var chunkTicket = await _quotaManager.WaitAndReserveAsync(
                options.JobId,
                sourceBefore.Id,
                thisChunkLen,
                chunkIndex,
                ct).ConfigureAwait(false);

            fileRec.TempFilePath = chunkTicket.TempFilePath;
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Downloading, offset);

            using (await concurrency.AcquireAsync(PipelineStage.Download, ct).ConfigureAwait(false))
            {
                await using var writeStream = _quotaManager.OpenQuotaEnforcingWriteStream(chunkTicket);
                await _sourceClient.DownloadToStreamAsync(
                    sourceBefore.Id,
                    writeStream,
                    rangeStart: offset,
                    rangeEndInclusive: endInclusive,
                    cancellationToken: ct).ConfigureAwait(false);

                await writeStream.FlushAsync(ct).ConfigureAwait(false);
                concurrency.ReportSuccess(PipelineStage.Download);
            }

            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Downloading, offset + thisChunkLen);

            var chunkBytes = new byte[thisChunkLen];
            await using (var chunkReadStream = _quotaManager.OpenReadStream(chunkTicket.TempFilePath))
            {
                var readPos = 0;
                while (readPos < thisChunkLen)
                {
                    var n = await chunkReadStream.ReadAsync(chunkBytes.AsMemory(readPos, thisChunkLen - readPos), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    readPos += n;
                }
            }

            runningSha256.AppendData(chunkBytes);
            runningMd5.AppendData(chunkBytes);

            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Uploading, offset);
            ResumableUploadStatus status;
            using (await concurrency.AcquireAsync(PipelineStage.Upload, ct).ConfigureAwait(false))
            {
                status = await _destClient.UploadChunkAsync(
                    sessionUri,
                    chunkBytes,
                    offset,
                    totalSize,
                    ct).ConfigureAwait(false);
                concurrency.ReportSuccess(PipelineStage.Upload);
            }

            offset += thisChunkLen;
            chunkIndex++;
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.Uploading, offset);

            // Delete this chunk temp file before reserving the next chunk (never combines chunks on disk!)
            chunkTicket.MarkVerifiedAndDelete();

            if (status.IsCompleted)
            {
                completedMeta = status.CompletedFile;
            }
        }

        var ulEnd = DateTimeOffset.UtcNow;
        if (completedMeta is null)
        {
            throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, HttpStatusCode.InternalServerError);
        }

        var localHashes = new ComputedHashes(
            totalSize,
            Convert.ToHexStringLower(runningSha256.GetHashAndReset()),
            Convert.ToHexStringLower(runningMd5.GetHashAndReset()));

        fileRec.LocalSha256 = localHashes.Sha256Hex;
        fileRec.LocalMd5 = localHashes.Md5Hex;
        fileRec.TempFilePath = null;

        DateTimeOffset verStart;
        DateTimeOffset verEnd;
        DriveFileMetadata destMeta;
        VerificationResult verification;

        using (await concurrency.AcquireAsync(PipelineStage.Verify, ct).ConfigureAwait(false))
        {
            verStart = DateTimeOffset.UtcNow;
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDestination, 0);

            var sourceAfter = await _sourceClient.GetFileMetadataAsync(sourceBefore.Id, ct).ConfigureAwait(false);
            var hasCompleteDestMeta = completedMeta.Size.HasValue &&
                (!string.IsNullOrWhiteSpace(completedMeta.Sha256Checksum) || !string.IsNullOrWhiteSpace(completedMeta.Md5Checksum));
            destMeta = hasCompleteDestMeta
                ? completedMeta
                : await _destClient.GetFileMetadataAsync(completedMeta.Id, ct).ConfigureAwait(false);

            verification = await _verifier.VerifyThreePointAsync(
                sourceBefore,
                sourceAfter,
                localHashes,
                destMeta,
                streamSourceToSinkAsync: (id, sink, token) => _sourceClient.DownloadToStreamAsync(id, sink, cancellationToken: token),
                streamDestinationToSinkAsync: (id, sink, token) => _destClient.DownloadToStreamAsync(id, sink, cancellationToken: token),
                cancellationToken: ct).ConfigureAwait(false);

            concurrency.ReportSuccess(PipelineStage.Verify);
            verEnd = DateTimeOffset.UtcNow;
            tracker.StartOrUpdateStage(fileRec.Item, TransferStage.VerifyingDestination, totalSize);
        }

        fileRec.DestinationId = destMeta.Id;
        fileRec.AlgorithmUsed = verification.AlgorithmUsed;
        fileRec.RemoteChecksum = verification.ActualChecksum;
        fileRec.UpdatedAtUtc = verEnd;

        var dlUlMs = Math.Max(0, (ulEnd - dlStart).TotalMilliseconds);
        var verMs = Math.Max(0, (verEnd - verStart).TotalMilliseconds);
        var totMs = Math.Max(0, (verEnd - itemStartedUtc).TotalMilliseconds);
        double? avgBps = dlUlMs > 0 && totalSize > 0 ? totalSize / (dlUlMs / 1000.0) : null;
        double? avgVerBps = verMs > 0 && totalSize > 0 ? totalSize / (verMs / 1000.0) : null;

        var timings = new ItemLogTimings(
            DownloadStartedUtc: dlStart,
            DownloadEndedUtc: ulEnd,
            DownloadDurationMs: dlUlMs,
            AvgDownloadBps: avgBps,
            UploadStartedUtc: ulStart,
            UploadEndedUtc: ulEnd,
            UploadDurationMs: dlUlMs,
            AvgUploadBps: avgBps,
            VerifyStartedUtc: verStart,
            VerifyEndedUtc: verEnd,
            VerifyDurationMs: verMs,
            TotalDurationMs: totMs,
            WaitDurationMs: 0,
            DownloadWaitMs: 0,
            UploadWaitMs: 0,
            VerifyWaitMs: 0,
            AvgVerifyBps: avgVerBps);

        if (verification.IsVerified)
        {
            fileRec.State = TransferItemState.Verified;
            fileRec.ErrorMessage = null;
            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                CoreStrings.LogStatusCompleted,
                CoreStrings.LogStatusCompleted,
                CoreStrings.LogStatusCompleted,
                timings,
                options,
                concurrency,
                CancellationToken.None).ConfigureAwait(false);
            await CleanupSessionAndTempAfterVerifyAsync(options.JobId, fileRec, ticket: null, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            fileRec.State = TransferItemState.Failed;
            fileRec.ErrorMessage = verification.Message;
            fileRec.RetryCount++;
            await PersistItemAndLogAsync(
                options.JobId,
                fileRec,
                CoreStrings.LogStatusCompleted,
                CoreStrings.LogStatusCompleted,
                CoreStrings.LogStatusFailed,
                timings,
                options,
                concurrency,
                ct).ConfigureAwait(false);
        }

        tracker.CompleteItem(fileRec);
    }

    private async Task<DriveFileMetadata> UploadFromLocalFileStreamAsync(
        Uri sessionUri,
        string localFilePath,
        long startOffset,
        long totalSize,
        int chunkSizeBytes,
        Action<long> onBytesUploaded,
        CancellationToken ct)
    {
        if (totalSize == 0)
        {
            var zeroStatus = await _destClient.UploadChunkAsync(
                sessionUri,
                ReadOnlyMemory<byte>.Empty,
                offset: 0,
                totalSize: 0,
                ct).ConfigureAwait(false);

            onBytesUploaded(0);
            return zeroStatus.CompletedFile
                ?? throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, HttpStatusCode.InternalServerError);
        }

        var offset = startOffset;
        if (offset > 0)
        {
            onBytesUploaded(offset);
        }

        while (offset < totalSize)
        {
            await WaitIfPausedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var length = (int)Math.Min(chunkSizeBytes, totalSize - offset);
            var chunkOffset = offset;
            var chunkProgress = new SynchronousProgress<long>(sentInSlice => onBytesUploaded(chunkOffset + sentInSlice));

            var status = await _destClient.UploadChunkStreamAsync(
                sessionUri,
                () => _quotaManager.OpenReadStream(localFilePath),
                chunkOffset,
                length,
                totalSize,
                chunkProgress,
                ct).ConfigureAwait(false);

            offset += length;
            onBytesUploaded(offset);

            if (status.IsCompleted && status.CompletedFile is not null)
            {
                return status.CompletedFile;
            }
        }

        throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, HttpStatusCode.InternalServerError);
    }

    private static void ValidateDownloadedHashesBeforeUpload(DriveFileMetadata sourceBefore, ComputedHashes localHashes)
    {
        if (sourceBefore.Size.HasValue && localHashes.ByteCount != sourceBefore.Size.Value)
        {
            throw new IOException(CoreStrings.Format(CoreStrings.VerificationSizeMismatch, sourceBefore.Size.Value, localHashes.ByteCount));
        }

        if (!string.IsNullOrWhiteSpace(sourceBefore.Sha256Checksum) &&
            !string.Equals(sourceBefore.Sha256Checksum, localHashes.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(CoreStrings.Format(CoreStrings.VerificationHashMismatch, "SHA-256", sourceBefore.Sha256Checksum, localHashes.Sha256Hex));
        }

        if (string.IsNullOrWhiteSpace(sourceBefore.Sha256Checksum) &&
            !string.IsNullOrWhiteSpace(sourceBefore.Md5Checksum) &&
            !string.Equals(sourceBefore.Md5Checksum, localHashes.Md5Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(CoreStrings.Format(CoreStrings.VerificationHashMismatch, "MD5", sourceBefore.Md5Checksum, localHashes.Md5Hex));
        }
    }

    private async Task<DriveFileMetadata?> FindExistingJobItemOnDestinationAsync(
        string destParentId,
        string jobId,
        string sourceId,
        string? knownDestId,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(knownDestId))
        {
            try
            {
                return await _destClient.GetFileMetadataAsync(knownDestId, ct).ConfigureAwait(false);
            }
            catch (DriveApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Fall through to appProperties search
            }
        }

        var query = DriveAppPropertiesHelper.BuildAppPropertiesQuery(destParentId, jobId, sourceId);
        var page = await _destClient.ListFilesPageAsync(query, pageToken: null, pageSize: 5, ct).ConfigureAwait(false);
        return page.Files.FirstOrDefault();
    }

    private async Task<ComputedHashes?> ResolveHashesForExistingDestinationAsync(
        TransferItemRecord fileRec,
        DriveFileMetadata sourceLatest,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(fileRec.TempFilePath) &&
            _quotaManager.FileExists(fileRec.TempFilePath) &&
            sourceLatest.Size.HasValue &&
            _quotaManager.GetFileLength(fileRec.TempFilePath) == sourceLatest.Size.Value)
        {
            await using var stream = _quotaManager.OpenReadStream(fileRec.TempFilePath);
            return await _verifier.ComputeHashesAsync(stream, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(fileRec.LocalSha256) &&
            !string.IsNullOrWhiteSpace(fileRec.LocalMd5) &&
            sourceLatest.Size.HasValue)
        {
            return new ComputedHashes(sourceLatest.Size.Value, fileRec.LocalSha256, fileRec.LocalMd5);
        }

        if (!sourceLatest.Size.HasValue)
        {
            return null;
        }

        // Fallback when process crashed before saving local hashes: stream source directly into memory hash (zero temp files)
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using var sink = new DualHashSinkStream(sha256, md5);
        await _sourceClient.DownloadToStreamAsync(sourceLatest.Id, sink, cancellationToken: ct).ConfigureAwait(false);
        return new ComputedHashes(
            sink.BytesWritten,
            Convert.ToHexStringLower(sha256.GetHashAndReset()),
            Convert.ToHexStringLower(md5.GetHashAndReset()));
    }

    private static bool IsLocalHashValidForSource(
        DriveFileMetadata sourceMeta,
        ComputedHashes localHashes,
        string? recordedLocalSha256)
    {
        if (sourceMeta.Size != localHashes.ByteCount)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(sourceMeta.Sha256Checksum))
        {
            return string.Equals(sourceMeta.Sha256Checksum, localHashes.Sha256Hex, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(sourceMeta.Md5Checksum))
        {
            return string.Equals(sourceMeta.Md5Checksum, localHashes.Md5Hex, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(recordedLocalSha256))
        {
            return string.Equals(recordedLocalSha256, localHashes.Sha256Hex, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private async Task CleanupSessionAndTempAfterVerifyAsync(
        string jobId,
        TransferItemRecord fileRec,
        QuotaReservationTicket? ticket,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(fileRec.EncryptedUploadSessionKey) && _secretStore is not null)
        {
            await _secretStore.DeleteSecretAsync(fileRec.EncryptedUploadSessionKey, ct).ConfigureAwait(false);
            fileRec.EncryptedUploadSessionKey = null;
            await PersistItemStateOnlyAsync(jobId, fileRec, ct).ConfigureAwait(false);
        }

        if (ticket is not null)
        {
            ticket.MarkVerifiedAndDelete();
        }
        else if (!string.IsNullOrWhiteSpace(fileRec.TempFilePath))
        {
            _quotaManager.DeleteOwnedTempFileIfExists(fileRec.TempFilePath);
        }

        fileRec.TempFilePath = null;
    }

    private async Task<HashSet<string>> LoadExistingChildNamesUnlockedAsync(
        string destFolderId,
        ConcurrentDictionary<string, HashSet<string>> cache,
        CancellationToken ct)
    {
        if (cache.TryGetValue(destFolderId, out var cached))
        {
            return cached;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? pageToken = null;
        var escapedId = destFolderId.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        var query = $"'{escapedId}' in parents and trashed = false";

        do
        {
            var page = await _destClient.ListFilesPageAsync(query, pageToken, DriveTreeScanner.MaxDrivePageSize, ct).ConfigureAwait(false);
            foreach (var f in page.Files)
            {
                names.Add(f.Name);
            }

            pageToken = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));

        cache[destFolderId] = names;
        return names;
    }

    internal static string? ResolveDestinationName(
        string originalName,
        string sourceId,
        bool isFolder,
        HashSet<string> existingNames,
        DestinationConflictPolicy policy,
        out string? holdReason)
    {
        if (!existingNames.Contains(originalName))
        {
            holdReason = null;
            return originalName;
        }

        if (policy == DestinationConflictPolicy.Hold)
        {
            holdReason = CoreStrings.HoldReasonNameConflict;
            return null;
        }

        holdReason = null;
        var shortId = BuildShortSourceToken(sourceId);
        var candidate = BuildSuffixedName(originalName, shortId, isFolder);

        var counter = 2;
        while (existingNames.Contains(candidate))
        {
            candidate = BuildSuffixedName(originalName, $"{shortId}_{counter}", isFolder);
            counter++;
        }

        return candidate;
    }

    internal static string BuildUploadSessionSecretKey(string jobId, string sourceId)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{jobId}:{sourceId}")))[..20];
        return $"upload_session_{hash}";
    }

    private static string BuildSuffixedName(string originalName, string suffixToken, bool isFolder)
    {
        if (isFolder)
        {
            return $"{originalName} (DriveCopy_{suffixToken})";
        }

        var ext = Path.GetExtension(originalName);
        var stem = Path.GetFileNameWithoutExtension(originalName);
        if (string.IsNullOrEmpty(stem))
        {
            return $"{originalName} (DriveCopy_{suffixToken})";
        }

        return $"{stem} (DriveCopy_{suffixToken}){ext}";
    }

    private static string BuildShortSourceToken(string sourceId)
    {
        if (sourceId.Contains('\\') || sourceId.Contains('/'))
        {
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)))[..6];
        }

        var clean = new string(sourceId.Where(char.IsAsciiLetterOrDigit).Take(6).ToArray());
        return clean.Length >= 4
            ? clean
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)))[..6];
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        if (!_isPaused)
        {
            return;
        }

        await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
        _pauseGate.Release();
    }

    private async Task PersistItemStateOnlyAsync(
        string jobId,
        TransferItemRecord record,
        CancellationToken ct)
    {
        if (_repository is not null && !string.IsNullOrWhiteSpace(jobId))
        {
            await _repository.UpdateItemStateOnlyAsync(
                PersistedJobItemRecord.FromTransferItemRecord(jobId, record),
                ct).ConfigureAwait(false);
        }

        if (_onItemPersistedAsync is not null)
        {
            await _onItemPersistedAsync(record, ct).ConfigureAwait(false);
        }
    }

    private async Task PersistItemAndLogAsync(
        string jobId,
        TransferItemRecord record,
        string downloadStatus,
        string uploadStatus,
        string verifyStatus,
        ItemLogTimings timings,
        TransferOptions options,
        AdaptiveConcurrencyController? concurrency,
        CancellationToken ct)
    {
        if (_repository is not null)
        {
            var persistedItem = PersistedJobItemRecord.FromTransferItemRecord(jobId, record);

            var checksumVal = record.AlgorithmUsed == ChecksumAlgorithm.Md5
                ? (record.RemoteChecksum ?? record.LocalMd5)
                : (record.RemoteChecksum ?? record.LocalSha256);

            var configuredPar = $"{options.EffectiveDownloadParallelism}/{options.EffectiveUploadParallelism}/{options.EffectiveVerifyParallelism}";
            string? effectivePar = null;
            int? throttleCount = null;
            if (concurrency is not null)
            {
                var snap = concurrency.GetSnapshot();
                effectivePar = $"{snap.EffectiveDownloadLimit}/{snap.EffectiveUploadLimit}/{snap.EffectiveVerifyLimit}";
                throttleCount = snap.ThrottleEventCount;
            }

            var comparisonStatus = record.State switch
            {
                TransferItemState.Verified => !string.IsNullOrWhiteSpace(record.DestinationName) &&
                                              !string.Equals(record.DestinationName, record.Item.Metadata.Name, StringComparison.Ordinal)
                    ? CoreStrings.ComparisonStatusRenamed
                    : CoreStrings.ComparisonStatusMatched,
                TransferItemState.OnHold => CoreStrings.ComparisonStatusExcludedOrHold,
                TransferItemState.Failed => CoreStrings.ComparisonStatusFailed,
                TransferItemState.Cancelled => CoreStrings.ComparisonStatusMissingOnDest,
                _ => null
            };

            var logEntry = new TransferLogEntry(
                LogId: 0,
                JobId: jobId,
                TimestampUtc: record.UpdatedAtUtc,
                SourceId: record.Item.Metadata.Id,
                SourcePath: record.Item.RelativePath,
                DestId: record.DestinationId,
                DestPath: record.DestinationName,
                FileName: record.Item.Metadata.Name,
                SizeBytes: record.Item.Metadata.Size,
                ChecksumAlgorithm: record.AlgorithmUsed?.ToString(),
                ChecksumValue: checksumVal,
                DownloadStatus: downloadStatus,
                UploadStatus: uploadStatus,
                VerifyStatus: verifyStatus,
                RetryCount: record.RetryCount,
                OutcomeState: record.State,
                Message: record.ErrorMessage ?? record.HoldReason,
                DownloadStartedUtc: timings.DownloadStartedUtc,
                DownloadEndedUtc: timings.DownloadEndedUtc,
                DownloadDurationMs: timings.DownloadDurationMs,
                AvgDownloadBps: timings.AvgDownloadBps,
                UploadStartedUtc: timings.UploadStartedUtc,
                UploadEndedUtc: timings.UploadEndedUtc,
                UploadDurationMs: timings.UploadDurationMs,
                AvgUploadBps: timings.AvgUploadBps,
                VerifyStartedUtc: timings.VerifyStartedUtc,
                VerifyEndedUtc: timings.VerifyEndedUtc,
                VerifyDurationMs: timings.VerifyDurationMs,
                TotalDurationMs: timings.TotalDurationMs,
                WaitDurationMs: timings.WaitDurationMs,
                MimeType: record.Item.Metadata.MimeType,
                ItemCategory: FormatItemCategory(record.Item.Kind),
                ConfiguredParallelism: configuredPar,
                EffectiveParallelism: effectivePar ?? configuredPar,
                DownloadWaitMs: timings.DownloadWaitMs,
                UploadWaitMs: timings.UploadWaitMs,
                VerifyWaitMs: timings.VerifyWaitMs,
                AvgVerifyBps: timings.AvgVerifyBps,
                ThrottleCount: throttleCount,
                PeakTempBytes: _quotaManager.PeakUsedBytes,
                ExclusionReason: record.HoldReason,
                ComparisonStatus: comparisonStatus);

            await _repository.UpdateItemAndAppendLogAsync(persistedItem, logEntry, ct).ConfigureAwait(false);
        }

        if (_onItemPersistedAsync is not null)
        {
            await _onItemPersistedAsync(record, ct).ConfigureAwait(false);
        }
    }

    internal static string FormatItemCategory(ItemTransferKind kind) => kind switch
    {
        ItemTransferKind.Folder => CoreStrings.LogCategoryFolder,
        ItemTransferKind.BinaryFile => CoreStrings.LogCategoryBinaryFile,
        ItemTransferKind.OnHoldGoogleWorkspaceFormat => CoreStrings.LogCategoryGoogleWorkspace,
        ItemTransferKind.OnHoldShortcut => CoreStrings.LogCategoryShortcut,
        ItemTransferKind.OnHoldDownloadRestricted => CoreStrings.LogCategoryDownloadRestricted,
        ItemTransferKind.OnHoldUnknownSize => CoreStrings.LogCategoryUnknownSize,
        ItemTransferKind.UnsupportedOtherSpecial => CoreStrings.LogCategoryUnsupportedSpecial,
        ItemTransferKind.ScanFailed => CoreStrings.LogCategoryScanFailed,
        _ => kind.ToString()
    };

    private static TransferOptions ValidateOptions(TransferOptions options)
    {
        if (options.MaxParallelism < TransferOptions.MinParallelism || options.MaxParallelism > TransferOptions.MaxAllowedParallelism)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxParallelism));
        }

        if (options.DownloadParallelism is < TransferOptions.MinParallelism or > TransferOptions.MaxAllowedStageParallelism)
        {
            throw new ArgumentOutOfRangeException(nameof(options.DownloadParallelism));
        }

        if (options.UploadParallelism is < TransferOptions.MinParallelism or > TransferOptions.MaxAllowedStageParallelism)
        {
            throw new ArgumentOutOfRangeException(nameof(options.UploadParallelism));
        }

        if (options.VerifyParallelism is < TransferOptions.MinParallelism or > TransferOptions.MaxAllowedStageParallelism)
        {
            throw new ArgumentOutOfRangeException(nameof(options.VerifyParallelism));
        }

        if (options.UploadChunkSizeBytes <= 0 ||
            options.UploadChunkSizeBytes % GoogleDriveApiClient.RequiredChunkAlignmentBytes != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.UploadChunkSizeBytes), CoreStrings.UploadChunkAlignmentError);
        }

        return options;
    }

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed class DualHashSinkStream(IncrementalHash sha256, IncrementalHash md5) : Stream
    {
        private long _bytesWritten;
        public long BytesWritten => _bytesWritten;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _bytesWritten;
        public override long Position { get => _bytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            sha256.AppendData(buffer, offset, count);
            md5.AppendData(buffer, offset, count);
            _bytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            sha256.AppendData(buffer);
            md5.AppendData(buffer);
            _bytesWritten += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
