using System.Diagnostics;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Storage;

namespace DriveCopy.Core.Transfer;

/// <summary>
/// Thread-safe, O(1) transfer progress, per-stage throughput, EMA-smoothed parallel ETA,
/// and active-file tracker across the 3-stage pipeline (Download -> Upload -> Verify).
/// Strictly computes <c>EffectiveBytesPerSecond</c> from verified destination bytes divided by active
/// elapsed time (excluding pauses) and never double-counts DL + UL + Verify bytes or retries.
/// </summary>
public sealed class TransferProgressTracker
{
    private const double EmaAlpha = 0.25;
    private const double ReportThrottleMs = 100.0;
    private const int MaxActiveTransfersInSnapshot = 30;

    private sealed class ActiveItemEntry
    {
        public required string SourceId { get; init; }
        public required string FileName { get; init; }
        public required string RelativePath { get; init; }
        public required long FileSize { get; init; }
        public TransferStage Stage { get; set; }
        public long DlBytesDone { get; set; }
        public long UlBytesDone { get; set; }
        public long VerBytesDone { get; set; }
        public long StageBytesDone { get; set; }
        public double StagePercent { get; set; }
        public double? StageBps { get; set; }
        public long LastRateTimestamp { get; set; }
        public long LastRateBytes { get; set; }
        public long Sequence { get; set; }
        public bool IsRetryingOrThrottled { get; set; }
        public int RetryAttempt { get; set; }
    }

    private sealed class ItemByteLedger
    {
        public long MaxDlBytes;
        public long MaxUlBytes;
        public long MaxVerBytes;
        public bool DlStarted;
        public bool DlFinished;
        public bool UlStarted;
        public bool UlFinished;
        public bool VerStarted;
    }

    private readonly Lock _sync = new();
    private readonly TempQuotaManager _quotaManager;
    private readonly IProgress<TransferProgressSnapshot>? _progress;
    private readonly AdaptiveConcurrencyController? _concurrencyController;
    private readonly int _configuredDlParallelism;
    private readonly int _configuredUlParallelism;
    private readonly int _configuredVerParallelism;

    private readonly Dictionary<string, ActiveItemEntry> _activeItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ItemByteLedger> _ledgers = new(StringComparer.Ordinal);

    private readonly int _totalCount;
    private readonly long _totalTargetBytes;
    private readonly long _alreadyVerifiedBytes;
    private readonly int _initialBinaryTotalCount;

    private int _processedCount;
    private int _verifiedCount;
    private int _failedCount;
    private int _onHoldCount;
    private int _terminalBinaryCount;

    private int _dlStartedCount;
    private int _dlCompletedCount;
    private int _ulStartedCount;
    private int _ulCompletedCount;
    private int _verStartedCount;

    private long _sessionVerifiedBytes;
    private long _totalDlBytes;
    private long _totalUlBytes;
    private long _totalVerBytes;

    private double? _dlEmaBps;
    private double? _ulEmaBps;
    private double? _verEmaBps;
    private double? _smoothedEtaSeconds;

    private long _lastDlRateTimestamp;
    private long _lastDlRateBytes;
    private long _lastUlRateTimestamp;
    private long _lastUlRateBytes;
    private long _lastVerRateTimestamp;
    private long _lastVerRateBytes;

    private readonly long _startTimestamp;
    private long _pausedAccumulatedTicks;
    private long? _pauseStartedTimestamp;
    private long _lastReportTimestamp;
    private long _sequenceCounter;

    private string? _lastCurrentFileName;
    private string? _lastCurrentRelPath;
    private double _lastDlPct;
    private double _lastUlPct;
    private double _lastVerPct;

