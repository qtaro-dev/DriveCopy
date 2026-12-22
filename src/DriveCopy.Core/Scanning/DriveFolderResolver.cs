using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Scanning;

public sealed record ResolvedFolderInfo(
    string Id,
    string Name,
    string FullPath,
    DriveFileMetadata Metadata);

/// <summary>
/// Resolves a Google Drive folder ID/URL and reconstructs its full parent path,
/// caching parent folder metadata per client instance to avoid redundant API calls.
/// </summary>
public sealed class DriveFolderResolver
{
    private const int MaxParentWalkDepth = 64;

    private readonly ConditionalWeakTable<IGoogleDriveClient, ConcurrentDictionary<string, DriveFileMetadata>> _metadataCache = new();

    public async Task<ResolvedFolderInfo> ResolveFolderAsync(
        IGoogleDriveClient client,
        string folderIdOrUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (client is ILocalPathDriveClient localClient)
        {
            var normalizedPath = localClient.NormalizeFolderPath(folderIdOrUrl);
            var localMeta = await GetCachedMetadataAsync(client, normalizedPath, bypassCache: true, cancellationToken).ConfigureAwait(false);
            if (!localMeta.IsFolder)
            {
                throw new InvalidOperationException(
                    CoreStrings.Format(CoreStrings.FolderNotAFolder, localMeta.Name, localMeta.Id));
            }

            return new ResolvedFolderInfo(localMeta.Id, localMeta.Name, localMeta.Id, localMeta);
        }

        var folderId = DriveFolderInputParser.ExtractFolderId(folderIdOrUrl);

        var targetMeta = await GetCachedMetadataAsync(client, folderId, bypassCache: true, cancellationToken).ConfigureAwait(false);
        if (!targetMeta.IsFolder)
        {
            throw new InvalidOperationException(
                CoreStrings.Format(CoreStrings.FolderNotAFolder, targetMeta.Name, targetMeta.Id));
        }

        var segments = new List<string>();
        var displayName = NormalizeFolderName(targetMeta);
        segments.Add(displayName);

        var visited = new HashSet<string>(StringComparer.Ordinal) { targetMeta.Id };
        var current = targetMeta;

        for (var depth = 0; depth < MaxParentWalkDepth; depth++)
        {
            if (current.Parents is null || current.Parents.Count == 0)
            {
                break;
            }

            var parentId = current.Parents[0];
            if (string.IsNullOrWhiteSpace(parentId) || !visited.Add(parentId))
            {
                break;
            }

            try
            {
                var parentMeta = await GetCachedMetadataAsync(client, parentId, bypassCache: false, cancellationToken).ConfigureAwait(false);
                segments.Add(NormalizeFolderName(parentMeta));
                current = parentMeta;
            }
            catch (DriveApiException)
            {
                // Parent folder may not be accessible (e.g. shared subfolder); stop walking cleanly.
                break;
            }
        }

        segments.Reverse();
        var fullPath = string.Join(" / ", segments);
        return new ResolvedFolderInfo(targetMeta.Id, displayName, fullPath, targetMeta);
    }

    private async Task<DriveFileMetadata> GetCachedMetadataAsync(
        IGoogleDriveClient client,
        string folderId,
        bool bypassCache,
        CancellationToken cancellationToken)
    {
        var cache = _metadataCache.GetOrCreateValue(client);
        if (!bypassCache && cache.TryGetValue(folderId, out var cached))
        {
            return cached;
        }

        var fetched = await client.GetFileMetadataAsync(folderId, cancellationToken).ConfigureAwait(false);
        cache[folderId] = fetched;
        cache[fetched.Id] = fetched;
        return fetched;
    }

    private static string NormalizeFolderName(DriveFileMetadata metadata)
    {
        if (string.Equals(metadata.Id, "root", StringComparison.OrdinalIgnoreCase) ||
            (metadata.Parents.Count == 0 && string.Equals(metadata.Name, "My Drive", StringComparison.OrdinalIgnoreCase)))
        {
            return CoreStrings.MyDriveRootName;
        }

        return string.IsNullOrWhiteSpace(metadata.Name) ? metadata.Id : metadata.Name;
    }
}
