using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Transfer;

namespace DriveCopy.Core.Verification;

public enum StructureComparisonOutcome
{
    Matched = 0,
    Renamed = 1,
    ExcludedOrHold = 2,
    Failed = 3,
    MissingOnDestination = 4,
    ExtraOrDuplicateOnDestination = 5,
    SizeOrChecksumMismatch = 6
}

public sealed record StructureComparisonEntry(
    string SourceRelativePath,
    string SourceName,
    string? DestinationRelativePath,
    string? DestinationName,
    string ItemCategory,
    string MimeType,
    long? SourceSizeBytes,
    long? DestSizeBytes,
    string? SourceId,
    string? DestId,
    string? ChecksumMethod,
    string? SourceChecksum,
    string? DestChecksum,
    StructureComparisonOutcome Outcome,
    string OutcomeLabel,
    string TransferState,
    string? DetailMessage);

public sealed record StructureComparisonReport(
    string JobId,
    DateTimeOffset ComparedAtUtc,
    int SourceFolderCount,
    int SourceBinaryFileCount,
    long SourceBinaryBytes,
    int SourceHoldCount,
    int SourceScanFailedCount,
    int DestFolderCount,
    int DestFileCount,
    long DestTotalBytes,
    int MatchedCount,
    int RenamedCount,
    int MissingCount,
    int MismatchCount,
    int DuplicateOrExtraCount,
    int ExcludedCount,
    int FailedCount,
    IReadOnlyList<StructureComparisonEntry> Entries)
{
    public bool IsStructureFullyMatched =>
        MissingCount == 0 &&
        MismatchCount == 0 &&
        DuplicateOrExtraCount == 0 &&
        FailedCount == 0 &&
        SourceScanFailedCount == 0;
}

