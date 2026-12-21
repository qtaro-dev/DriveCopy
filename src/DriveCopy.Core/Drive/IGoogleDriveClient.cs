namespace DriveCopy.Core.Drive;

/// <summary>
/// Safe subset of Google Drive API v3 operations.
/// Intentionally omits file deletion, existing file overwrite, permission mutation, and server-side copy.
/// </summary>
public interface IGoogleDriveClient
{
    Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default);

    Task<DriveFileMetadata> GetFileMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default);

    Task<DriveFileListPage> ListFilesPageAsync(
        string query,
        string? pageToken = null,
        int pageSize = 100,
        CancellationToken cancellationToken = default);

    Task<DriveFileMetadata> CreateFolderAsync(
        string name,
        string parentId,
        IReadOnlyDictionary<string, string>? appProperties = null,
        CancellationToken cancellationToken = default);

    Task DownloadToStreamAsync(
        string fileId,
        Stream destination,
        long? rangeStart = null,
        long? rangeEndInclusive = null,
        IProgress<long>? bytesDownloadedProgress = null,
        CancellationToken cancellationToken = default);

    Task<Uri> InitiateResumableUploadAsync(
        string name,
        string parentId,
        string mimeType,
        long totalSize,
        IReadOnlyDictionary<string, string>? appProperties = null,
        CancellationToken cancellationToken = default);

    Task<ResumableUploadStatus> UploadChunkAsync(
        Uri sessionUri,
        ReadOnlyMemory<byte> chunkData,
        long offset,
        long totalSize,
        CancellationToken cancellationToken = default);

    Task<ResumableUploadStatus> UploadChunkStreamAsync(
        Uri sessionUri,
        Func<Stream> openStreamFunc,
        long offset,
        int length,
        long totalSize,
        IProgress<long>? bytesSentProgress = null,
        CancellationToken cancellationToken = default);

    Task<ResumableUploadStatus> QueryUploadSessionAsync(
        Uri sessionUri,
        long totalSize,
        CancellationToken cancellationToken = default);
}
