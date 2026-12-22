using System.Security.Cryptography;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Transfer;

namespace DriveCopy.Core.Verification;

public enum AccountComparisonOutcome
{
    Matched = 0,
    MatchedByDistinctName = 1,
    GoogleNativeNameMatched = 2,
    MissingOnDestination = 3,
    SizeOrChecksumMismatch = 4,
    GoogleNativeOnlyOnSource = 5,
    ExcludedSystemFile = 6,
    ExcludedByExtensionFilter = 7,
    ExtraOnDestination = 8,
    ScanError = 9
}

public sealed record AccountDriveComparisonOptions(
    bool ExcludeSystemFiles = true,
    bool MediaFilesOnly = false,
    int MaxScanParallelism = DriveTreeScanner.DefaultScanParallelism,
    bool VerifySha256 = true);

public sealed record AccountComparisonProgress(
    string Phase,
    int SourceFoldersScanned,
    int SourceItemsDiscovered,
    int DestFoldersScanned,
    int DestItemsDiscovered,
    string CurrentFolderPath);

public sealed record AccountDriveComparisonEntry(
    AccountComparisonOutcome Outcome,
    string OutcomeLabel,
    string ItemCategory,
    string RelativePath,
    string FileName,
    string MimeType,
    long? SourceSizeBytes,
    long? DestSizeBytes,
    string VerificationMethod,
    string? SourceMd5,
    string? DestMd5,
    string? SourceSha256,
    string? DestSha256,
    string? SourceId,
    string? DestId,
    string? DestinationRelativePath,
    string? Reason);

public sealed record AccountDriveComparisonReport(
    string SourceRootName,
    string SourceRootPath,
    string SourceRootId,
    string EffectiveDestRootName,
    string EffectiveDestRootPath,
    string EffectiveDestRootId,
    bool WasDestSubfolderAutoAligned,
    DateTimeOffset ComparedAtUtc,
    AccountDriveComparisonOptions Options,
    int SourceFileCount,
    long SourceTotalBytes,
    int DestFileCount,
    long DestTotalBytes,
    int MatchedCount,
    int DistinctNameMatchedCount,
    int GoogleNativeMatchedCount,
    int MissingCount,
    int MismatchCount,
    int GoogleNativeSourceOnlyCount,
    int ExcludedSourceSystemFileCount,
    int ExcludedDestSystemFileCount,
    int ExcludedSystemFileTotalCount,
    int ExcludedByFilterSourceCount,
    int ExcludedByFilterDestCount,
    int ExtraOnDestCount,
    int ScanErrorCount,
    IReadOnlyList<AccountDriveComparisonEntry> Entries)
{
    public bool IsBinaryComplete => MissingCount == 0 && MismatchCount == 0 && ScanErrorCount == 0;
    public bool IsSafeToDeleteSource => IsBinaryComplete && GoogleNativeSourceOnlyCount == 0;
}

public sealed class AccountDriveComparisonSession
{
    public AccountDriveComparisonSession(
        ResolvedFolderInfo sourceRoot,
        ResolvedFolderInfo effectiveDestRoot,
        bool wasDestSubfolderAutoAligned,
        IReadOnlyList<ScannedItem> sourceItems,
        IReadOnlyList<ScannedItem> destItems,
        DateTimeOffset scannedAtUtc)
    {
        SourceRoot = sourceRoot ?? throw new ArgumentNullException(nameof(sourceRoot));
        EffectiveDestRoot = effectiveDestRoot ?? throw new ArgumentNullException(nameof(effectiveDestRoot));
        WasDestSubfolderAutoAligned = wasDestSubfolderAutoAligned;
        SourceItems = sourceItems ?? throw new ArgumentNullException(nameof(sourceItems));
        DestItems = destItems ?? throw new ArgumentNullException(nameof(destItems));
        ScannedAtUtc = scannedAtUtc;
    }

    public ResolvedFolderInfo SourceRoot { get; }
    public ResolvedFolderInfo EffectiveDestRoot { get; }
    public bool WasDestSubfolderAutoAligned { get; }
    public IReadOnlyList<ScannedItem> SourceItems { get; }
    public IReadOnlyList<ScannedItem> DestItems { get; }
    public DateTimeOffset ScannedAtUtc { get; }