    public TransferProgressTracker(
        IReadOnlyList<TransferItemRecord> records,
        TempQuotaManager quotaManager,
        IProgress<TransferProgressSnapshot>? progress,
        TransferOptions? options = null,
        AdaptiveConcurrencyController? concurrencyController = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        _quotaManager = quotaManager ?? throw new ArgumentNullException(nameof(quotaManager));
        _progress = progress;
        _concurrencyController = concurrencyController;

        var effOptions = options ?? new TransferOptions();
        _configuredDlParallelism = concurrencyController?.ConfiguredDownloadLimit ?? effOptions.EffectiveDownloadParallelism;
        _configuredUlParallelism = concurrencyController?.ConfiguredUploadLimit ?? effOptions.EffectiveUploadParallelism;
        _configuredVerParallelism = concurrencyController?.ConfiguredVerifyLimit ?? effOptions.EffectiveVerifyParallelism;

        _totalCount = records.Count;
        foreach (var rec in records)
        {
            var isBinary = rec.Item.Kind == ItemTransferKind.BinaryFile;
            var size = isBinary ? (rec.Item.Metadata.Size ?? 0) : 0;

            if (isBinary && rec.State != TransferItemState.OnHold)
            {
                _initialBinaryTotalCount++;
                _totalTargetBytes += size;
            }

            switch (rec.State)
            {
                case TransferItemState.Verified:
                    _processedCount++;
                    _verifiedCount++;
                    if (isBinary)
                    {
                        _alreadyVerifiedBytes += size;
                        _terminalBinaryCount++;
                    }
                    break;
                case TransferItemState.Failed:
                    _processedCount++;
                    _failedCount++;
                    if (isBinary)
                    {
                        _terminalBinaryCount++;
                    }
                    break;
                case TransferItemState.OnHold:
                    _processedCount++;
                    _onHoldCount++;
                    break;
                case TransferItemState.Cancelled:
                    _processedCount++;
                    if (isBinary)
                    {
                        _terminalBinaryCount++;
                    }
                    break;
            }
        }

        _startTimestamp = Stopwatch.GetTimestamp();
        _lastDlRateTimestamp = _startTimestamp;
        _lastUlRateTimestamp = _startTimestamp;
        _lastVerRateTimestamp = _startTimestamp;
    }

    public void PauseTimer()
    {
        lock (_sync)
        {
            _pauseStartedTimestamp ??= Stopwatch.GetTimestamp();
        }
    }

    public void ResumeTimer()
    {
        lock (_sync)
        {
            if (_pauseStartedTimestamp.HasValue)
            {
                var now = Stopwatch.GetTimestamp();
                _pausedAccumulatedTicks += Math.Max(0, now - _pauseStartedTimestamp.Value);
                _pauseStartedTimestamp = null;
                _lastDlRateTimestamp = now;
                _lastUlRateTimestamp = now;
                _lastVerRateTimestamp = now;
            }
        }
    }

