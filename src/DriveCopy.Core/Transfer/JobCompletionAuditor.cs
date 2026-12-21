using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;

namespace DriveCopy.Core.Transfer;

public enum JobCompletionOutcome
{
    CompleteSuccess = 0,
    CompletedWithHolds = 1,
    CompletedWithFailures = 2,
    Incomplete = 3
}

public sealed record JobCompletionAuditResult(
    JobCompletionOutcome Outcome,
    bool HierarchyConsistent,
    int TotalItems,
    int FoldersVerified,
    int FilesVerified,
    int FailedCount,
    int OnHoldCount,
    int CancelledCount,
    int UnverifiedCount,
    long ExpectedBinaryBytes,
    long VerifiedBinaryBytes,
    string SummaryMessage);

/// <summary>
/// Audits completed or interrupted jobs for folder hierarchy consistency, source-to-destination ID mapping,
/// file/folder counts, verified byte totals, and ensures "CompleteSuccess" is never reported when
/// any hold, failure, cancellation, or unverified item remains.
/// </summary>
public static class JobCompletionAuditor
{
    public static JobCompletionAuditResult Audit(
        IReadOnlyList<TransferItemRecord> records,
        IReadOnlyDictionary<string, string> folderIdMap,
        bool wasCancelled = false)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(folderIdMap);

        var foldersVerified = 0;
        var filesVerified = 0;
        var failedCount = 0;
        var onHoldCount = 0;
        var cancelledCount = 0;
        var unverifiedCount = 0;
        long expectedBinaryBytes = 0;
        long verifiedBinaryBytes = 0;
        var hierarchyConsistent = true;

        foreach (var rec in records)
        {
            var isFolder = rec.Item.Kind == ItemTransferKind.Folder;
            var isBinary = rec.Item.Kind == ItemTransferKind.BinaryFile;

            if (isBinary && rec.Item.Metadata.Size.HasValue)
            {
                expectedBinaryBytes += rec.Item.Metadata.Size.Value;
            }

            switch (rec.State)
            {
                case TransferItemState.Verified:
                    if (isFolder)
                    {
                        if (string.IsNullOrWhiteSpace(rec.DestinationId) ||
                            !folderIdMap.TryGetValue(rec.Item.Metadata.Id, out var mappedId) ||
                            !string.Equals(mappedId, rec.DestinationId, StringComparison.Ordinal))
                        {
                            hierarchyConsistent = false;
                            unverifiedCount++;
                        }
                        else if (rec.Item.Depth > 0 && !folderIdMap.ContainsKey(rec.Item.SourceParentId))
                        {
                            hierarchyConsistent = false;
                            unverifiedCount++;
                        }
                        else
                        {
                            foldersVerified++;
                        }
                    }
                    else if (isBinary)
                    {
                        if (string.IsNullOrWhiteSpace(rec.DestinationId))
                        {
                            unverifiedCount++;
                        }
                        else
                        {
                            filesVerified++;
                            verifiedBinaryBytes += rec.Item.Metadata.Size ?? 0;
                        }
                    }
                    else
                    {
                        unverifiedCount++;
                    }
                    break;

                case TransferItemState.Failed:
                    if (isFolder)
                    {
                        hierarchyConsistent = false;
                    }

                    failedCount++;
                    break;

                case TransferItemState.OnHold:
                    if (rec.Item.Kind == ItemTransferKind.ScanFailed)
                    {
                        hierarchyConsistent = false;
                        failedCount++;
                    }
                    else
                    {
                        onHoldCount++;
                    }
                    break;

                case TransferItemState.Cancelled:
                    if (isFolder)
                    {
                        hierarchyConsistent = false;
                    }

                    cancelledCount++;
                    break;

                default: // Pending or InProgress
                    if (isFolder)
                    {
                        hierarchyConsistent = false;
                    }

                    unverifiedCount++;
                    break;
            }
        }

        JobCompletionOutcome outcome;
        string summary;

        if (!wasCancelled &&
            hierarchyConsistent &&
            failedCount == 0 &&
            onHoldCount == 0 &&
            cancelledCount == 0 &&
            unverifiedCount == 0)
        {
            outcome = JobCompletionOutcome.CompleteSuccess;
            summary = CoreStrings.Format(
                CoreStrings.AuditCompleteSuccess,
                foldersVerified,
                filesVerified,
                verifiedBinaryBytes);
        }
        else if (!wasCancelled &&
                 hierarchyConsistent &&
                 failedCount == 0 &&
                 cancelledCount == 0 &&
                 unverifiedCount == 0 &&
                 onHoldCount > 0)
        {
            outcome = JobCompletionOutcome.CompletedWithHolds;
            summary = CoreStrings.Format(
                CoreStrings.AuditCompletedWithHolds,
                foldersVerified,
                filesVerified,
                onHoldCount);
        }
        else if (failedCount > 0)
        {
            outcome = JobCompletionOutcome.CompletedWithFailures;
            summary = CoreStrings.Format(
                CoreStrings.AuditCompletedWithFailures,
                foldersVerified + filesVerified,
                failedCount,
                onHoldCount,
                cancelledCount + unverifiedCount);
        }
        else
        {
            outcome = JobCompletionOutcome.Incomplete;
            summary = wasCancelled
                ? CoreStrings.TransferCancelled
                : !hierarchyConsistent
                    ? CoreStrings.AuditHierarchyMismatch
                    : CoreStrings.Format(
                        CoreStrings.AuditCompletedWithFailures,
                        foldersVerified + filesVerified,
                        failedCount,
                        onHoldCount,
                        cancelledCount + unverifiedCount);
        }

        return new JobCompletionAuditResult(
            Outcome: outcome,
            HierarchyConsistent: hierarchyConsistent,
            TotalItems: records.Count,
            FoldersVerified: foldersVerified,
            FilesVerified: filesVerified,
            FailedCount: failedCount,
            OnHoldCount: onHoldCount,
            CancelledCount: cancelledCount,
            UnverifiedCount: unverifiedCount,
            ExpectedBinaryBytes: expectedBinaryBytes,
            VerifiedBinaryBytes: verifiedBinaryBytes,
            SummaryMessage: summary);
    }
}