    public AccountDriveComparisonReport Evaluate(AccountDriveComparisonOptions? options = null)
    {
        var opts = options ?? new AccountDriveComparisonOptions();
        var entries = new List<AccountDriveComparisonEntry>();

        var scanErrorCount = 0;
        var excludedSourceSys = 0;
        var excludedDestSys = 0;
        var excludedSourceFilter = 0;
        var excludedDestFilter = 0;

        var sourceNative = new List<ScannedItem>();
        var destNative = new List<ScannedItem>();
        var sourceBinary = new List<ScannedItem>();
        var destBinary = new List<ScannedItem>();

        foreach (var item in SourceItems)
        {
            if (item.Kind == ItemTransferKind.Folder)
            {
                continue;
            }

            if (item.Kind == ItemTransferKind.ScanFailed)
            {
                scanErrorCount++;
                entries.Add(CreateScanErrorEntry(item, isSource: true));
                continue;
            }

            if (opts.ExcludeSystemFiles && AccountDriveComparisonService.IsSystemNoiseFile(item.Metadata.Name))
            {
                excludedSourceSys++;
                entries.Add(CreateExcludedSystemEntry(item, isSource: true));
                continue;
            }

            if (opts.MediaFilesOnly && !AccountDriveComparisonService.IsMediaFile(item.Metadata.Name))
            {
                excludedSourceFilter++;
                entries.Add(CreateExcludedFilterEntry(item, isSource: true));
                continue;
            }

            if (IsGoogleNativeOrSpecial(item))
            {
                sourceNative.Add(item);
            }
            else
            {
                sourceBinary.Add(item);
            }
        }

        foreach (var item in DestItems)
        {
            if (item.Kind == ItemTransferKind.Folder)
            {
                continue;
            }

            if (item.Kind == ItemTransferKind.ScanFailed)
            {
                scanErrorCount++;
                entries.Add(CreateScanErrorEntry(item, isSource: false));
                continue;
            }

            if (opts.ExcludeSystemFiles && AccountDriveComparisonService.IsSystemNoiseFile(item.Metadata.Name))
            {
                excludedDestSys++;
                entries.Add(CreateExcludedSystemEntry(item, isSource: false));
                continue;
            }

            if (opts.MediaFilesOnly && !AccountDriveComparisonService.IsMediaFile(item.Metadata.Name))
            {
                excludedDestFilter++;
                entries.Add(CreateExcludedFilterEntry(item, isSource: false));
                continue;
            }

            if (IsGoogleNativeOrSpecial(item))
            {
                destNative.Add(item);
            }
            else
            {
                destBinary.Add(item);
            }
        }

        var sourceFileCount = sourceBinary.Count;
        var sourceTotalBytes = sourceBinary.Sum(s => s.Metadata.Size ?? 0L);
        var destFileCount = destBinary.Count;
        var destTotalBytes = destBinary.Sum(d => d.Metadata.Size ?? 0L);

        var matchedCount = 0;
        var distinctNameMatchedCount = 0;
        var googleNativeMatchedCount = 0;
        var missingCount = 0;
        var mismatchCount = 0;
        var googleNativeSourceOnlyCount = 0;
        var extraOnDestCount = 0;

        // Google Native / Special matching by (RelativePath, MimeType)
        var destNativeByPath = GroupByRelativePath(destNative);
        var consumedDestNativeIds = new HashSet<int>();
        var destNativeIndexed = destNative.Select((item, idx) => (Item: item, Index: idx)).ToList();
        var destNativeLookup = new Dictionary<string, List<(ScannedItem Item, int Index)>>(StringComparer.Ordinal);
        foreach (var tuple in destNativeIndexed)
        {
            if (!destNativeLookup.TryGetValue(tuple.Item.RelativePath, out var list))
            {
                list = [];
                destNativeLookup[tuple.Item.RelativePath] = list;
            }
            list.Add(tuple);
        }

        foreach (var src in sourceNative)
        {
            if (destNativeLookup.TryGetValue(src.RelativePath, out var candidates))
            {
                var match = candidates
                    .Where(c => !consumedDestNativeIds.Contains(c.Index) &&
                                string.Equals(c.Item.Metadata.MimeType, src.Metadata.MimeType, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(c => HasMatchingSourceAppProperty(c.Item.Metadata, src.Metadata.Id))
                    .FirstOrDefault();

                if (match.Item is not null)
                {
                    consumedDestNativeIds.Add(match.Index);
                    googleNativeMatchedCount++;
                    entries.Add(new AccountDriveComparisonEntry(
                        AccountComparisonOutcome.GoogleNativeNameMatched,
                        CoreStrings.AccountCompareOutcomeGoogleNativeNameMatched,
                        GetCategoryLabel(src),
                        src.RelativePath,
                        src.Metadata.Name,
                        src.Metadata.MimeType,
                        src.Metadata.Size,
                        match.Item.Metadata.Size,
                        "NameOnly",
                        src.Metadata.Md5Checksum,
                        match.Item.Metadata.Md5Checksum,
                        src.Metadata.Sha256Checksum,
                        match.Item.Metadata.Sha256Checksum,
                        src.Metadata.Id,
                        match.Item.Metadata.Id,
                        match.Item.RelativePath,
                        CoreStrings.AccountCompareReasonGoogleNativeNameOnly));
                    continue;
                }
            }

            googleNativeSourceOnlyCount++;
            entries.Add(new AccountDriveComparisonEntry(
                AccountComparisonOutcome.GoogleNativeOnlyOnSource,
                CoreStrings.AccountCompareOutcomeGoogleNativeOnlyOnSource,
                GetCategoryLabel(src),
                src.RelativePath,
                src.Metadata.Name,
                src.Metadata.MimeType,
                src.Metadata.Size,
                null,
                "NameOnly",
                src.Metadata.Md5Checksum,
                null,
                src.Metadata.Sha256Checksum,
                null,
                src.Metadata.Id,
                null,
                null,
                src.HoldReason ?? CoreStrings.AccountCompareReasonGoogleNativeSourceOnly));
        }

        foreach (var (dst, idx) in destNativeIndexed)
        {
            if (consumedDestNativeIds.Contains(idx))
            {
                continue;
            }

            extraOnDestCount++;
            entries.Add(new AccountDriveComparisonEntry(
                AccountComparisonOutcome.ExtraOnDestination,
                CoreStrings.AccountCompareOutcomeExtraOnDest,
                GetCategoryLabel(dst),
                dst.RelativePath,
                dst.Metadata.Name,
                dst.Metadata.MimeType,
                null,
                dst.Metadata.Size,
                "NameOnly",
                null,
                dst.Metadata.Md5Checksum,
                null,
                dst.Metadata.Sha256Checksum,
                null,
                dst.Metadata.Id,
                dst.RelativePath,
                CoreStrings.AccountCompareReasonExtraOnDest));
        }

        // Regular Binary Files: 6-pass duplicate-safe matching
        var srcUsed = new bool[sourceBinary.Count];
        var dstUsed = new bool[destBinary.Count];

        var dstByPath = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var dstByParent = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var j = 0; j < destBinary.Count; j++)
        {
            var d = destBinary[j];
            if (!dstByPath.TryGetValue(d.RelativePath, out var pathList))
            {
                pathList = [];
                dstByPath[d.RelativePath] = pathList;
            }
            pathList.Add(j);

            if (!dstByParent.TryGetValue(d.RelativeParentPath, out var parentList))
            {
                parentList = [];
                dstByParent[d.RelativeParentPath] = parentList;
            }
            parentList.Add(j);
        }

        // Pass 1: Exact Path + Size + Checksum (no conflicting SHA256/MD5)
        for (var i = 0; i < sourceBinary.Count; i++)
        {
            var src = sourceBinary[i];
            if (!src.Metadata.Size.HasValue || !dstByPath.TryGetValue(src.RelativePath, out var candidates))
            {
                continue;
            }

            var bestIdx = -1;
            var bestMethod = string.Empty;
            var bestPref = false;

            foreach (var j in candidates)
            {
                if (dstUsed[j])
                {
                    continue;
                }

                var dst = destBinary[j];
                if (!dst.Metadata.Size.HasValue || dst.Metadata.Size.Value != src.Metadata.Size.Value)
                {
                    continue;
                }

                if (!TryMatchCommonChecksum(src.Metadata, dst.Metadata, out var method))
                {
                    continue;
                }

                var pref = HasMatchingSourceAppProperty(dst.Metadata, src.Metadata.Id);
                if (bestIdx < 0 || (pref && !bestPref))
                {
                    bestIdx = j;
                    bestMethod = method;
                    bestPref = pref;
                }
            }

            if (bestIdx >= 0)
            {
                srcUsed[i] = true;
                dstUsed[bestIdx] = true;
                matchedCount++;
                var dst = destBinary[bestIdx];
                entries.Add(new AccountDriveComparisonEntry(
                    AccountComparisonOutcome.Matched,
                    CoreStrings.AccountCompareOutcomeMatched,
                    GetCategoryLabel(src),
                    src.RelativePath,
                    src.Metadata.Name,
                    src.Metadata.MimeType,
                    src.Metadata.Size,
                    dst.Metadata.Size,
                    bestMethod,
                    src.Metadata.Md5Checksum,
                    dst.Metadata.Md5Checksum,
                    src.Metadata.Sha256Checksum,
                    dst.Metadata.Sha256Checksum,
                    src.Metadata.Id,
                    dst.Metadata.Id,
                    dst.RelativePath,
                    null));
            }
        }

        // Pass 2: Exact Path + Size (when neither SHA256 nor MD5 is present on both sides)
        for (var i = 0; i < sourceBinary.Count; i++)
        {
            if (srcUsed[i])
            {
                continue;
            }

            var src = sourceBinary[i];
            if (!src.Metadata.Size.HasValue || !dstByPath.TryGetValue(src.RelativePath, out var candidates))
            {
                continue;
            }

            var bestIdx = -1;
            var bestPref = false;

            foreach (var j in candidates)
            {
                if (dstUsed[j])
                {
                    continue;
                }

                var dst = destBinary[j];
                if (!dst.Metadata.Size.HasValue || dst.Metadata.Size.Value != src.Metadata.Size.Value)
                {
                    continue;
                }

                if (src.Metadata.Size.Value > 0 && dst.Metadata.Size.Value == 0)
                {
                    continue;
                }

                if (HasCommonChecksumField(src.Metadata, dst.Metadata))
                {
                    continue;
                }

                var pref = HasMatchingSourceAppProperty(dst.Metadata, src.Metadata.Id);
                if (bestIdx < 0 || (pref && !bestPref))
                {
                    bestIdx = j;
                    bestPref = pref;
                }
            }

            if (bestIdx >= 0)
            {
                srcUsed[i] = true;
                dstUsed[bestIdx] = true;
                matchedCount++;
                var dst = destBinary[bestIdx];
                entries.Add(new AccountDriveComparisonEntry(
                    AccountComparisonOutcome.Matched,
                    CoreStrings.AccountCompareOutcomeMatched,
                    GetCategoryLabel(src),
                    src.RelativePath,
                    src.Metadata.Name,
                    src.Metadata.MimeType,
                    src.Metadata.Size,
                    dst.Metadata.Size,
                    "SizeOnly",
                    src.Metadata.Md5Checksum,
                    dst.Metadata.Md5Checksum,
                    src.Metadata.Sha256Checksum,
                    dst.Metadata.Sha256Checksum,
                    src.Metadata.Id,
                    dst.Metadata.Id,
                    dst.RelativePath,
                    null));
            }
        }

        // Pass 3: CreateDistinctName fallback in same parent folder using dc_src
        for (var i = 0; i < sourceBinary.Count; i++)
        {
            if (srcUsed[i])
            {
                continue;
            }

            var src = sourceBinary[i];
            if (!src.Metadata.Size.HasValue || !dstByParent.TryGetValue(src.RelativeParentPath, out var parentCandidates))
            {
                continue;
            }

            var matchedIdx = -1;
            var matchedMethod = "SizeOnly";

            foreach (var j in parentCandidates)
            {
                if (dstUsed[j])
                {
                    continue;
                }

                var dst = destBinary[j];
                if (!HasMatchingSourceAppProperty(dst.Metadata, src.Metadata.Id))
                {
                    continue;
                }

                if (!dst.Metadata.Size.HasValue || dst.Metadata.Size.Value != src.Metadata.Size.Value)
                {
                    continue;
                }

                if (HasConflictingChecksum(src.Metadata, dst.Metadata))
                {
                    continue;
                }

                if (TryMatchCommonChecksum(src.Metadata, dst.Metadata, out var checksumMethod))
                {
                    matchedMethod = checksumMethod;
                }
                else
                {
                    matchedMethod = "SizeOnly";
                }

                matchedIdx = j;
                break;
            }

            if (matchedIdx >= 0)
            {
                srcUsed[i] = true;
                dstUsed[matchedIdx] = true;
                matchedCount++;
                distinctNameMatchedCount++;
                var dst = destBinary[matchedIdx];
                entries.Add(new AccountDriveComparisonEntry(
                    AccountComparisonOutcome.MatchedByDistinctName,
                    CoreStrings.AccountCompareOutcomeMatchedByDistinctName,
                    GetCategoryLabel(src),
                    src.RelativePath,
                    src.Metadata.Name,
                    src.Metadata.MimeType,
                    src.Metadata.Size,
                    dst.Metadata.Size,
                    matchedMethod,
                    src.Metadata.Md5Checksum,
                    dst.Metadata.Md5Checksum,
                    src.Metadata.Sha256Checksum,
                    dst.Metadata.Sha256Checksum,
                    src.Metadata.Id,
                    dst.Metadata.Id,
                    dst.RelativePath,
                    CoreStrings.Format(CoreStrings.AccountCompareReasonDistinctName, dst.Metadata.Name)));
            }
        }

        // Pass 4: Size/Checksum Mismatch at same RelativePath
        for (var i = 0; i < sourceBinary.Count; i++)
        {
            if (srcUsed[i])
            {
                continue;
            }

            var src = sourceBinary[i];
            if (!dstByPath.TryGetValue(src.RelativePath, out var candidates))
            {
                continue;
            }

            var pairIdx = -1;
            foreach (var j in candidates)
            {
                if (!dstUsed[j])
                {
                    pairIdx = j;
                    break;
                }
            }

            if (pairIdx >= 0)
            {
                srcUsed[i] = true;
                dstUsed[pairIdx] = true;
                mismatchCount++;
                var dst = destBinary[pairIdx];
                var (method, reason) = DescribeMismatch(src.Metadata, dst.Metadata);
                entries.Add(new AccountDriveComparisonEntry(
                    AccountComparisonOutcome.SizeOrChecksumMismatch,
                    CoreStrings.AccountCompareOutcomeSizeOrChecksumMismatch,
                    GetCategoryLabel(src),
                    src.RelativePath,
                    src.Metadata.Name,
                    src.Metadata.MimeType,
                    src.Metadata.Size,
                    dst.Metadata.Size,
                    method,
                    src.Metadata.Md5Checksum,
                    dst.Metadata.Md5Checksum,
                    src.Metadata.Sha256Checksum,
                    dst.Metadata.Sha256Checksum,
                    src.Metadata.Id,
                    dst.Metadata.Id,
                    dst.RelativePath,
                    reason));
            }
        }

        // Pass 5: Missing on Destination
        for (var i = 0; i < sourceBinary.Count; i++)
        {
            if (srcUsed[i])
            {
                continue;
            }

            var src = sourceBinary[i];
            missingCount++;
            entries.Add(new AccountDriveComparisonEntry(
                AccountComparisonOutcome.MissingOnDestination,
                CoreStrings.AccountCompareOutcomeMissingOnDest,
                GetCategoryLabel(src),
                src.RelativePath,
                src.Metadata.Name,
                src.Metadata.MimeType,
                src.Metadata.Size,
                null,
                "-",
                src.Metadata.Md5Checksum,
                null,
                src.Metadata.Sha256Checksum,
                null,
                src.Metadata.Id,
                null,
                null,
                !string.IsNullOrWhiteSpace(src.HoldReason) ? src.HoldReason : CoreStrings.AccountCompareReasonMissingOnDest));
        }

        // Pass 6: Extra on Destination
        for (var j = 0; j < destBinary.Count; j++)
        {
            if (dstUsed[j])
            {
                continue;
            }

            var dst = destBinary[j];
            extraOnDestCount++;
            entries.Add(new AccountDriveComparisonEntry(
                AccountComparisonOutcome.ExtraOnDestination,
                CoreStrings.AccountCompareOutcomeExtraOnDest,
                GetCategoryLabel(dst),
                dst.RelativePath,
                dst.Metadata.Name,
                dst.Metadata.MimeType,
                null,
                dst.Metadata.Size,
                "-",
                null,
                dst.Metadata.Md5Checksum,
                null,
                dst.Metadata.Sha256Checksum,
                null,
                dst.Metadata.Id,
                dst.RelativePath,
                CoreStrings.AccountCompareReasonExtraOnDest));
        }

        var sortedEntries = entries
            .OrderBy(e => GetOutcomeSortOrder(e.Outcome))
            .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.SourceId ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(e => e.DestId ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        return new AccountDriveComparisonReport(
            SourceRoot.Name,
            SourceRoot.FullPath,
            SourceRoot.Id,
            EffectiveDestRoot.Name,
            EffectiveDestRoot.FullPath,
            EffectiveDestRoot.Id,
            WasDestSubfolderAutoAligned,
            DateTimeOffset.UtcNow,
            opts,
            sourceFileCount,
            sourceTotalBytes,
            destFileCount,
            destTotalBytes,
            matchedCount,
            distinctNameMatchedCount,
            googleNativeMatchedCount,
            missingCount,
            mismatchCount,
            googleNativeSourceOnlyCount,
            excludedSourceSys,
            excludedDestSys,
            excludedSourceSys + excludedDestSys,
            excludedSourceFilter,
            excludedDestFilter,
            extraOnDestCount,
            scanErrorCount,
            sortedEntries);
    }

    private static bool IsGoogleNativeOrSpecial(ScannedItem item) =>
        item.Metadata.IsGoogleWorkspaceNative ||
        item.Metadata.IsShortcut ||
        item.Kind is ItemTransferKind.OnHoldGoogleWorkspaceFormat or ItemTransferKind.OnHoldShortcut or ItemTransferKind.UnsupportedOtherSpecial;

    private static Dictionary<string, List<ScannedItem>> GroupByRelativePath(IEnumerable<ScannedItem> items)
    {
        var dict = new Dictionary<string, List<ScannedItem>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!dict.TryGetValue(item.RelativePath, out var list))
            {
                list = [];
                dict[item.RelativePath] = list;
            }
            list.Add(item);
        }
        return dict;
    }