    public void StartOrUpdateStage(
        ScannedItem item,
        TransferStage stage,
        long bytesDone = 0,
        bool forceReport = false,
        bool isRetryingOrThrottled = false,
        int retryAttempt = 0)
    {
        ArgumentNullException.ThrowIfNull(item);

        TransferProgressSnapshot? snapshotToReport = null;
        lock (_sync)
        {
            var now = Stopwatch.GetTimestamp();
            var id = item.Metadata.Id;
            var fileSize = item.Metadata.Size ?? 0;

            if (!_activeItems.TryGetValue(id, out var entry))
            {
                entry = new ActiveItemEntry
                {
                    SourceId = id,
                    FileName = item.Metadata.Name,
                    RelativePath = item.RelativePath,
                    FileSize = fileSize,
                    Stage = stage,
                    LastRateTimestamp = now
                };
                _activeItems[id] = entry;
            }

            if (!_ledgers.TryGetValue(id, out var ledger))
            {
                ledger = new ItemByteLedger();
                _ledgers[id] = ledger;
            }

            if (entry.Stage != stage)
            {
                entry.Stage = stage;
                entry.StageBytesDone = 0;
                entry.StageBps = null;
                entry.LastRateTimestamp = now;
                entry.LastRateBytes = 0;
            }

            entry.IsRetryingOrThrottled = isRetryingOrThrottled;
            entry.RetryAttempt = retryAttempt;
            entry.Sequence = ++_sequenceCounter;

            var clampedDone = fileSize > 0 ? Math.Clamp(bytesDone, 0, fileSize) : 0;
            long delta = 0;

            switch (stage)
            {
                case TransferStage.WaitingQuota:
                case TransferStage.Downloading:
                    if (!ledger.DlStarted)
                    {
                        ledger.DlStarted = true;
                        _dlStartedCount++;
                    }

                    if (stage == TransferStage.Downloading)
                    {
                        if (clampedDone > ledger.MaxDlBytes)
                        {
                            delta = clampedDone - ledger.MaxDlBytes;
                            ledger.MaxDlBytes = clampedDone;
                            _totalDlBytes += delta;
                            UpdateGlobalStageRate(now, _totalDlBytes, ref _lastDlRateTimestamp, ref _lastDlRateBytes, ref _dlEmaBps);
                        }

                        entry.DlBytesDone = Math.Max(entry.DlBytesDone, clampedDone);
                    }
                    break;

                case TransferStage.VerifyingDownload:
                    if (!ledger.DlStarted)
                    {
                        ledger.DlStarted = true;
                        _dlStartedCount++;
                    }

                    if (!ledger.DlFinished)
                    {
                        ledger.DlFinished = true;
                        _dlCompletedCount++;
                    }

                    if (clampedDone > ledger.MaxVerBytes)
                    {
                        delta = clampedDone - ledger.MaxVerBytes;
                        ledger.MaxVerBytes = clampedDone;
                        _totalVerBytes += delta;
                        UpdateGlobalStageRate(now, _totalVerBytes, ref _lastVerRateTimestamp, ref _lastVerRateBytes, ref _verEmaBps);
                    }

                    entry.VerBytesDone = Math.Max(entry.VerBytesDone, clampedDone);
                    break;

                case TransferStage.Uploading:
                    if (!ledger.DlStarted)
                    {
                        ledger.DlStarted = true;
                        _dlStartedCount++;
                    }

                    if (!ledger.DlFinished)
                    {
                        ledger.DlFinished = true;
                        _dlCompletedCount++;
                    }

                    if (!ledger.UlStarted)
                    {
                        ledger.UlStarted = true;
                        _ulStartedCount++;
                    }

                    if (clampedDone > ledger.MaxUlBytes)
                    {
                        delta = clampedDone - ledger.MaxUlBytes;
                        ledger.MaxUlBytes = clampedDone;
                        _totalUlBytes += delta;
                        UpdateGlobalStageRate(now, _totalUlBytes, ref _lastUlRateTimestamp, ref _lastUlRateBytes, ref _ulEmaBps);
                    }

                    entry.UlBytesDone = Math.Max(entry.UlBytesDone, clampedDone);
                    break;

                case TransferStage.VerifyingDestination:
                    if (!ledger.DlStarted)
                    {
                        ledger.DlStarted = true;
                        _dlStartedCount++;
                    }

                    if (!ledger.DlFinished)
                    {
                        ledger.DlFinished = true;
                        _dlCompletedCount++;
                    }

                    if (!ledger.UlStarted)
                    {
                        ledger.UlStarted = true;
                        _ulStartedCount++;
                    }

                    if (!ledger.UlFinished)
                    {
                        ledger.UlFinished = true;
                        _ulCompletedCount++;
                    }

                    if (!ledger.VerStarted)
                    {
                        ledger.VerStarted = true;
                        _verStartedCount++;
                    }

                    if (clampedDone > ledger.MaxVerBytes)
                    {
                        delta = clampedDone - ledger.MaxVerBytes;
                        ledger.MaxVerBytes = clampedDone;
                        _totalVerBytes += delta;
                        UpdateGlobalStageRate(now, _totalVerBytes, ref _lastVerRateTimestamp, ref _lastVerRateBytes, ref _verEmaBps);
                    }

                    entry.VerBytesDone = Math.Max(entry.VerBytesDone, clampedDone);
                    break;
            }

            entry.StageBytesDone = clampedDone;
            entry.StagePercent = fileSize == 0
                ? (stage is TransferStage.Completed ? 100.0 : 0.0)
                : Math.Clamp(clampedDone * 100.0 / fileSize, 0.0, 100.0);

            if (delta > 0)
            {
                var itemDt = Stopwatch.GetElapsedTime(entry.LastRateTimestamp, now).TotalSeconds;
                if (itemDt >= 0.05)
                {
                    var sample = (clampedDone - entry.LastRateBytes) / itemDt;
                    if (sample >= 0)
                    {
                        entry.StageBps = entry.StageBps.HasValue
                            ? EmaAlpha * sample + (1.0 - EmaAlpha) * entry.StageBps.Value
                            : sample;
                    }

                    entry.LastRateTimestamp = now;
                    entry.LastRateBytes = clampedDone;
                }
            }

            snapshotToReport = TryBuildSnapshotLocked(now, forceReport);
        }

        if (snapshotToReport is not null)
        {
            _progress?.Report(snapshotToReport);
        }
    }

