using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Security;

namespace DriveCopy.Core.Scanning;

public enum ItemTransferKind
{
    Folder = 0,
    BinaryFile = 1,
    OnHoldGoogleWorkspaceFormat = 2,
    OnHoldShortcut = 3,
    OnHoldDownloadRestricted = 4,
    OnHoldUnknownSize = 5,
    UnsupportedOtherSpecial = 6,
    ScanFailed = 7
}

public sealed record ScanCategoryBreakdown(
    int FolderCount,
    int SubfolderCount,
    int BinaryFileCount,
    int GoogleWorkspaceCount,
    int ShortcutCount,
    int DownloadRestrictedCount,
    int UnknownSizeCount,
    int OtherSpecialCount,
    int ScanFailedCount)
{
    public int OnHoldCount =>
        GoogleWorkspaceCount + ShortcutCount + DownloadRestrictedCount + UnknownSizeCount + OtherSpecialCount;

    public int UnsupportedCount => OnHoldCount + ScanFailedCount;
}

public sealed record ScannedItem(
    DriveFileMetadata Metadata,
    string SourceParentId,
    string RelativePath,
    string RelativeParentPath,
    int Depth,
    ItemTransferKind Kind,
    string? HoldReason = null)
{
    public bool IsHold => Kind is not (ItemTransferKind.Folder or ItemTransferKind.BinaryFile);
}

public sealed record ScanProgress(
    int FoldersScanned,
    int ItemsDiscovered,
    string CurrentFolderPath);

public sealed record ScanSummary(
    ResolvedFolderInfo SourceRoot,
    IReadOnlyList<ScannedItem> Items,
    int TotalFolderCount,
    int TotalBinaryFileCount,
    long TotalBinaryBytes,
    int TotalHoldCount,
    ScanCategoryBreakdown? CategoryBreakdown = null)
{
    public ScanCategoryBreakdown EffectiveBreakdown =>
        CategoryBreakdown ?? ComputeBreakdown(Items);

    public static ScanCategoryBreakdown ComputeBreakdown(IReadOnlyList<ScannedItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var folders = 0;
        var subfolders = 0;
        var binaries = 0;
        var workspace = 0;
        var shortcuts = 0;
        var restricted = 0;
        var unknownSize = 0;
        var otherSpecial = 0;
        var scanFailed = 0;

        foreach (var item in items)
        {
            switch (item.Kind)
            {
                case ItemTransferKind.Folder:
                    folders++;
                    if (item.Depth > 0)
                    {
                        subfolders++;
                    }
                    break;
                case ItemTransferKind.BinaryFile:
                    binaries++;
                    break;
                case ItemTransferKind.OnHoldGoogleWorkspaceFormat:
                    workspace++;
                    break;
                case ItemTransferKind.OnHoldShortcut:
                    shortcuts++;
                    break;
                case ItemTransferKind.OnHoldDownloadRestricted:
                    restricted++;
                    break;
                case ItemTransferKind.OnHoldUnknownSize:
                    unknownSize++;
                    break;
                case ItemTransferKind.UnsupportedOtherSpecial:
                    otherSpecial++;
                    break;
                case ItemTransferKind.ScanFailed:
                    scanFailed++;
                    break;
            }
        }

        return new ScanCategoryBreakdown(
            FolderCount: folders,
            SubfolderCount: subfolders,
            BinaryFileCount: binaries,
            GoogleWorkspaceCount: workspace,
            ShortcutCount: shortcuts,
            DownloadRestrictedCount: restricted,
            UnknownSizeCount: unknownSize,
            OtherSpecialCount: otherSpecial,
            ScanFailedCount: scanFailed);
    }
}

/// <summary>
/// Recursively scans a source Google Drive folder using paginated Drive API v3 queries,
/// preserving folder hierarchy, empty folders, duplicate names (distinguished by ID),
/// and categorizing unsupported/restricted items with explicit hold reasons.
/// </summary>
public sealed class DriveTreeScanner
{
    public const int DefaultScanParallelism = 4;
    public const int MaxDrivePageSize = 1000;

    private readonly DriveFolderResolver _resolver;
    private readonly int _maxScanParallelism;

    public DriveTreeScanner(DriveFolderResolver? resolver = null, int maxScanParallelism = DefaultScanParallelism)
    {
        _resolver = resolver ?? new DriveFolderResolver();
        _maxScanParallelism = maxScanParallelism >= 1 ? maxScanParallelism : throw new ArgumentOutOfRangeException(nameof(maxScanParallelism));
    }

    public async Task<ScanSummary> ScanAsync(
        IGoogleDriveClient sourceClient,
        string sourceFolderIdOrUrl,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceClient);

        var rootInfo = await _resolver.ResolveFolderAsync(sourceClient, sourceFolderIdOrUrl, cancellationToken).ConfigureAwait(false);
        var items = new List<ScannedItem>();

        var rootRelativeName = rootInfo.Name;
        var rootItem = new ScannedItem(
            rootInfo.Metadata,
            rootInfo.Metadata.Parents.FirstOrDefault() ?? string.Empty,
            rootRelativeName,
            string.Empty,
            Depth: 0,
            ItemTransferKind.Folder);
        items.Add(rootItem);

        var currentLevel = new List<(string FolderId, string RelativePath, int Depth, int ItemIndex)>
        {
            (rootInfo.Id, rootRelativeName, 0, 0)
        };