    private static bool HasMatchingSourceAppProperty(DriveFileMetadata destMeta, string sourceId)
    {
        if (destMeta.AppProperties is null ||
            !destMeta.AppProperties.TryGetValue(DriveAppPropertiesHelper.SourceIdKey, out var dcSrc) ||
            string.IsNullOrWhiteSpace(dcSrc))
        {
            return false;
        }

        if (string.Equals(dcSrc, sourceId, StringComparison.Ordinal))
        {
            return true;
        }

        var normalized = DriveAppPropertiesHelper.NormalizeValue(DriveAppPropertiesHelper.SourceIdKey, sourceId);
        return string.Equals(dcSrc, normalized, StringComparison.Ordinal);
    }

    private static bool HasCommonChecksumField(DriveFileMetadata src, DriveFileMetadata dst) =>
        (!string.IsNullOrWhiteSpace(src.Sha256Checksum) && !string.IsNullOrWhiteSpace(dst.Sha256Checksum)) ||
        (!string.IsNullOrWhiteSpace(src.Md5Checksum) && !string.IsNullOrWhiteSpace(dst.Md5Checksum));

    private static bool HasConflictingChecksum(DriveFileMetadata src, DriveFileMetadata dst)
    {
        if (!string.IsNullOrWhiteSpace(src.Sha256Checksum) &&
            !string.IsNullOrWhiteSpace(dst.Sha256Checksum) &&
            !string.Equals(src.Sha256Checksum, dst.Sha256Checksum, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(src.Md5Checksum) &&
            !string.IsNullOrWhiteSpace(dst.Md5Checksum) &&
            !string.Equals(src.Md5Checksum, dst.Md5Checksum, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool TryMatchCommonChecksum(DriveFileMetadata src, DriveFileMetadata dst, out string verificationMethod)
    {
        verificationMethod = string.Empty;
        if (HasConflictingChecksum(src, dst))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(src.Sha256Checksum) && !string.IsNullOrWhiteSpace(dst.Sha256Checksum))
        {
            verificationMethod = "Size+SHA256";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(src.Md5Checksum) && !string.IsNullOrWhiteSpace(dst.Md5Checksum))
        {
            verificationMethod = "Size+MD5";
            return true;
        }

        return false;
    }

    private static (string Method, string Reason) DescribeMismatch(DriveFileMetadata src, DriveFileMetadata dst)
    {
        if (src.Size.HasValue && src.Size.Value > 0 && dst.Size == 0)
        {
            return ("SizeOnly", CoreStrings.AccountCompareReasonZeroByteDest);
        }

        if (src.Size != dst.Size)
        {
            var srcStr = src.Size?.ToString() ?? "?";
            var dstStr = dst.Size?.ToString() ?? "?";
            return ("SizeOnly", CoreStrings.Format(CoreStrings.AccountCompareReasonSizeMismatch, srcStr, dstStr));
        }

        if (!string.IsNullOrWhiteSpace(src.Sha256Checksum) &&
            !string.IsNullOrWhiteSpace(dst.Sha256Checksum) &&
            !string.Equals(src.Sha256Checksum, dst.Sha256Checksum, StringComparison.OrdinalIgnoreCase))
        {
            return ("Size+SHA256", CoreStrings.AccountCompareReasonSha256Mismatch);
        }

        if (!string.IsNullOrWhiteSpace(src.Md5Checksum) &&
            !string.IsNullOrWhiteSpace(dst.Md5Checksum) &&
            !string.Equals(src.Md5Checksum, dst.Md5Checksum, StringComparison.OrdinalIgnoreCase))
        {
            return ("Size+MD5", CoreStrings.AccountCompareReasonMd5Mismatch);
        }

        return ("SizeOnly", CoreStrings.AccountCompareReasonChecksumMismatch);
    }

    private static AccountDriveComparisonEntry CreateScanErrorEntry(ScannedItem item, bool isSource) =>
        new(
            AccountComparisonOutcome.ScanError,
            CoreStrings.AccountCompareOutcomeScanError,
            CoreStrings.LogCategoryScanFailed,
            item.RelativePath,
            item.Metadata.Name,
            item.Metadata.MimeType,
            isSource ? item.Metadata.Size : null,
            isSource ? null : item.Metadata.Size,
            "-",
            isSource ? item.Metadata.Md5Checksum : null,
            isSource ? null : item.Metadata.Md5Checksum,
            isSource ? item.Metadata.Sha256Checksum : null,
            isSource ? null : item.Metadata.Sha256Checksum,
            isSource ? item.Metadata.Id : null,
            isSource ? null : item.Metadata.Id,
            isSource ? null : item.RelativePath,
            item.HoldReason ?? CoreStrings.LogCategoryScanFailed);

    private static AccountDriveComparisonEntry CreateExcludedSystemEntry(ScannedItem item, bool isSource) =>
        new(
            AccountComparisonOutcome.ExcludedSystemFile,
            CoreStrings.AccountCompareOutcomeExcludedSystemFile,
            GetCategoryLabel(item),
            item.RelativePath,
            item.Metadata.Name,
            item.Metadata.MimeType,
            isSource ? item.Metadata.Size : null,
            isSource ? null : item.Metadata.Size,
            "-",
            isSource ? item.Metadata.Md5Checksum : null,
            isSource ? null : item.Metadata.Md5Checksum,
            isSource ? item.Metadata.Sha256Checksum : null,
            isSource ? null : item.Metadata.Sha256Checksum,
            isSource ? item.Metadata.Id : null,
            isSource ? null : item.Metadata.Id,
            isSource ? null : item.RelativePath,
            isSource ? CoreStrings.AccountCompareReasonSystemNoiseSource : CoreStrings.AccountCompareReasonSystemNoiseDest);

    private static AccountDriveComparisonEntry CreateExcludedFilterEntry(ScannedItem item, bool isSource) =>
        new(
            AccountComparisonOutcome.ExcludedByExtensionFilter,
            CoreStrings.AccountCompareOutcomeExcludedByExtensionFilter,
            GetCategoryLabel(item),
            item.RelativePath,
            item.Metadata.Name,
            item.Metadata.MimeType,
            isSource ? item.Metadata.Size : null,
            isSource ? null : item.Metadata.Size,
            "-",
            isSource ? item.Metadata.Md5Checksum : null,
            isSource ? null : item.Metadata.Md5Checksum,
            isSource ? item.Metadata.Sha256Checksum : null,
            isSource ? null : item.Metadata.Sha256Checksum,
            isSource ? item.Metadata.Id : null,
            isSource ? null : item.Metadata.Id,
            isSource ? null : item.RelativePath,
            isSource ? CoreStrings.AccountCompareReasonExtensionFilterSource : CoreStrings.AccountCompareReasonExtensionFilterDest);

    private static string GetCategoryLabel(ScannedItem item) => item.Kind switch
    {
        ItemTransferKind.Folder => CoreStrings.LogCategoryFolder,
        ItemTransferKind.BinaryFile => CoreStrings.LogCategoryBinaryFile,
        ItemTransferKind.OnHoldGoogleWorkspaceFormat => CoreStrings.LogCategoryGoogleWorkspace,
        ItemTransferKind.OnHoldShortcut => CoreStrings.LogCategoryShortcut,
        ItemTransferKind.OnHoldDownloadRestricted => CoreStrings.LogCategoryDownloadRestricted,
        ItemTransferKind.OnHoldUnknownSize => CoreStrings.LogCategoryUnknownSize,
        ItemTransferKind.UnsupportedOtherSpecial => CoreStrings.LogCategoryUnsupportedSpecial,
        ItemTransferKind.ScanFailed => CoreStrings.LogCategoryScanFailed,
        _ => CoreStrings.LogCategoryBinaryFile
    };

    private static int GetOutcomeSortOrder(AccountComparisonOutcome outcome) => outcome switch
    {
        AccountComparisonOutcome.ScanError => 0,
        AccountComparisonOutcome.MissingOnDestination => 1,
        AccountComparisonOutcome.SizeOrChecksumMismatch => 2,
        AccountComparisonOutcome.GoogleNativeOnlyOnSource => 3,
        AccountComparisonOutcome.ExtraOnDestination => 4,
        AccountComparisonOutcome.MatchedByDistinctName => 5,
        AccountComparisonOutcome.GoogleNativeNameMatched => 6,
        AccountComparisonOutcome.Matched => 7,
        AccountComparisonOutcome.ExcludedSystemFile => 8,
        AccountComparisonOutcome.ExcludedByExtensionFilter => 9,
        _ => 10
    };
}

/// <summary>
/// Read-only comparison service that scans a source Google Drive folder and a destination Google Drive folder
/// to verify binary completeness before deleting source data. Never creates, modifies, moves, or deletes Drive items.
/// </summary>
public static class AccountDriveComparisonService
{
    private static readonly HashSet<string> s_systemNoiseFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini",
        "Thumbs.db",
        ".DS_Store",
        "ehthumbs.db",
        "ehthumbs_vista.db"
    };

    private static readonly HashSet<string> s_mediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".heif", ".avif",
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf", ".pef", ".srw",
        ".mp4", ".mov", ".avi", ".mkv", ".mts", ".m2ts", ".wmv", ".webm", ".m4v", ".3gp", ".thm"
    };

    public static bool IsSystemNoiseFile(string fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && s_systemNoiseFiles.Contains(fileName.Trim());

    public static bool IsMediaFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var ext = Path.GetExtension(fileName.Trim());
        return !string.IsNullOrEmpty(ext) && s_mediaExtensions.Contains(ext);
    }

    private const string EmptyFileSha256Hex = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public static async Task<AccountDriveComparisonSession> ScanTreesAsync(
        IGoogleDriveClient sourceClient,
        string sourceFolderIdOrUrl,
        IGoogleDriveClient destClient,
        string destFolderIdOrUrl,
        int maxScanParallelism = DriveTreeScanner.DefaultScanParallelism,
        IProgress<AccountComparisonProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool verifySha256 = true)
    {
        ArgumentNullException.ThrowIfNull(sourceClient);
        ArgumentNullException.ThrowIfNull(destClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFolderIdOrUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFolderIdOrUrl);

        var resolver = new DriveFolderResolver();

        progress?.Report(new AccountComparisonProgress(CoreStrings.AccountComparePhaseResolving, 0, 0, 0, 0, string.Empty));

        var sourceRootTask = resolver.ResolveFolderAsync(sourceClient, sourceFolderIdOrUrl, cancellationToken);
        var destSelectedTask = resolver.ResolveFolderAsync(destClient, destFolderIdOrUrl, cancellationToken);
        await Task.WhenAll(sourceRootTask, destSelectedTask).ConfigureAwait(false);

        var sourceRoot = await sourceRootTask.ConfigureAwait(false);
        var destSelected = await destSelectedTask.ConfigureAwait(false);

        var (effectiveDestRoot, wasAutoAligned) = await ResolveEffectiveDestRootAsync(
            sourceRoot,
            destSelected,
            destClient,
            cancellationToken).ConfigureAwait(false);

        var srcFolders = 0;
        var srcItemsCount = 0;
        var dstFolders = 0;
        var dstItemsCount = 0;

        void ReportProgress(string folderPath)
        {
            progress?.Report(new AccountComparisonProgress(
                CoreStrings.AccountComparePhaseScanning,
                Volatile.Read(ref srcFolders),
                Volatile.Read(ref srcItemsCount),
                Volatile.Read(ref dstFolders),
                Volatile.Read(ref dstItemsCount),
                folderPath));
        }

        var srcProgress = new Progress<ScanProgress>(p =>
        {
            Volatile.Write(ref srcFolders, p.FoldersScanned);
            Volatile.Write(ref srcItemsCount, p.ItemsDiscovered);
            ReportProgress(p.CurrentFolderPath);
        });

        var dstProgress = new Progress<ScanProgress>(p =>
        {
            Volatile.Write(ref dstFolders, p.FoldersScanned);
            Volatile.Write(ref dstItemsCount, p.ItemsDiscovered);
            ReportProgress(p.CurrentFolderPath);
        });

        var scanner = new DriveTreeScanner(resolver, maxScanParallelism);
        var srcScanTask = scanner.ScanAsync(sourceClient, sourceRoot.Id, srcProgress, cancellationToken);
        var dstScanTask = scanner.ScanAsync(destClient, effectiveDestRoot.Id, dstProgress, cancellationToken);

        await Task.WhenAll(srcScanTask, dstScanTask).ConfigureAwait(false);

        var srcSummary = await srcScanTask.ConfigureAwait(false);
        var dstSummary = await dstScanTask.ConfigureAwait(false);

        progress?.Report(new AccountComparisonProgress(
            CoreStrings.AccountComparePhaseMatching,
            srcSummary.TotalFolderCount,
            srcSummary.Items.Count,
            dstSummary.TotalFolderCount,
            dstSummary.Items.Count,
            string.Empty));

        var normalizedSource = NormalizeRelativePaths(srcSummary.SourceRoot.Name, srcSummary.Items);
        var normalizedDest = NormalizeRelativePaths(dstSummary.SourceRoot.Name, dstSummary.Items);

        if (verifySha256)
        {
            await PopulateMissingSha256ForCandidatePairsAsync(
                sourceClient,
                normalizedSource,
                destClient,
                normalizedDest,
                maxScanParallelism,
                progress,
                srcSummary.TotalFolderCount,
                srcSummary.Items.Count,
                dstSummary.TotalFolderCount,
                dstSummary.Items.Count,
                cancellationToken).ConfigureAwait(false);
        }

        return new AccountDriveComparisonSession(
            sourceRoot,
            effectiveDestRoot,
            wasAutoAligned,
            normalizedSource,
            normalizedDest,
            DateTimeOffset.UtcNow);
    }

    public static async Task<AccountDriveComparisonReport> CompareAsync(
        IGoogleDriveClient sourceClient,
        string sourceFolderIdOrUrl,
        IGoogleDriveClient destClient,
        string destFolderIdOrUrl,
        AccountDriveComparisonOptions? options = null,
        IProgress<AccountComparisonProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new AccountDriveComparisonOptions();
        var session = await ScanTreesAsync(
            sourceClient,
            sourceFolderIdOrUrl,
            destClient,
            destFolderIdOrUrl,
            opts.MaxScanParallelism,
            progress,
            cancellationToken,
            opts.VerifySha256).ConfigureAwait(false);

        return session.Evaluate(opts);
    }

    private static async Task<(ResolvedFolderInfo EffectiveDestRoot, bool WasAutoAligned)> ResolveEffectiveDestRootAsync(
        ResolvedFolderInfo sourceRoot,
        ResolvedFolderInfo destSelected,
        IGoogleDriveClient destClient,
        CancellationToken cancellationToken)
    {
        if (string.Equals(sourceRoot.Name, destSelected.Name, StringComparison.OrdinalIgnoreCase))
        {
            return (destSelected, false);
        }

        var escapedId = destSelected.Id
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);
        var query = $"'{escapedId}' in parents and mimeType = '{DriveFileMetadata.FolderMimeType}' and trashed = false";

        var childFolders = new List<DriveFileMetadata>();
        string? pageToken = null;
        do
        {
            var page = await destClient
                .ListFilesPageAsync(query, pageToken, DriveTreeScanner.MaxDrivePageSize, cancellationToken)
                .ConfigureAwait(false);
            childFolders.AddRange(page.Files.Where(f => f.IsFolder));
            pageToken = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));