    public void CompleteItem(TransferItemRecord record, bool forceReport = false)
    {
        ArgumentNullException.ThrowIfNull(record);

        TransferProgressSnapshot? snapshotToReport = null;
        lock (_sync)
        {
            var now = Stopwatch.GetTimestamp();
            var id = record.Item.Metadata.Id;
            var isBinary = record.Item.Kind == ItemTransferKind.BinaryFile;
            var size = isBinary ? (record.Item.Metadata.Size ?? 0) : 0;

            if (_activeItems.Remove(id, out var removed))
            {
                _lastCurrentFileName = removed.FileName;
                _lastCurrentRelPath = removed.RelativePath;
            }
            else
            {
                _lastCurrentFileName = record.Item.Metadata.Name;
                _lastCurrentRelPath = record.Item.RelativePath;
            }

            if (isBinary && _ledgers.TryGetValue(id, out var ledger))
            {
                if (ledger.DlStarted && !ledger.DlFinished)
                {
                    ledger.DlFinished = true;
                    _dlCompletedCount++;
                }

                if (ledger.UlStarted && !ledger.UlFinished)
                {
                    ledger.UlFinished = true;
                    _ulCompletedCount++;
                }
            }

            _processedCount++;
            switch (record.State)
            {
                case TransferItemState.Verified:
                    _verifiedCount++;
                    if (isBinary)
                    {
                        _sessionVerifiedBytes += size;
                        _terminalBinaryCount++;
                        _lastDlPct = 100;
                        _lastUlPct = 100;
                        _lastVerPct = 100;
                    }
                    break;

                case TransferItemState.Failed:
                    _failedCount++;
                    if (isBinary)
                    {
                        _terminalBinaryCount++;
                    }
                    break;

                case TransferItemState.OnHold:
                    _onHoldCount++;
                    break;

                case TransferItemState.Cancelled:
                    if (isBinary)
                    {
                        _terminalBinaryCount++;
                    }
                    break;
            }

            snapshotToReport = TryBuildSnapshotLocked(now, forceReport);
        }

        if (snapshotToReport is not null)
        {
            _progress?.Report(snapshotToReport);
        }
    }

    public void ReportNow()
    {
        if (_progress is null)
        {
            return;
        }

        TransferProgressSnapshot snapshot;
        lock (_sync)
        {
            snapshot = TryBuildSnapshotLocked(Stopwatch.GetTimestamp(), force: true)!;
        }

        _progress.Report(snapshot);
    }

    private static void UpdateGlobalStageRate(
        long nowTimestamp,
        long cumulativeBytes,
        ref long lastRateTimestamp,
        ref long lastRateBytes,
        ref double? emaBps)
    {
        var dt = Stopwatch.GetElapsedTime(lastRateTimestamp, nowTimestamp).TotalSeconds;
        if (dt < 0.05)
        {
            return;
        }

        var delta = cumulativeBytes - lastRateBytes;
        if (delta > 0)
        {
            var sample = delta / dt;
            emaBps = emaBps.HasValue
                ? EmaAlpha * sample + (1.0 - EmaAlpha) * emaBps.Value
                : sample;
        }

        lastRateTimestamp = nowTimestamp;
        lastRateBytes = cumulativeBytes;
    }