/// <summary>
/// Read-only comparison service comparing source job records against the actual Google Drive
/// destination tree using strictly read-only metadata/list queries. Never modifies, deletes, or copies data.
/// </summary>
public static class JobStructureComparisonService
{
    public static async Task<StructureComparisonReport> CompareAsync(
        string jobId,
        IReadOnlyList<TransferItemRecord> sourceRecords,
        string destParentFolderId,
        IGoogleDriveClient destClient,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(sourceRecords);
        ArgumentException.ThrowIfNullOrWhiteSpace(destParentFolderId);
        ArgumentNullException.ThrowIfNull(destClient);

        // Identify destination root folder (Depth == 0)
        var rootSourceRec = sourceRecords.FirstOrDefault(r => r.Item.Kind == ItemTransferKind.Folder && r.Item.Depth == 0);
        DriveFileMetadata? destRootMeta = null;

        var destById = new Dictionary<string, (DriveFileMetadata Meta, string RelPath)>(StringComparer.Ordinal);
        var destBySourceAppProp = new Dictionary<string, List<(DriveFileMetadata Meta, string RelPath)>>(StringComparer.Ordinal);
        var destFolderCount = 0;
        var destFileCount = 0;
        long destTotalBytes = 0;

        if (rootSourceRec is not null)
        {
            if (!string.IsNullOrWhiteSpace(rootSourceRec.DestinationId))
            {
                try
                {
                    destRootMeta = await destClient.GetFileMetadataAsync(rootSourceRec.DestinationId, cancellationToken).ConfigureAwait(false);
                }
                catch (DriveApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    destRootMeta = null;
                }
            }

            var rootQuery = DriveAppPropertiesHelper.BuildAppPropertiesQuery(destParentFolderId, jobId, rootSourceRec.Item.Metadata.Id);
            var rootPage = await destClient.ListFilesPageAsync(rootQuery, null, 20, cancellationToken).ConfigureAwait(false);

            if (destRootMeta is null)
            {
                destRootMeta = rootPage.Files.FirstOrDefault();
            }

            foreach (var extraRoot in rootPage.Files)
            {
                if (destRootMeta is not null && string.Equals(extraRoot.Id, destRootMeta.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                RegisterDestItem(extraRoot, extraRoot.Name, destById, destBySourceAppProp);
                if (extraRoot.IsFolder)
                {
                    destFolderCount++;
                }
            }
        }

        if (destRootMeta is not null)
        {
            var queue = new Queue<(DriveFileMetadata Folder, string RelPath)>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { destRootMeta.Id };
            RegisterDestItem(destRootMeta, destRootMeta.Name, destById, destBySourceAppProp);
            if (destRootMeta.IsFolder)
            {
                destFolderCount++;
                queue.Enqueue((destRootMeta, destRootMeta.Name));
            }

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (folder, relPath) = queue.Dequeue();

                var escapedId = folder.Id.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
                var query = $"'{escapedId}' in parents and trashed = false";
                string? pageToken = null;

                do
                {
                    var page = await destClient.ListFilesPageAsync(
                        query,
                        pageToken,
                        DriveTreeScanner.MaxDrivePageSize,
                        cancellationToken).ConfigureAwait(false);

                    foreach (var child in page.Files)
                    {
                        var childRel = $"{relPath}/{child.Name}";
                        RegisterDestItem(child, childRel, destById, destBySourceAppProp);

                        if (child.IsFolder)
                        {
                            destFolderCount++;
                            if (visited.Add(child.Id))
                            {
                                queue.Enqueue((child, childRel));
                            }
                        }
                        else
                        {
                            destFileCount++;
                            destTotalBytes += child.Size ?? 0;
                        }
                    }

                    pageToken = page.NextPageToken;
                }
                while (!string.IsNullOrEmpty(pageToken));
            }
        }

        var entries = new List<StructureComparisonEntry>(sourceRecords.Count);
        var matchedDestIds = new HashSet<string>(StringComparer.Ordinal);

        int srcFolders = 0, srcBinaries = 0, srcHolds = 0, srcScanFailed = 0;
        long srcBinaryBytes = 0;
        int matchedCount = 0, renamedCount = 0, missingCount = 0, mismatchCount = 0, duplicateOrExtraCount = 0, excludedCount = 0, failedCount = 0;

        foreach (var rec in sourceRecords)
        {
            var meta = rec.Item.Metadata;
            var category = TransferEngine.FormatItemCategory(rec.Item.Kind);

            switch (rec.Item.Kind)
            {
                case ItemTransferKind.Folder:
                    srcFolders++;
                    break;
                case ItemTransferKind.BinaryFile:
                    srcBinaries++;
                    srcBinaryBytes += meta.Size ?? 0;
                    break;
                case ItemTransferKind.ScanFailed:
                    srcScanFailed++;
                    break;
                default:
                    srcHolds++;
                    break;
            }

            if (rec.Item.Kind == ItemTransferKind.ScanFailed || rec.State == TransferItemState.Failed)
            {
                failedCount++;
                entries.Add(new StructureComparisonEntry(
                    SourceRelativePath: rec.Item.RelativePath,
                    SourceName: meta.Name,
                    DestinationRelativePath: null,
                    DestinationName: rec.DestinationName,
                    ItemCategory: category,
                    MimeType: meta.MimeType,
                    SourceSizeBytes: meta.Size,
                    DestSizeBytes: null,
                    SourceId: meta.Id,
                    DestId: rec.DestinationId,
                    ChecksumMethod: rec.AlgorithmUsed?.ToString(),
                    SourceChecksum: rec.LocalSha256 ?? meta.Sha256Checksum ?? meta.Md5Checksum,
                    DestChecksum: rec.RemoteChecksum,
                    Outcome: StructureComparisonOutcome.Failed,
                    OutcomeLabel: CoreStrings.ComparisonStatusFailed,
                    TransferState: rec.State.ToString(),
                    DetailMessage: rec.ErrorMessage ?? rec.HoldReason));
                continue;
            }

            if (rec.Item.IsHold || rec.State == TransferItemState.OnHold)
            {
                excludedCount++;
                entries.Add(new StructureComparisonEntry(
                    SourceRelativePath: rec.Item.RelativePath,
                    SourceName: meta.Name,
                    DestinationRelativePath: null,
                    DestinationName: null,
                    ItemCategory: category,
                    MimeType: meta.MimeType,
                    SourceSizeBytes: meta.Size,
                    DestSizeBytes: null,
                    SourceId: meta.Id,
                    DestId: null,
                    ChecksumMethod: null,
                    SourceChecksum: meta.Sha256Checksum ?? meta.Md5Checksum,
                    DestChecksum: null,
                    Outcome: StructureComparisonOutcome.ExcludedOrHold,
                    OutcomeLabel: CoreStrings.ComparisonStatusExcludedOrHold,
                    TransferState: rec.State.ToString(),
                    DetailMessage: rec.HoldReason));
                continue;
            }

            // Locate matching destination item via DestinationId or appProperties[dc_src]
            List<(DriveFileMetadata Meta, string RelPath)>? candidates = null;
            if (!string.IsNullOrWhiteSpace(rec.DestinationId) && destById.TryGetValue(rec.DestinationId, out var directMatch))
            {
                candidates = [directMatch];
            }

            if (destBySourceAppProp.TryGetValue(meta.Id, out var appPropMatches) && appPropMatches.Count > 0)
            {
                candidates = appPropMatches;
            }

            if (candidates is null || candidates.Count == 0)
            {
                missingCount++;
                entries.Add(new StructureComparisonEntry(
                    SourceRelativePath: rec.Item.RelativePath,
                    SourceName: meta.Name,
                    DestinationRelativePath: null,
                    DestinationName: rec.DestinationName,
                    ItemCategory: category,
                    MimeType: meta.MimeType,
                    SourceSizeBytes: meta.Size,
                    DestSizeBytes: null,
                    SourceId: meta.Id,
                    DestId: rec.DestinationId,
                    ChecksumMethod: rec.AlgorithmUsed?.ToString(),
                    SourceChecksum: rec.LocalSha256 ?? meta.Sha256Checksum ?? meta.Md5Checksum,
                    DestChecksum: null,
                    Outcome: StructureComparisonOutcome.MissingOnDestination,
                    OutcomeLabel: CoreStrings.ComparisonStatusMissingOnDest,
                    TransferState: rec.State.ToString(),
                    DetailMessage: rec.ErrorMessage));
                continue;
            }

            foreach (var c in candidates)
            {
                matchedDestIds.Add(c.Meta.Id);
            }

            var primary = candidates[0];
            if (candidates.Count > 1)
            {
                duplicateOrExtraCount += candidates.Count - 1;
                entries.Add(new StructureComparisonEntry(
                    SourceRelativePath: rec.Item.RelativePath,
                    SourceName: meta.Name,
                    DestinationRelativePath: primary.RelPath,
                    DestinationName: primary.Meta.Name,
                    ItemCategory: category,
                    MimeType: meta.MimeType,
                    SourceSizeBytes: meta.Size,
                    DestSizeBytes: primary.Meta.Size,
                    SourceId: meta.Id,
                    DestId: primary.Meta.Id,
                    ChecksumMethod: rec.AlgorithmUsed?.ToString(),
                    SourceChecksum: rec.LocalSha256 ?? meta.Sha256Checksum ?? meta.Md5Checksum,
                    DestChecksum: primary.Meta.Sha256Checksum ?? primary.Meta.Md5Checksum,
                    Outcome: StructureComparisonOutcome.ExtraOrDuplicateOnDestination,
                    OutcomeLabel: CoreStrings.ComparisonStatusExtraOrDuplicateOnDest,
                    TransferState: rec.State.ToString(),
                    DetailMessage: $"Count={candidates.Count}"));
                continue;
            }

            // Binary file size & checksum verification
            if (rec.Item.Kind == ItemTransferKind.BinaryFile)
            {
                var sizeMismatch = meta.Size != primary.Meta.Size;
                var expectedSha = rec.LocalSha256 ?? meta.Sha256Checksum;
                var expectedMd5 = rec.LocalMd5 ?? meta.Md5Checksum;
                var shaMismatch = !string.IsNullOrWhiteSpace(expectedSha) &&
                    !string.IsNullOrWhiteSpace(primary.Meta.Sha256Checksum) &&
                    !string.Equals(expectedSha, primary.Meta.Sha256Checksum, StringComparison.OrdinalIgnoreCase);
                var md5Mismatch = !string.IsNullOrWhiteSpace(expectedMd5) &&
                    !string.IsNullOrWhiteSpace(primary.Meta.Md5Checksum) &&
                    !string.Equals(expectedMd5, primary.Meta.Md5Checksum, StringComparison.OrdinalIgnoreCase);

                if (sizeMismatch || shaMismatch || md5Mismatch)
                {
                    mismatchCount++;
                    entries.Add(new StructureComparisonEntry(
                        SourceRelativePath: rec.Item.RelativePath,
                        SourceName: meta.Name,
                        DestinationRelativePath: primary.RelPath,
                        DestinationName: primary.Meta.Name,
                        ItemCategory: category,
                        MimeType: meta.MimeType,
                        SourceSizeBytes: meta.Size,
                        DestSizeBytes: primary.Meta.Size,
                        SourceId: meta.Id,
                        DestId: primary.Meta.Id,
                        ChecksumMethod: rec.AlgorithmUsed?.ToString(),
                        SourceChecksum: expectedSha ?? expectedMd5,
                        DestChecksum: primary.Meta.Sha256Checksum ?? primary.Meta.Md5Checksum,
                        Outcome: StructureComparisonOutcome.SizeOrChecksumMismatch,
                        OutcomeLabel: CoreStrings.ComparisonStatusMismatch,
                        TransferState: rec.State.ToString(),
                        DetailMessage: sizeMismatch ? CoreStrings.Format(CoreStrings.VerificationSizeMismatch, meta.Size ?? -1, primary.Meta.Size ?? -1) : null));
                    continue;
                }
            }

            var isRenamed = !string.Equals(meta.Name, primary.Meta.Name, StringComparison.Ordinal);
            if (isRenamed)
            {
                renamedCount++;
            }
            else
            {
                matchedCount++;
            }

            var (algoLabel, srcCs, dstCs) = ResolveConsistentComparisonChecksums(rec, meta, primary.Meta);
            entries.Add(new StructureComparisonEntry(
                SourceRelativePath: rec.Item.RelativePath,
                SourceName: meta.Name,
                DestinationRelativePath: primary.RelPath,
                DestinationName: primary.Meta.Name,
                ItemCategory: category,
                MimeType: meta.MimeType,
                SourceSizeBytes: meta.Size,
                DestSizeBytes: primary.Meta.Size,
                SourceId: meta.Id,
                DestId: primary.Meta.Id,
                ChecksumMethod: algoLabel,
                SourceChecksum: srcCs,
                DestChecksum: dstCs,
                Outcome: isRenamed ? StructureComparisonOutcome.Renamed : StructureComparisonOutcome.Matched,
                OutcomeLabel: isRenamed ? CoreStrings.ComparisonStatusRenamed : CoreStrings.ComparisonStatusMatched,
                TransferState: rec.State.ToString(),
                DetailMessage: null));
        }

        // Report extra items found in the destination job tree that have no source match
        foreach (var (destId, (destMeta, destRelPath)) in destById)
        {
            if (matchedDestIds.Contains(destId))
            {
                continue;
            }

            duplicateOrExtraCount++;
            entries.Add(new StructureComparisonEntry(
                SourceRelativePath: string.Empty,
                SourceName: string.Empty,
                DestinationRelativePath: destRelPath,
                DestinationName: destMeta.Name,
                ItemCategory: destMeta.IsFolder ? CoreStrings.LogCategoryFolder : CoreStrings.LogCategoryBinaryFile,
                MimeType: destMeta.MimeType,
                SourceSizeBytes: null,
                DestSizeBytes: destMeta.Size,
                SourceId: destMeta.AppProperties is not null && destMeta.AppProperties.TryGetValue(DriveAppPropertiesHelper.SourceIdKey, out var srcProp) ? srcProp : null,
                DestId: destId,
                ChecksumMethod: null,
                SourceChecksum: null,
                DestChecksum: destMeta.Sha256Checksum ?? destMeta.Md5Checksum,
                Outcome: StructureComparisonOutcome.ExtraOrDuplicateOnDestination,
                OutcomeLabel: CoreStrings.ComparisonStatusExtraOrDuplicateOnDest,
                TransferState: string.Empty,
                DetailMessage: null));
        }

        return new StructureComparisonReport(
            JobId: jobId,
            ComparedAtUtc: DateTimeOffset.UtcNow,
            SourceFolderCount: srcFolders,
            SourceBinaryFileCount: srcBinaries,
            SourceBinaryBytes: srcBinaryBytes,
            SourceHoldCount: srcHolds,
            SourceScanFailedCount: srcScanFailed,
            DestFolderCount: destFolderCount,
            DestFileCount: destFileCount,
            DestTotalBytes: destTotalBytes,
            MatchedCount: matchedCount,
            RenamedCount: renamedCount,
            MissingCount: missingCount,
            MismatchCount: mismatchCount,
            DuplicateOrExtraCount: duplicateOrExtraCount,
            ExcludedCount: excludedCount,
            FailedCount: failedCount,
            Entries: entries);
    }

    private static void RegisterDestItem(
        DriveFileMetadata meta,
        string relPath,
        Dictionary<string, (DriveFileMetadata Meta, string RelPath)> byId,
        Dictionary<string, List<(DriveFileMetadata Meta, string RelPath)>> bySourceAppProp)
    {
        byId[meta.Id] = (meta, relPath);
        if (meta.AppProperties is not null &&
            meta.AppProperties.TryGetValue(DriveAppPropertiesHelper.SourceIdKey, out var srcId) &&
            !string.IsNullOrWhiteSpace(srcId))
        {
            if (!bySourceAppProp.TryGetValue(srcId, out var list))
            {
                list = [];
                bySourceAppProp[srcId] = list;
            }

            list.Add((meta, relPath));
        }
    }

    private static (string? Algo, string? SourceCs, string? DestCs) ResolveConsistentComparisonChecksums(
        TransferItemRecord rec,
        DriveFileMetadata srcMeta,
        DriveFileMetadata dstMeta)
    {
        if (rec.Item.Kind != ItemTransferKind.BinaryFile)
        {
            return (null, null, null);
        }

        var algo = rec.AlgorithmUsed;
        if (algo == ChecksumAlgorithm.Md5)
        {
            return ("Md5", rec.LocalMd5 ?? srcMeta.Md5Checksum, dstMeta.Md5Checksum ?? rec.RemoteChecksum);
        }

        var sha = rec.LocalSha256 ?? srcMeta.Sha256Checksum;
        var dstSha = dstMeta.Sha256Checksum ?? (algo is ChecksumAlgorithm.Sha256 or ChecksumAlgorithm.StreamSha256 ? rec.RemoteChecksum : null);
        return (algo?.ToString(), sha, dstSha);
    }
}