        var normalizedSourceId = DriveAppPropertiesHelper.NormalizeValue(DriveAppPropertiesHelper.SourceIdKey, sourceRoot.Id);

        DriveFileMetadata? matchedChild = childFolders.FirstOrDefault(f =>
            f.AppProperties is not null &&
            f.AppProperties.TryGetValue(DriveAppPropertiesHelper.SourceIdKey, out var dcSrc) &&
            (string.Equals(dcSrc, sourceRoot.Id, StringComparison.Ordinal) ||
             string.Equals(dcSrc, normalizedSourceId, StringComparison.Ordinal)));

        matchedChild ??= childFolders.FirstOrDefault(f =>
            string.Equals(f.Name, sourceRoot.Name, StringComparison.Ordinal));

        if (matchedChild is null)
        {
            var ignoreCaseMatches = childFolders
                .Where(f => string.Equals(f.Name, sourceRoot.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (ignoreCaseMatches.Count == 1)
            {
                matchedChild = ignoreCaseMatches[0];
            }
        }

        if (matchedChild is not null)
        {
            var alignedFullPath = destClient is ILocalPathDriveClient
                ? matchedChild.Id
                : $"{destSelected.FullPath} / {matchedChild.Name}";
            var aligned = new ResolvedFolderInfo(
                matchedChild.Id,
                matchedChild.Name,
                alignedFullPath,
                matchedChild);
            return (aligned, true);
        }

        return (destSelected, false);
    }

    private static async Task PopulateMissingSha256ForCandidatePairsAsync(
        IGoogleDriveClient sourceClient,
        List<ScannedItem> normalizedSource,
        IGoogleDriveClient destClient,
        List<ScannedItem> normalizedDest,
        int maxScanParallelism,
        IProgress<AccountComparisonProgress>? progress,
        int srcFoldersScanned,
        int srcItemsCount,
        int dstFoldersScanned,
        int dstItemsCount,
        CancellationToken cancellationToken)
    {
        var destByPath = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var j = 0; j < normalizedDest.Count; j++)
        {
            var d = normalizedDest[j];
            if (d.Kind != ItemTransferKind.BinaryFile || !d.Metadata.Size.HasValue || d.Metadata.Size.Value < 0)
            {
                continue;
            }

            if (!destByPath.TryGetValue(d.RelativePath, out var list))
            {
                list = [];
                destByPath[d.RelativePath] = list;
            }
            list.Add(j);
        }

        var targets = new HashSet<(bool IsSource, int Index)>();
        for (var i = 0; i < normalizedSource.Count; i++)
        {
            var src = normalizedSource[i];
            if (src.Kind != ItemTransferKind.BinaryFile || !src.Metadata.Size.HasValue || src.Metadata.Size.Value < 0)
            {
                continue;
            }

            if (!destByPath.TryGetValue(src.RelativePath, out var destCandidates))
            {
                continue;
            }

            foreach (var j in destCandidates)
            {
                var dst = normalizedDest[j];
                if (dst.Metadata.Size != src.Metadata.Size)
                {
                    continue;
                }

                var srcHasAny = !string.IsNullOrWhiteSpace(src.Metadata.Sha256Checksum) || !string.IsNullOrWhiteSpace(src.Metadata.Md5Checksum);
                var dstHasAny = !string.IsNullOrWhiteSpace(dst.Metadata.Sha256Checksum) || !string.IsNullOrWhiteSpace(dst.Metadata.Md5Checksum);
                if (srcHasAny && dstHasAny)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(src.Metadata.Sha256Checksum))
                {
                    targets.Add((true, i));
                }

                if (string.IsNullOrWhiteSpace(dst.Metadata.Sha256Checksum))
                {
                    targets.Add((false, j));
                }
            }
        }

