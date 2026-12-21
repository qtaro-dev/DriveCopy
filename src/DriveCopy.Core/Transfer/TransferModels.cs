using DriveCopy.Core.Scanning;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Verification;

namespace DriveCopy.Core.Transfer;

public enum OversizeFilePolicy
{
    Hold = 0,
    ChunkedStream = 1
}

public enum DestinationConflictPolicy
{
    CreateDistinctName = 0,
    Hold = 1
}

public enum TransferItemState
{
    Pending = 0,
    InProgress = 1,
    Verified = 2,
    Failed = 3,
    OnHold = 4,
    Cancelled = 5
}

public enum TransferStage
{
    WaitingQuota = 0,
    Downloading = 1,
    VerifyingDownload = 2,
    Uploading = 3,
    VerifyingDestination = 4,
    Completed = 5
}

public sealed record ActiveTransferStatus(
    string SourceId,
    string FileName,
    string RelativePath,
    TransferStage Stage,
    double ProgressPercent,
    double? BytesPerSecond,
    bool IsRetryingOrThrottled = false,
    int RetryAttempt = 0);

public sealed record TransferOptions
{
    public const int DefaultUploadChunkSizeBytes = 32 * 1024 * 1024; // 32 MiB (128 * 256 KiB)
    public const int MinParallelism = 1;
    public const int MaxAllowedParallelism = 10;
    public const int MaxAllowedStageParallelism = 10;
    public const int DefaultStageParallelism = 5;

    public string JobId { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public int MaxParallelism { get; init; } = 1;
    public int? DownloadParallelism { get; init; }
    public int? UploadParallelism { get; init; }
    public int? VerifyParallelism { get; init; }
    public OversizeFilePolicy OversizePolicy { get; init; } = OversizeFilePolicy.Hold;
    public DestinationConflictPolicy ConflictPolicy { get; init; } = DestinationConflictPolicy.CreateDistinctName;
    public int UploadChunkSizeBytes { get; init; } = DefaultUploadChunkSizeBytes;
    public bool EnableInlineUncertainUploadRecovery { get; init; } = true;

    public int EffectiveDownloadParallelism => Math.Clamp(DownloadParallelism ?? MaxParallelism, MinParallelism, MaxAllowedStageParallelism);
    public int EffectiveUploadParallelism => Math.Clamp(UploadParallelism ?? MaxParallelism, MinParallelism, MaxAllowedStageParallelism);
    public int EffectiveVerifyParallelism => Math.Clamp(VerifyParallelism ?? MaxParallelism, MinParallelism, MaxAllowedStageParallelism);
}

public sealed record TransferItemRecord
{
    public required ScannedItem Item { get; init; }
    public TransferItemState State { get; set; }
    public string? DestinationId { get; set; }
    public string? DestinationName { get; set; }
    public ChecksumAlgorithm? AlgorithmUsed { get; set; }
    public string? LocalSha256 { get; set; }
    public string? LocalMd5 { get; set; }
    public string? RemoteChecksum { get; set; }
    public string? ErrorMessage { get; set; }
    public string? HoldReason { get; set; }
    public int RetryCount { get; set; }
    public string? TempFilePath { get; set; }
    public string? EncryptedUploadSessionKey { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record TransferProgressSnapshot(
    string? CurrentFileName,
    string? CurrentRelativePath,
    double DownloadPercent,
    double UploadPercent,
    double VerifyPercent,
    double OverallPercent,
    int ProcessedCount,
    int TotalCount,
    int VerifiedCount,
    int FailedCount,
    int OnHoldCount,
    double? BytesPerSecond,
    TimeSpan? EstimatedRemaining,
    TempQuotaSnapshot QuotaSnapshot,
    double? DownloadBytesPerSecond = null,
    double? UploadBytesPerSecond = null,
    double? VerifyBytesPerSecond = null,
    double? EffectiveBytesPerSecond = null,
    TimeSpan Elapsed = default,
    long CopiedVerifiedBytes = 0,
    long InFlightTransferredBytes = 0,
    long TotalTargetBytes = 0,
    double ByteProgressPercent = 0,
    double ItemProgressPercent = 0,
    int ActiveTransferCount = 0,
    int WaitingFileCount = 0,
    IReadOnlyList<ActiveTransferStatus>? ActiveTransfers = null,
    int DownloadActiveCount = 0,
    int DownloadWaitingCount = 0,
    int ConfiguredDownloadParallelism = 1,
    int EffectiveDownloadParallelism = 1,
    int UploadActiveCount = 0,
    int UploadWaitingCount = 0,
    int ConfiguredUploadParallelism = 1,
    int EffectiveUploadParallelism = 1,
    int VerifyActiveCount = 0,
    int VerifyWaitingCount = 0,
    int ConfiguredVerifyParallelism = 1,
    int EffectiveVerifyParallelism = 1,
    bool IsRateLimitThrottling = false,
    int ThrottleEventCount = 0,
    int ApiRetryCount = 0,
    long PeakTempUsedBytes = 0);

public sealed record TransferExecutionResult(
    string JobId,
    bool IsFullyVerified,
    bool WasCancelled,
    IReadOnlyList<TransferItemRecord> Records,
    IReadOnlyDictionary<string, string> FolderIdMap,
    string SummaryMessage,
    JobCompletionAuditResult? AuditResult = null);