    private TransferProgressSnapshot? TryBuildSnapshotLocked(long nowTimestamp, bool force)
    {
        if (_progress is null)
        {
            return null;
        }

        if (!force && _lastReportTimestamp > 0 &&
            Stopwatch.GetElapsedTime(_lastReportTimestamp, nowTimestamp).TotalMilliseconds < ReportThrottleMs)
        {
            return null;
        }

        _lastReportTimestamp = nowTimestamp;

        var activeElapsed = GetActiveElapsedLocked(nowTimestamp);
        var activeSec = activeElapsed.TotalSeconds;

        double? effectiveBps = activeSec >= 0.5 && _sessionVerifiedBytes > 0
            ? _sessionVerifiedBytes / activeSec
            : null;

        double? dlBps = _dlEmaBps ?? (activeSec >= 0.25 && _totalDlBytes > 0 ? _totalDlBytes / activeSec : null);
        double? ulBps = _ulEmaBps ?? (activeSec >= 0.25 && _totalUlBytes > 0 ? _totalUlBytes / activeSec : null);
        double? verBps = _verEmaBps ?? (activeSec >= 0.25 && _totalVerBytes > 0 ? _totalVerBytes / activeSec : null);

        var copiedVerified = _alreadyVerifiedBytes + _sessionVerifiedBytes;
        long inFlightWeightedBytes = 0;

        int dlActiveFromItems = 0;
        int ulActiveFromItems = 0;
        int verActiveFromItems = 0;

        ActiveItemEntry? primary = null;
        var activeStatuses = new List<ActiveTransferStatus>(Math.Min(_activeItems.Count, MaxActiveTransfersInSnapshot));
        foreach (var item in _activeItems.Values.OrderByDescending(a => a.Sequence))
        {
            switch (item.Stage)
            {
                case TransferStage.WaitingQuota:
                case TransferStage.Downloading:
                case TransferStage.VerifyingDownload:
                    dlActiveFromItems++;
                    break;
                case TransferStage.Uploading:
                    ulActiveFromItems++;
                    break;
                case TransferStage.VerifyingDestination:
                    verActiveFromItems++;
                    break;
            }

            if (activeStatuses.Count < MaxActiveTransfersInSnapshot)
            {
                activeStatuses.Add(new ActiveTransferStatus(
                    item.SourceId,
                    item.FileName,
                    item.RelativePath,
                    item.Stage,
                    item.StagePercent,
                    item.StageBps,
                    item.IsRetryingOrThrottled,
                    item.RetryAttempt));
            }

            if (item.FileSize > 0)
            {
                var dlFrac = Math.Clamp((double)item.DlBytesDone / item.FileSize, 0.0, 1.0);
                var ulFrac = Math.Clamp((double)item.UlBytesDone / item.FileSize, 0.0, 1.0);
                var verFrac = Math.Clamp((double)item.VerBytesDone / item.FileSize, 0.0, 1.0);
                var weighted = 0.40 * dlFrac + 0.45 * ulFrac + 0.15 * verFrac;
                inFlightWeightedBytes += (long)Math.Round(item.FileSize * weighted);
            }

            primary ??= item;
        }

        if (primary is not null)
        {
            _lastCurrentFileName = primary.FileName;
            _lastCurrentRelPath = primary.RelativePath;
            _lastDlPct = primary.FileSize == 0
                ? (primary.Stage >= TransferStage.VerifyingDownload ? 100.0 : 0.0)
                : Math.Clamp(primary.DlBytesDone * 100.0 / primary.FileSize, 0.0, 100.0);
            _lastUlPct = primary.FileSize == 0
                ? (primary.Stage >= TransferStage.VerifyingDestination ? 100.0 : 0.0)
                : Math.Clamp(primary.UlBytesDone * 100.0 / primary.FileSize, 0.0, 100.0);
            _lastVerPct = primary.Stage switch
            {
                TransferStage.VerifyingDownload => 50.0,
                TransferStage.VerifyingDestination => primary.FileSize == 0 ? 50.0 : Math.Max(50.0, primary.StagePercent),
                TransferStage.Completed => 100.0,
                _ => 0.0
            };
        }

        var adapt = _concurrencyController?.GetSnapshot();
        var effDl = adapt?.EffectiveDownloadLimit ?? _configuredDlParallelism;
        var effUl = adapt?.EffectiveUploadLimit ?? _configuredUlParallelism;
        var effVer = adapt?.EffectiveVerifyLimit ?? _configuredVerParallelism;

        var dlActive = adapt?.DownloadActiveCount ?? dlActiveFromItems;
        var ulActive = adapt?.UploadActiveCount ?? ulActiveFromItems;
        var verActive = adapt?.VerifyActiveCount ?? verActiveFromItems;

        var dlQueueWaiting = Math.Max(0, _initialBinaryTotalCount - _dlStartedCount) + (adapt?.DownloadWaitingCount ?? 0);
        var ulQueueWaiting = Math.Max(0, _dlCompletedCount - _ulStartedCount) + (adapt?.UploadWaitingCount ?? 0);
        var verQueueWaiting = Math.Max(0, _ulCompletedCount - _verStartedCount) + (adapt?.VerifyWaitingCount ?? 0);

        var itemProgressPct = _totalCount == 0
            ? 100.0
            : Math.Clamp(_processedCount * 100.0 / _totalCount, 0.0, 100.0);

        var byteProgressPct = _totalTargetBytes > 0
            ? Math.Clamp((copiedVerified + inFlightWeightedBytes) * 100.0 / _totalTargetBytes, 0.0, 100.0)
            : itemProgressPct;

        var allProcessed = _processedCount >= _totalCount;
        var overallPct = allProcessed
            ? 100.0
            : _totalTargetBytes > 0
                ? Math.Clamp(byteProgressPct, 0.0, 99.9)
                : itemProgressPct;

        TimeSpan? eta = null;
        if (!allProcessed && activeSec >= 1.0 && (dlBps is > 0 || ulBps is > 0))
        {
            var remainingTargetSessionBytes = Math.Max(0, _totalTargetBytes - _alreadyVerifiedBytes);
            var remDlBytes = Math.Max(0, remainingTargetSessionBytes - _totalDlBytes);
            var remUlBytes = Math.Max(0, remainingTargetSessionBytes - _totalUlBytes);
            var remVerBytes = Math.Max(0, remainingTargetSessionBytes - _totalVerBytes);
            var remFiles = Math.Max(0, _initialBinaryTotalCount - _terminalBinaryCount);

            var remDlSec = (dlBps is > 0 && remDlBytes > 0) ? remDlBytes / dlBps.Value : 0.0;
            var remUlSec = (ulBps is > 0 && remUlBytes > 0) ? remUlBytes / ulBps.Value : 0.0;
            var remVerSec = (verBps is > 0 && remVerBytes > 0) ? remVerBytes / verBps.Value : 0.0;

            var bottleneckParallelism = Math.Max(1, Math.Min(effDl, Math.Min(effUl, effVer)));
            var overheadSec = remFiles * (0.04 / bottleneckParallelism);
            var bottleneckStageSec = Math.Max(remDlSec, Math.Max(remUlSec, remVerSec));
            var nonBottleneckOverlap = Math.Min(remDlSec, remUlSec) * 0.15;
            var rawEtaSec = bottleneckStageSec + nonBottleneckOverlap + overheadSec;

            if (rawEtaSec > 0)
            {
                _smoothedEtaSeconds = _smoothedEtaSeconds.HasValue
                    ? EmaAlpha * rawEtaSec + (1.0 - EmaAlpha) * _smoothedEtaSeconds.Value
                    : rawEtaSec;
                eta = TimeSpan.FromSeconds(_smoothedEtaSeconds.Value);
            }
        }

        var quotaSnapshot = _quotaManager.GetSnapshot();
        var waitingFiles = Math.Max(0, _initialBinaryTotalCount - _terminalBinaryCount - _activeItems.Count);
        var legacyDisplayBps = effectiveBps ?? ulBps ?? dlBps;

        return new TransferProgressSnapshot(
            CurrentFileName: _lastCurrentFileName,
            CurrentRelativePath: _lastCurrentRelPath,
            DownloadPercent: _lastDlPct,
            UploadPercent: _lastUlPct,
            VerifyPercent: _lastVerPct,
            OverallPercent: overallPct,
            ProcessedCount: _processedCount,
            TotalCount: _totalCount,
            VerifiedCount: _verifiedCount,
            FailedCount: _failedCount,
            OnHoldCount: _onHoldCount,
            BytesPerSecond: legacyDisplayBps,
            EstimatedRemaining: eta,
            QuotaSnapshot: quotaSnapshot,
            DownloadBytesPerSecond: dlBps,
            UploadBytesPerSecond: ulBps,
            VerifyBytesPerSecond: verBps,
            EffectiveBytesPerSecond: effectiveBps,
            Elapsed: activeElapsed,
            CopiedVerifiedBytes: copiedVerified,
            InFlightTransferredBytes: inFlightWeightedBytes,
            TotalTargetBytes: _totalTargetBytes,
            ByteProgressPercent: byteProgressPct,
            ItemProgressPercent: itemProgressPct,
            ActiveTransferCount: _activeItems.Count,
            WaitingFileCount: waitingFiles,
            ActiveTransfers: activeStatuses,
            DownloadActiveCount: dlActive,
            DownloadWaitingCount: dlQueueWaiting,
            ConfiguredDownloadParallelism: _configuredDlParallelism,
            EffectiveDownloadParallelism: effDl,
            UploadActiveCount: ulActive,
            UploadWaitingCount: ulQueueWaiting,
            ConfiguredUploadParallelism: _configuredUlParallelism,
            EffectiveUploadParallelism: effUl,
            VerifyActiveCount: verActive,
            VerifyWaitingCount: verQueueWaiting,
            ConfiguredVerifyParallelism: _configuredVerParallelism,
            EffectiveVerifyParallelism: effVer,
            IsRateLimitThrottling: adapt?.IsRateLimitThrottling ?? false,
            ThrottleEventCount: adapt?.ThrottleEventCount ?? 0,
            ApiRetryCount: adapt?.ApiRetryCount ?? 0,
            PeakTempUsedBytes: quotaSnapshot.PeakUsedBytes);
    }

    private TimeSpan GetActiveElapsedLocked(long nowTimestamp)
    {
        var effectiveNow = _pauseStartedTimestamp ?? nowTimestamp;
        var activeTicks = Math.Max(0, (effectiveNow - _startTimestamp) - _pausedAccumulatedTicks);
        return Stopwatch.GetElapsedTime(0, activeTicks);
    }
}