        if (targets.Count == 0)
        {
            return;
        }

        progress?.Report(new AccountComparisonProgress(
            CoreStrings.AccountComparePhaseHashing,
            srcFoldersScanned,
            srcItemsCount,
            dstFoldersScanned,
            dstItemsCount,
            string.Empty));

        using var gate = new SemaphoreSlim(Math.Max(1, maxScanParallelism));
        var tasks = targets.Select(async target =>
        {
            var list = target.IsSource ? normalizedSource : normalizedDest;
            var client = target.IsSource ? sourceClient : destClient;
            var item = list[target.Index];
            var size = item.Metadata.Size ?? 0;

            if (size == 0)
            {
                list[target.Index] = item with
                {
                    Metadata = item.Metadata with { Sha256Checksum = EmptyFileSha256Hex }
                };
                return;
            }

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                progress?.Report(new AccountComparisonProgress(
                    CoreStrings.AccountComparePhaseHashing,
                    srcFoldersScanned,
                    srcItemsCount,
                    dstFoldersScanned,
                    dstItemsCount,
                    item.RelativePath));

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var sink = new IncrementalHashSinkStream(hasher);
                await client.DownloadToStreamAsync(item.Metadata.Id, sink, cancellationToken: cancellationToken).ConfigureAwait(false);
                var shaHex = Convert.ToHexStringLower(hasher.GetHashAndReset());

                list[target.Index] = item with
                {
                    Metadata = item.Metadata with { Sha256Checksum = shaHex }
                };
            }
            catch (Exception ex) when (ex is LocalFileSkipException or UnauthorizedAccessException or IOException)
            {
                var skipEx = LocalFileSystemErrorClassifier.CreateSkipException(ex, item.Metadata.Id);
                list[target.Index] = item with
                {
                    Kind = ItemTransferKind.ScanFailed,
                    HoldReason = skipEx.Message
                };
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static List<ScannedItem> NormalizeRelativePaths(string rootName, IReadOnlyList<ScannedItem> items)
    {
        var prefix = $"{rootName}/";
        var result = new List<ScannedItem>(items.Count);

        foreach (var item in items)
        {
            if (item.Depth == 0 && item.Kind != ItemTransferKind.ScanFailed)
            {
                result.Add(item with { RelativePath = string.Empty, RelativeParentPath = string.Empty });
                continue;
            }

            var relPath = item.RelativePath.StartsWith(prefix, StringComparison.Ordinal)
                ? item.RelativePath[prefix.Length..]
                : (string.Equals(item.RelativePath, rootName, StringComparison.Ordinal) ? string.Empty : item.RelativePath);

            var relParent = item.RelativeParentPath.StartsWith(prefix, StringComparison.Ordinal)
                ? item.RelativeParentPath[prefix.Length..]
                : (string.Equals(item.RelativeParentPath, rootName, StringComparison.Ordinal) ? string.Empty : item.RelativeParentPath);

            result.Add(item with
            {
                RelativePath = relPath,
                RelativeParentPath = relParent
            });
        }

        return result;
    }

    private sealed class IncrementalHashSinkStream(IncrementalHash hasher) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            hasher.AppendData(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) =>
            hasher.AppendData(buffer);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            hasher.AppendData(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hasher.AppendData(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
