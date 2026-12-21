using DriveCopy.Core.Drive;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;

namespace DriveCopy.Core.Persistence;

public enum JobStatus
{
    Pending = 0,
    Running = 1,
    Paused = 2,
    CompletedVerified = 3,
    CompletedWithIssues = 4,
    Cancelled = 5
}

public sealed record PersistedJobRecord(
    string JobId,
    string SourceFolderId,
    string SourceFolderName,
    string SourceFolderPath,
    string DestParentId,
    string DestFolderName,
    string DestFolderPath,
    string TempDir,
    long MaxQuotaBytes,
    int MaxParallelism,
    OversizeFilePolicy OversizePolicy,
    DestinationConflictPolicy ConflictPolicy,
    JobStatus Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    int? DownloadParallelism = null,
    int? UploadParallelism = null,
    int? VerifyParallelism = null)
{
    public int EffectiveDownloadParallelism => Math.Clamp(DownloadParallelism ?? MaxParallelism, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);
    public int EffectiveUploadParallelism => Math.Clamp(UploadParallelism ?? MaxParallelism, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);
    public int EffectiveVerifyParallelism => Math.Clamp(VerifyParallelism ?? MaxParallelism, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);
}

public sealed record PersistedJobItemRecord(
    string JobId,
    string SourceId,
    string SourceParentId,
    string RelativePath,
    string Name,
    string MimeType,
    ItemTransferKind Kind,
    int Depth,
    long? SourceSize,
    DateTimeOffset? SourceModifiedUtc,
    string? SourceSha256,
    string? SourceMd5,
    string? DestId,
    string? DestName,
    TransferItemState State,
    string? HoldReason,
    string? ErrorMessage,
    string? LocalSha256,
    string? LocalMd5,
    string? RemoteChecksum,
    ChecksumAlgorithm? AlgorithmUsed,
    int RetryCount,
    string? TempFilePath,
    string? EncryptedUploadSessionKey,
    DateTimeOffset UpdatedAtUtc)
{
    public TransferItemRecord ToTransferItemRecord()
    {
        var metadata = new DriveFileMetadata
        {
            Id = SourceId,
            Name = Name,
            MimeType = MimeType,
            Parents = string.IsNullOrEmpty(SourceParentId) ? [] : [SourceParentId],
            Size = SourceSize,
            ModifiedTime = SourceModifiedUtc,
            Sha256Checksum = SourceSha256,
            Md5Checksum = SourceMd5
        };

        var scanned = new ScannedItem(
            metadata,
            SourceParentId,
            RelativePath,
            GetParentRelativePath(RelativePath),
            Depth,
            Kind,
            HoldReason);

        return new TransferItemRecord
        {
            Item = scanned,
            State = State,
            DestinationId = DestId,
            DestinationName = DestName,
            AlgorithmUsed = AlgorithmUsed,
            LocalSha256 = LocalSha256,
            LocalMd5 = LocalMd5,
            RemoteChecksum = RemoteChecksum,
            ErrorMessage = ErrorMessage,
            HoldReason = HoldReason,
            RetryCount = RetryCount,
            TempFilePath = TempFilePath,
            EncryptedUploadSessionKey = EncryptedUploadSessionKey,
            UpdatedAtUtc = UpdatedAtUtc
        };
    }

    public static PersistedJobItemRecord FromTransferItemRecord(string jobId, TransferItemRecord rec) =>
        new(
            JobId: jobId,
            SourceId: rec.Item.Metadata.Id,
            SourceParentId: rec.Item.SourceParentId,
            RelativePath: rec.Item.RelativePath,
            Name: rec.Item.Metadata.Name,
            MimeType: rec.Item.Metadata.MimeType,
            Kind: rec.Item.Kind,
            Depth: rec.Item.Depth,
            SourceSize: rec.Item.Metadata.Size,
            SourceModifiedUtc: rec.Item.Metadata.ModifiedTime,
            SourceSha256: rec.Item.Metadata.Sha256Checksum,
            SourceMd5: rec.Item.Metadata.Md5Checksum,
            DestId: rec.DestinationId,
            DestName: rec.DestinationName,
            State: rec.State,
            HoldReason: rec.HoldReason,
            ErrorMessage: rec.ErrorMessage,
            LocalSha256: rec.LocalSha256,
            LocalMd5: rec.LocalMd5,
            RemoteChecksum: rec.RemoteChecksum,
            AlgorithmUsed: rec.AlgorithmUsed,
            RetryCount: rec.RetryCount,
            TempFilePath: rec.TempFilePath,
            EncryptedUploadSessionKey: rec.EncryptedUploadSessionKey,
            UpdatedAtUtc: rec.UpdatedAtUtc);

    private static string GetParentRelativePath(string relativePath)
    {
        var idx = relativePath.LastIndexOf('/');
        return idx <= 0 ? string.Empty : relativePath[..idx];
    }
}

public sealed record TransferLogEntry(
    long LogId,
    string JobId,
    DateTimeOffset TimestampUtc,
    string SourceId,
    string SourcePath,
    string? DestId,
    string? DestPath,
    string FileName,
    long? SizeBytes,
    string? ChecksumAlgorithm,
    string? ChecksumValue,
    string DownloadStatus,
    string UploadStatus,
    string VerifyStatus,
    int RetryCount,
    TransferItemState OutcomeState,
    string? Message,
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
    string? MimeType = null,
    string? ItemCategory = null,
    string? ConfiguredParallelism = null,
    string? EffectiveParallelism = null,
    double? DownloadWaitMs = null,
    double? UploadWaitMs = null,
    double? VerifyWaitMs = null,
    double? AvgVerifyBps = null,
    int? ThrottleCount = null,
    long? PeakTempBytes = null,
    string? ExclusionReason = null,
    string? ComparisonStatus = null);

public sealed record HistoricalTransferStats(
    int SampleJobCount,
    long SampleVerifiedBytes,
    int SampleVerifiedItems,
    double EffectiveBytesPerSecond,
    double OverheadSecondsPerItem,
    int ReferenceParallelism);