        var visitedFolders = new HashSet<string>(StringComparer.Ordinal) { rootInfo.Id };
        var foldersScanned = 0;
        var folderCount = 1;
        var binaryFileCount = 0;
        long totalBinaryBytes = 0;
        var holdCount = 0;

        using var scanGate = new SemaphoreSlim(_maxScanParallelism, _maxScanParallelism);

        while (currentLevel.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var levelResults = new List<DriveFileMetadata>?[currentLevel.Count];
            var levelErrors = new Exception?[currentLevel.Count];
            var tasks = new Task[currentLevel.Count];

            for (var i = 0; i < currentLevel.Count; i++)
            {
                var idx = i;
                var (folderId, relPath, depth, _) = currentLevel[idx];
                tasks[idx] = Task.Run(async () =>
                {
                    await scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var count = Interlocked.Increment(ref foldersScanned);
                        progress?.Report(new ScanProgress(count, items.Count, relPath));

                        var children = new List<DriveFileMetadata>();
                        string? pageToken = null;
                        var query = $"'{EscapeDriveQueryLiteral(folderId)}' in parents and trashed = false";

                        do
                        {
                            var page = await sourceClient.ListFilesPageAsync(
                                query,
                                pageToken,
                                pageSize: MaxDrivePageSize,
                                cancellationToken).ConfigureAwait(false);

                            children.AddRange(page.Files);
                            pageToken = page.NextPageToken;
                        }
                        while (!string.IsNullOrEmpty(pageToken));

                        levelResults[idx] = children;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && depth >= 1)
                    {
                        levelErrors[idx] = ex;
                    }
                    finally
                    {
                        scanGate.Release();
                    }
                }, cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            var nextLevel = new List<(string FolderId, string RelativePath, int Depth, int ItemIndex)>();

            for (var i = 0; i < currentLevel.Count; i++)
            {
                var (currentFolderId, currentRelPath, currentDepth, itemIndex) = currentLevel[i];

                if (levelErrors[i] is { } folderError)
                {
                    var existingFolderItem = items[itemIndex];
                    items[itemIndex] = existingFolderItem with
                    {
                        Kind = ItemTransferKind.ScanFailed,
                        HoldReason = CoreStrings.Format(CoreStrings.ScanFailedChildFolder, SecretRedactor.RedactException(folderError))
                    };
                    folderCount = Math.Max(0, folderCount - 1);
                    holdCount++;
                    continue;
                }

                var children = levelResults[i] ?? [];

                // Deterministic ordering: folders first, then by Name, then by Id (distinguishes duplicate names)
                foreach (var child in children
                    .OrderByDescending(c => c.IsFolder)
                    .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(c => c.Id, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var childRelPath = $"{currentRelPath}/{child.Name}";
                    var (kind, holdReason) = ClassifyItem(child);

                    var scannedItem = new ScannedItem(
                        child,
                        currentFolderId,
                        childRelPath,
                        currentRelPath,
                        currentDepth + 1,
                        kind,
                        holdReason);

                    var childItemIndex = items.Count;
                    items.Add(scannedItem);

                    if (kind == ItemTransferKind.Folder)
                    {
                        folderCount++;
                        if (visitedFolders.Add(child.Id))
                        {
                            nextLevel.Add((child.Id, childRelPath, currentDepth + 1, childItemIndex));
                        }
                    }
                    else if (kind == ItemTransferKind.BinaryFile)
                    {
                        binaryFileCount++;
                        totalBinaryBytes += child.Size!.Value;
                    }
                    else
                    {
                        holdCount++;
                    }
                }
            }

            currentLevel = nextLevel;
        }

        var breakdown = ScanSummary.ComputeBreakdown(items);
        return new ScanSummary(
            rootInfo,
            items,
            folderCount,
            binaryFileCount,
            totalBinaryBytes,
            holdCount,
            breakdown);
    }

    public static (ItemTransferKind Kind, string? HoldReason) ClassifyItem(DriveFileMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        if (metadata.IsFolder)
        {
            return (ItemTransferKind.Folder, null);
        }

        if (metadata.IsShortcut)
        {
            return (ItemTransferKind.OnHoldShortcut, CoreStrings.HoldReasonShortcut);
        }

        if (metadata.IsGoogleWorkspaceNative)
        {
            return (ItemTransferKind.OnHoldGoogleWorkspaceFormat, CoreStrings.HoldReasonGoogleNativeFormat);
        }

        if (metadata.MimeType.StartsWith("application/vnd.google-", StringComparison.OrdinalIgnoreCase))
        {
            return (ItemTransferKind.UnsupportedOtherSpecial, CoreStrings.HoldReasonUnsupportedOtherSpecial);
        }

        if (metadata.Capabilities is { CanDownload: false })
        {
            if (metadata.AppProperties is not null &&
                metadata.AppProperties.TryGetValue(LocalFileSystemDriveClient.SkipReasonAppPropertyKey, out var customSkipReason) &&
                !string.IsNullOrWhiteSpace(customSkipReason))
            {
                return (ItemTransferKind.OnHoldDownloadRestricted, customSkipReason);
            }

            return (ItemTransferKind.OnHoldDownloadRestricted, CoreStrings.HoldReasonCannotDownload);
        }

        if (!metadata.Size.HasValue || metadata.Size.Value < 0)
        {
            return (ItemTransferKind.OnHoldUnknownSize, CoreStrings.HoldReasonUnknownSize);
        }

        return (ItemTransferKind.BinaryFile, null);
    }

    private static string EscapeDriveQueryLiteral(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("'", "\\'", StringComparison.Ordinal);
}
