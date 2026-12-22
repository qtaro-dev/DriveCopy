using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Drive;

public interface ILocalPathDriveClient
{
    string? RootDirectoryPath { get; }
    string NormalizeFolderPath(string? pathOrInput);
}

public enum LocalSkipReasonKind
{
    Locked = 0,
    AccessDenied = 1,
    NotFound = 2,
    CloudProviderUnavailable = 3,
    UnreadableIo = 4
}

public sealed class LocalFileSkipException : IOException
{
    public string TargetPath { get; }
    public LocalSkipReasonKind ReasonKind { get; }

    public LocalFileSkipException(
        string message,
        string targetPath,
        LocalSkipReasonKind reasonKind,
        Exception? innerException = null)
        : base(message, innerException)
    {
        TargetPath = targetPath;
        ReasonKind = reasonKind;
    }
}

public static class LocalFileSystemErrorClassifier
{
    public static LocalFileSkipException CreateSkipException(Exception ex, string targetPath)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is LocalFileSkipException existing)
        {
            return existing;
        }

        var path = string.IsNullOrWhiteSpace(targetPath) ? "-" : targetPath;
        var detail = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;

        if (ex is UnauthorizedAccessException or SecurityException)
        {
            return new LocalFileSkipException(
                CoreStrings.Format(CoreStrings.LocalSkipReasonAccessDenied, path, detail),
                path,
                LocalSkipReasonKind.AccessDenied,
                ex);
        }

        if (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new LocalFileSkipException(
                CoreStrings.Format(CoreStrings.LocalSkipReasonNotFound, path, detail),
                path,
                LocalSkipReasonKind.NotFound,
                ex);
        }

        if (ex is IOException)
        {
            var hr = unchecked((uint)ex.HResult);
            if (hr is 0x80070020 or 0x80070021)
            {
                return new LocalFileSkipException(
                    CoreStrings.Format(CoreStrings.LocalSkipReasonLocked, path, detail),
                    path,
                    LocalSkipReasonKind.Locked,
                    ex);
            }

            if (hr is >= 0x8007017C and <= 0x800701AA)
            {
                return new LocalFileSkipException(
                    CoreStrings.Format(CoreStrings.LocalSkipReasonCloudUnavailable, path, detail),
                    path,
                    LocalSkipReasonKind.CloudProviderUnavailable,
                    ex);
            }
        }

        return new LocalFileSkipException(
            CoreStrings.Format(CoreStrings.LocalSkipReasonUnreadableIo, path, detail),
            path,
            LocalSkipReasonKind.UnreadableIo,
            ex);
    }
}

/// <summary>
/// Safe local file-system and mounted cloud drive implementation of <see cref="IGoogleDriveClient"/>.
/// Never deletes, moves, or overwrites source or destination user files.
/// </summary>
public sealed partial class LocalFileSystemDriveClient : IGoogleDriveClient, ILocalPathDriveClient
{
    public const string SkipReasonAppPropertyKey = "dc_skip_reason";
    private const int StreamBufferSize = 262_144;
    private const string LocalUploadSchemePrefix = "local-upload://session/";

    private static readonly Dictionary<string, string> s_googleStubExtensionMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".gdoc"] = "application/vnd.google-apps.document",
        [".gsheet"] = "application/vnd.google-apps.spreadsheet",
        [".gslides"] = "application/vnd.google-apps.presentation",
        [".gform"] = "application/vnd.google-apps.form",
        [".gdraw"] = "application/vnd.google-apps.drawing",
        [".gjam"] = "application/vnd.google-apps.jam",
        [".gsite"] = "application/vnd.google-apps.site",
        [".gscript"] = "application/vnd.google-apps.script",
        [".gmap"] = "application/vnd.google-apps.map",
        [".gshortcut"] = DriveFileMetadata.ShortcutMimeType
    };

    private static readonly HashSet<char> s_invalidFileNameChars = [.. Path.GetInvalidFileNameChars(), '/', '\\'];

    private readonly bool _cacheReadHashes;
    private readonly string? _rootDirectoryPath;
    private readonly ConcurrentDictionary<string, CachedHashEntry> _readHashCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, CreatedItemRecord>> _createdItemsByParent =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, LocalUploadSession> _uploadSessions = new(StringComparer.Ordinal);

    public LocalFileSystemDriveClient(bool cacheReadHashes = false, string? rootDirectoryPath = null)
    {
        _cacheReadHashes = cacheReadHashes;
        if (!string.IsNullOrWhiteSpace(rootDirectoryPath))
        {
            _rootDirectoryPath = NormalizeAbsolutePathCore(rootDirectoryPath, rootDirectoryPath);
        }
    }

    public string? RootDirectoryPath => _rootDirectoryPath;

    public string NormalizeFolderPath(string? pathOrInput)
    {
        if (string.IsNullOrWhiteSpace(pathOrInput))
        {
            throw new ArgumentException(CoreStrings.FolderInvalidInput, nameof(pathOrInput));
        }

        var trimmed = TrimQuotes(pathOrInput);
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException(CoreStrings.FolderInvalidInput, nameof(pathOrInput));
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidFolderPath, pathOrInput), nameof(pathOrInput));
        }

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) &&
            fileUri.IsFile)
        {
            trimmed = fileUri.LocalPath;
        }

        if (_rootDirectoryPath is not null)
        {
            if (string.Equals(trimmed, "root", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, CoreStrings.MyDriveRootName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "My Drive", StringComparison.OrdinalIgnoreCase))
            {
                return _rootDirectoryPath;
            }

            if (TryStripMyDrivePrefix(trimmed, out var relativeUnderMyDrive))
            {
                return string.IsNullOrWhiteSpace(relativeUnderMyDrive)
                    ? _rootDirectoryPath
                    : ResolveRelativeUnderRoot(_rootDirectoryPath, relativeUnderMyDrive, pathOrInput);
            }

            if (!Path.IsPathRooted(trimmed))
            {
                return ResolveRelativeUnderRoot(_rootDirectoryPath, trimmed, pathOrInput);
            }
        }

        return NormalizeAbsolutePathCore(trimmed, pathOrInput);
    }

    private static string TrimQuotes(string value)
    {
        var trimmed = value.Trim();
        while (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    private static string NormalizeAbsolutePathCore(string candidate, string originalInput)
    {
        candidate = TrimQuotes(candidate);
        if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(candidate, UriKind.Absolute, out var fileUri) &&
            fileUri.IsFile)
        {
            candidate = fileUri.LocalPath;
        }

        if (!Path.IsPathRooted(candidate) || !Path.IsPathFullyQualified(candidate))
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidFolderPath, originalInput), nameof(originalInput));
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidFolderPath, originalInput), nameof(originalInput), ex);
        }

        if (!Path.IsPathRooted(fullPath))
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidFolderPath, originalInput), nameof(originalInput));
        }

        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (fullPath.Length > root.Length)
        {
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return fullPath;
    }

    private static bool TryStripMyDrivePrefix(string input, out string remainder)
    {
        string[] prefixes = [CoreStrings.MyDriveRootName, "My Drive"];
        foreach (var prefix in prefixes)
        {
            if (input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var after = input[prefix.Length..].TrimStart();
                if (after.Length == 0)
                {
                    remainder = string.Empty;
                    return true;
                }

                if (after[0] is '/' or '\\')
                {
                    remainder = after[1..].Trim();
                    return true;
                }
            }
        }

        remainder = string.Empty;
        return false;
    }

    private static string ResolveRelativeUnderRoot(string rootDirectoryPath, string relativeInput, string originalInput)
    {
        var rawSegments = relativeInput.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var current = rootDirectoryPath;
        foreach (var rawSeg in rawSegments)
        {
            var seg = rawSeg.Trim();
            if (string.IsNullOrEmpty(seg) || seg is "." or "..")
            {
                throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidFolderPath, originalInput), nameof(originalInput));
            }

            current = Path.Combine(current, seg);
        }

        var resolved = NormalizeAbsolutePathCore(current, originalInput);
        if (!IsPathEqualOrUnder(resolved, rootDirectoryPath))
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidFolderPath, originalInput), nameof(originalInput));
        }

        return resolved;
    }

    private static bool IsPathEqualOrUnder(string candidatePath, string rootPath)
    {
        var candidate = candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var rootWithSep = rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    public Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new DriveAboutInfo(Environment.MachineName, Environment.UserName));
    }

    public Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string fullPath;
        try
        {
            fullPath = NormalizeFolderPath(fileId);
        }
        catch (Exception ex)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, fileId ?? string.Empty);
        }

        try
        {
            if (Directory.Exists(fullPath))
            {
                return Task.FromResult(BuildDirectoryMetadata(new DirectoryInfo(fullPath)));
            }

            if (File.Exists(fullPath))
            {
                return Task.FromResult(BuildFileMetadata(new FileInfo(fullPath), includeSha256IfCached: _cacheReadHashes));
            }

            throw new FileNotFoundException(CoreStrings.Format(CoreStrings.FolderNotFound, fullPath), fullPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, fullPath);
        }
    }

    public Task<DriveFileListPage> ListFilesPageAsync(
        string query,
        string? pageToken = null,
        int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (pageSize <= 0)
        {
            pageSize = 100;
        }

        var rawParent = ExtractParentIdFromQuery(query);
        if (string.IsNullOrWhiteSpace(rawParent))
        {
            return Task.FromResult(new DriveFileListPage([], null));
        }

        var parentPath = NormalizeFolderPath(rawParent);
        var foldersOnly = query.Contains($"mimeType = '{DriveFileMetadata.FolderMimeType}'", StringComparison.OrdinalIgnoreCase);

        if (query.Contains("appProperties has", StringComparison.OrdinalIgnoreCase))
        {
            var requiredProps = ExtractAppPropertiesFilters(query);
            var matched = new List<DriveFileMetadata>();

            if (_createdItemsByParent.TryGetValue(parentPath, out var createdInParent))
            {
                foreach (var entry in createdInParent.Values)
                {
                    if (foldersOnly && !entry.Metadata.IsFolder)
                    {
                        continue;
                    }

                    if (!MatchesAllAppProperties(entry.AppProperties, requiredProps))
                    {
                        continue;
                    }

                    if (entry.Metadata.IsFolder ? Directory.Exists(entry.Metadata.Id) : File.Exists(entry.Metadata.Id))
                    {
                        matched.Add(entry.Metadata);
                    }
                }
            }

            return Task.FromResult(Paginate(matched, pageToken, pageSize));
        }

        List<string> entryPaths;
        try
        {
            if (!Directory.Exists(parentPath))
            {
                throw new DirectoryNotFoundException(CoreStrings.Format(CoreStrings.FolderNotFound, parentPath));
            }

            var enumOpts = new EnumerationOptions
            {
                IgnoreInaccessible = false,
                AttributesToSkip = 0,
                RecurseSubdirectories = false
            };

            entryPaths = Directory.EnumerateFileSystemEntries(parentPath, "*", enumOpts).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, parentPath);
        }

        var discovered = new List<DriveFileMetadata>(entryPaths.Count);
        foreach (var entryPath in entryPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var attrs = File.GetAttributes(entryPath);
                var isDir = (attrs & FileAttributes.Directory) != 0;

                if (foldersOnly && !isDir)
                {
                    continue;
                }

                if (isDir)
                {
                    var di = new DirectoryInfo(entryPath);
                    if (IsDirectoryAncestorSymlinkCycle(di, parentPath))
                    {
                        continue;
                    }

                    discovered.Add(BuildDirectoryMetadata(di));
                }
                else
                {
                    var fi = new FileInfo(entryPath);
                    discovered.Add(BuildFileMetadata(fi, includeSha256IfCached: _cacheReadHashes));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (foldersOnly)
                {
                    // Subfolder enumeration with Skip cannot recover folder hierarchy; emit skipped file placeholder only in full listing.
                    continue;
                }

                var skipEx = LocalFileSystemErrorClassifier.CreateSkipException(ex, entryPath);
                discovered.Add(new DriveFileMetadata
                {
                    Id = entryPath,
                    Name = Path.GetFileName(entryPath),
                    MimeType = "application/octet-stream",
                    Parents = [parentPath],
                    Capabilities = new DriveCapabilities(CanDownload: false, CanCopy: false),
                    AppProperties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [SkipReasonAppPropertyKey] = skipEx.Message
                    }
                });
            }
        }

        return Task.FromResult(Paginate(discovered, pageToken, pageSize));
    }

    public Task<DriveFileMetadata> CreateFolderAsync(
        string name,
        string parentId,
        IReadOnlyDictionary<string, string>? appProperties = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var parentPath = NormalizeFolderPath(parentId);
        var safeName = SanitizeChildName(name);
        var targetPath = Path.Combine(parentPath, safeName);

        try
        {
            var di = Directory.CreateDirectory(targetPath);
            var meta = BuildDirectoryMetadata(di, appProperties);
            RecordCreatedItem(parentPath, meta, appProperties);
            return Task.FromResult(meta);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, targetPath);
        }
    }

    public async Task DownloadToStreamAsync(
        string fileId,
        Stream destination,
        long? rangeStart = null,
        long? rangeEndInclusive = null,
        IProgress<long>? bytesDownloadedProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = NormalizeFolderPath(fileId);
        var computeFullHash = _cacheReadHashes && !rangeStart.HasValue && !rangeEndInclusive.HasValue;

        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
            {
                throw new FileNotFoundException(CoreStrings.Format(CoreStrings.FolderNotFound, fullPath), fullPath);
            }

            await using var sourceStream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                StreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            long? remainingLimit = null;
            if (rangeStart.HasValue)
            {
                if (rangeStart.Value < 0 || rangeStart.Value > sourceStream.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(rangeStart), CoreStrings.UploadRangeInvalidError);
                }

                sourceStream.Position = rangeStart.Value;
                if (rangeEndInclusive.HasValue)
                {
                    if (rangeEndInclusive.Value < rangeStart.Value)
                    {
                        throw new ArgumentOutOfRangeException(nameof(rangeEndInclusive), CoreStrings.UploadRangeInvalidError);
                    }

                    var endClamped = Math.Min(rangeEndInclusive.Value, sourceStream.Length - 1);
                    remainingLimit = Math.Max(0, endClamped - rangeStart.Value + 1);
                }
            }

            using var sha256 = computeFullHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                long totalRead = 0;
                while (true)
                {
                    var maxToRead = StreamBufferSize;
                    if (remainingLimit.HasValue)
                    {
                        if (remainingLimit.Value <= 0)
                        {
                            break;
                        }

                        maxToRead = (int)Math.Min(StreamBufferSize, remainingLimit.Value);
                    }

                    var bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, maxToRead), cancellationToken).ConfigureAwait(false);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    sha256?.AppendData(buffer, 0, bytesRead);

                    totalRead += bytesRead;
                    if (remainingLimit.HasValue)
                    {
                        remainingLimit -= bytesRead;
                    }

                    bytesDownloadedProgress?.Report(totalRead);
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

                if (sha256 is not null)
                {
                    var postInfo = new FileInfo(fullPath);
                    var hashHex = Convert.ToHexStringLower(sha256.GetHashAndReset());
                    _readHashCache[fullPath] = new CachedHashEntry(postInfo.Length, postInfo.LastWriteTimeUtc.Ticks, hashHex);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, fullPath);
        }
    }

    public Task<Uri> InitiateResumableUploadAsync(
        string name,
        string parentId,
        string mimeType,
        long totalSize,
        IReadOnlyDictionary<string, string>? appProperties = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var parentPath = NormalizeFolderPath(parentId);
        var safeName = SanitizeChildName(name);
        var finalPath = Path.Combine(parentPath, safeName);
        var sessionGuid = Guid.NewGuid().ToString("N");
        var partPath = Path.Combine(parentPath, $"{safeName}.{sessionGuid}.drivecopy-part");

        try
        {
            if (!Directory.Exists(parentPath))
            {
                throw new DirectoryNotFoundException(CoreStrings.Format(CoreStrings.FolderNotFound, parentPath));
            }

            using (new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
            }

            var session = new LocalUploadSession(
                sessionGuid,
                parentPath,
                safeName,
                finalPath,
                partPath,
                totalSize,
                appProperties is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(appProperties, StringComparer.Ordinal));

            _uploadSessions[sessionGuid] = session;
            return Task.FromResult(new Uri($"{LocalUploadSchemePrefix}{sessionGuid}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
            catch
            {
            }

            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, finalPath);
        }
    }

    public async Task<ResumableUploadStatus> UploadChunkAsync(
        Uri sessionUri,
        ReadOnlyMemory<byte> chunkData,
        long offset,
        long totalSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionUri);
        cancellationToken.ThrowIfCancellationRequested();

        var session = GetSessionOrThrow(sessionUri);
        ValidateChunkRange(offset, chunkData.Length, totalSize);

        try
        {
            await using (var fs = new FileStream(
                session.PartPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None,
                StreamBufferSize,
                FileOptions.Asynchronous))
            {
                fs.Position = offset;
                if (chunkData.Length > 0)
                {
                    await fs.WriteAsync(chunkData, cancellationToken).ConfigureAwait(false);
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            return CompleteOrContinueUpload(session, offset, chunkData.Length, totalSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, session.FinalPath);
        }
    }

    public async Task<ResumableUploadStatus> UploadChunkStreamAsync(
        Uri sessionUri,
        Func<Stream> openStreamFunc,
        long offset,
        int length,
        long totalSize,
        IProgress<long>? bytesSentProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionUri);
        ArgumentNullException.ThrowIfNull(openStreamFunc);
        cancellationToken.ThrowIfCancellationRequested();

        var session = GetSessionOrThrow(sessionUri);
        ValidateChunkRange(offset, length, totalSize);

        try
        {
            await using (var sourceStream = openStreamFunc())
            await using (var partStream = new FileStream(
                session.PartPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None,
                StreamBufferSize,
                FileOptions.Asynchronous))
            {
                if (sourceStream.CanSeek)
                {
                    sourceStream.Position = offset;
                }

                partStream.Position = offset;

                var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                try
                {
                    long remaining = length;
                    long sentInSlice = 0;
                    while (remaining > 0)
                    {
                        var toRead = (int)Math.Min(buffer.Length, remaining);
                        var read = await sourceStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            throw new EndOfStreamException(CoreStrings.UploadRangeInvalidError);
                        }

                        await partStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        remaining -= read;
                        sentInSlice += read;
                        bytesSentProgress?.Report(sentInSlice);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await partStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            return CompleteOrContinueUpload(session, offset, length, totalSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw LocalFileSystemErrorClassifier.CreateSkipException(ex, session.FinalPath);
        }
    }

    public Task<ResumableUploadStatus> QueryUploadSessionAsync(
        Uri sessionUri,
        long totalSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionUri);
        cancellationToken.ThrowIfCancellationRequested();

        var session = GetSessionOrThrow(sessionUri);
        if (File.Exists(session.FinalPath) && !File.Exists(session.PartPath))
        {
            var meta = BuildFileMetadata(new FileInfo(session.FinalPath), includeSha256IfCached: false, session.AppProperties);
            return Task.FromResult(new ResumableUploadStatus(true, totalSize, meta));
        }

        if (File.Exists(session.PartPath))
        {
            var partLen = new FileInfo(session.PartPath).Length;
            return Task.FromResult(new ResumableUploadStatus(false, partLen, null));
        }

        throw new DriveApiException(CoreStrings.LocalUploadSessionInvalid, HttpStatusCode.NotFound, isPermanent: true);
    }

    private ResumableUploadStatus CompleteOrContinueUpload(LocalUploadSession session, long offset, int length, long totalSize)
    {
        var committed = offset + length;
        if (committed < totalSize)
        {
            return new ResumableUploadStatus(false, committed, null);
        }

        // Atomic move with overwrite: false guarantees existing destination files are NEVER overwritten.
        File.Move(session.PartPath, session.FinalPath, overwrite: false);
        var meta = BuildFileMetadata(new FileInfo(session.FinalPath), includeSha256IfCached: false, session.AppProperties);
        RecordCreatedItem(session.ParentPath, meta, session.AppProperties);
        return new ResumableUploadStatus(true, totalSize, meta);
    }

    private LocalUploadSession GetSessionOrThrow(Uri sessionUri)
    {
        var raw = sessionUri.ToString();
        if (!raw.StartsWith(LocalUploadSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new DriveApiException(CoreStrings.LocalUploadSessionInvalid, HttpStatusCode.NotFound, isPermanent: true);
        }

        var id = raw[LocalUploadSchemePrefix.Length..].TrimEnd('/');
        if (_uploadSessions.TryGetValue(id, out var session))
        {
            return session;
        }

        throw new DriveApiException(CoreStrings.LocalUploadSessionInvalid, HttpStatusCode.NotFound, isPermanent: true);
    }

    private static void ValidateChunkRange(long offset, int length, long totalSize)
    {
        if (totalSize < 0 || offset < 0 || offset > totalSize)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), CoreStrings.UploadRangeInvalidError);
        }

        if (totalSize == 0)
        {
            if (length != 0 || offset != 0)
            {
                throw new ArgumentException(CoreStrings.UploadRangeInvalidError, nameof(length));
            }
        }
        else if (length <= 0 || offset + length > totalSize)
        {
            throw new ArgumentOutOfRangeException(nameof(length), CoreStrings.UploadRangeInvalidError);
        }
    }

    private void RecordCreatedItem(string parentPath, DriveFileMetadata meta, IReadOnlyDictionary<string, string>? appProperties)
    {
        var props = appProperties is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(appProperties, StringComparer.Ordinal);
        var bucket = _createdItemsByParent.GetOrAdd(parentPath, _ => new ConcurrentDictionary<string, CreatedItemRecord>(StringComparer.OrdinalIgnoreCase));
        bucket[meta.Id] = new CreatedItemRecord(meta, props);
    }

    private DriveFileMetadata BuildDirectoryMetadata(DirectoryInfo di, IReadOnlyDictionary<string, string>? explicitAppProps = null)
    {
        var fullPath = NormalizeFolderPath(di.FullName);
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        string displayName;
        IReadOnlyList<string> parents;

        if (_rootDirectoryPath is not null &&
            string.Equals(fullPath, _rootDirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            displayName = CoreStrings.MyDriveRootName;
            parents = [];
        }
        else if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(di.Parent?.FullName))
        {
            displayName = BuildRootDisplayName(fullPath);
            parents = [];
        }
        else if (_rootDirectoryPath is not null && !IsPathEqualOrUnder(fullPath, _rootDirectoryPath))
        {
            displayName = di.Name;
            parents = [];
        }
        else
        {
            displayName = di.Name;
            parents = [NormalizeAbsolutePathCore(di.Parent.FullName, di.Parent.FullName)];
        }

        var appProps = explicitAppProps;
        if (appProps is null &&
            parents.Count > 0 &&
            _createdItemsByParent.TryGetValue(parents[0], out var parentBucket) &&
            parentBucket.TryGetValue(fullPath, out var created))
        {
            appProps = created.AppProperties;
        }

        return new DriveFileMetadata
        {
            Id = fullPath,
            Name = displayName,
            MimeType = DriveFileMetadata.FolderMimeType,
            Parents = parents,
            ModifiedTime = new DateTimeOffset(di.LastWriteTimeUtc, TimeSpan.Zero),
            Capabilities = new DriveCapabilities(CanDownload: true, CanCopy: true),
            AppProperties = appProps
        };
    }

    private DriveFileMetadata BuildFileMetadata(
        FileInfo fi,
        bool includeSha256IfCached,
        IReadOnlyDictionary<string, string>? explicitAppProps = null)
    {
        var fullPath = Path.GetFullPath(fi.FullName);
        var parentDir = fi.DirectoryName is not null ? NormalizeFolderPath(fi.DirectoryName) : string.Empty;
        var ext = fi.Extension;
        string? stubMime = null;
        var isGoogleStub = !string.IsNullOrEmpty(ext) && s_googleStubExtensionMimeTypes.TryGetValue(ext, out stubMime);
        var mimeType = isGoogleStub && stubMime is not null ? stubMime : "application/octet-stream";

        long? size = null;
        string? sha256 = null;
        DateTimeOffset? modifiedUtc = null;

        if (!isGoogleStub)
        {
            var len = fi.Length;
            var modTicks = fi.LastWriteTimeUtc.Ticks;
            size = len;
            modifiedUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);

            if (includeSha256IfCached &&
                _readHashCache.TryGetValue(fullPath, out var cached) &&
                cached.Length == len &&
                cached.LastWriteTicksUtc == modTicks)
            {
                sha256 = cached.Sha256Hex;
            }
        }
        else
        {
            modifiedUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
        }

        var appProps = explicitAppProps;
        if (appProps is null &&
            !string.IsNullOrEmpty(parentDir) &&
            _createdItemsByParent.TryGetValue(parentDir, out var parentBucket) &&
            parentBucket.TryGetValue(fullPath, out var created))
        {
            appProps = created.AppProperties;
        }

        return new DriveFileMetadata
        {
            Id = fullPath,
            Name = fi.Name,
            MimeType = mimeType,
            Parents = string.IsNullOrEmpty(parentDir) ? [] : [parentDir],
            Size = size,
            Sha256Checksum = sha256,
            ModifiedTime = modifiedUtc,
            Capabilities = new DriveCapabilities(CanDownload: true, CanCopy: true),
            AppProperties = appProps
        };
    }

    private static string BuildRootDisplayName(string rootPath)
    {
        var trimmed = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.EndsWith(':'))
        {
            var driveLetter = trimmed[..^1];
            return string.IsNullOrWhiteSpace(driveLetter) ? "Drive" : driveLetter;
        }

        var cleaned = trimmed.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Replace(Path.DirectorySeparatorChar, '_')
            .Replace(Path.AltDirectorySeparatorChar, '_');
        return string.IsNullOrWhiteSpace(cleaned) ? "Root" : cleaned;
    }

    private static bool IsDirectoryAncestorSymlinkCycle(DirectoryInfo di, string currentParentPath)
    {
        if (di.LinkTarget is null)
        {
            return false;
        }

        try
        {
            var target = di.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null)
            {
                return false;
            }

            var targetFull = Path.GetFullPath(target.FullName)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentNorm = currentParentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(parentNorm, targetFull, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var targetPrefix = targetFull + Path.DirectorySeparatorChar;
            return parentNorm.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // Keep unreadable link checks safe: skip broken cycle targets cleanly without crashing directory enumeration.
            return false;
        }
    }

    private static string SanitizeChildName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidChildName, name ?? string.Empty), nameof(name));
        }

        var trimmed = name.Trim();
        if (trimmed is "." or ".." || trimmed.Any(c => s_invalidFileNameChars.Contains(c)))
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.LocalInvalidChildName, name), nameof(name));
        }

        return trimmed;
    }

    private static DriveFileListPage Paginate(List<DriveFileMetadata> allItems, string? pageToken, int pageSize)
    {
        var offset = 0;
        if (!string.IsNullOrWhiteSpace(pageToken) &&
            int.TryParse(pageToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOffset) &&
            parsedOffset >= 0)
        {
            offset = parsedOffset;
        }

        if (offset >= allItems.Count)
        {
            return new DriveFileListPage([], null);
        }

        var slice = allItems.Skip(offset).Take(pageSize).ToList();
        var nextOffset = offset + slice.Count;
        var nextToken = nextOffset < allItems.Count
            ? nextOffset.ToString(CultureInfo.InvariantCulture)
            : null;
        return new DriveFileListPage(slice, nextToken);
    }

    private static string? ExtractParentIdFromQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var match = ParentQueryRegex().Match(query);
        if (!match.Success)
        {
            return null;
        }

        return UnescapeDriveQueryLiteral(match.Groups[1].Value);
    }

    private static List<(string Key, string Value)> ExtractAppPropertiesFilters(string query)
    {
        var list = new List<(string, string)>();
        foreach (Match m in AppPropertyFilterRegex().Matches(query))
        {
            list.Add((UnescapeDriveQueryLiteral(m.Groups[1].Value), UnescapeDriveQueryLiteral(m.Groups[2].Value)));
        }

        return list;
    }

    private static bool MatchesAllAppProperties(
        IReadOnlyDictionary<string, string> itemProps,
        List<(string Key, string Value)> requiredProps)
    {
        foreach (var (key, value) in requiredProps)
        {
            if (!itemProps.TryGetValue(key, out var actual) || !string.Equals(actual, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string UnescapeDriveQueryLiteral(string escaped)
    {
        if (string.IsNullOrEmpty(escaped) || !escaped.Contains('\\'))
        {
            return escaped;
        }

        var sb = new StringBuilder(escaped.Length);
        for (var i = 0; i < escaped.Length; i++)
        {
            var ch = escaped[i];
            if (ch == '\\' && i + 1 < escaped.Length)
            {
                sb.Append(escaped[++i]);
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"'((?:[^'\\]|\\.)*)'\s+in\s+parents\b", RegexOptions.IgnoreCase)]
    private static partial Regex ParentQueryRegex();

    [GeneratedRegex(@"appProperties\s+has\s*\{\s*key\s*=\s*'((?:[^'\\]|\\.)*)'\s+and\s+value\s*=\s*'((?:[^'\\]|\\.)*)'\s*\}", RegexOptions.IgnoreCase)]
    private static partial Regex AppPropertyFilterRegex();

    private sealed record CachedHashEntry(long Length, long LastWriteTicksUtc, string Sha256Hex);

    private sealed record CreatedItemRecord(DriveFileMetadata Metadata, Dictionary<string, string> AppProperties);

    private sealed record LocalUploadSession(
        string SessionId,
        string ParentPath,
        string ChildName,
        string FinalPath,
        string PartPath,
        long TotalSize,
        Dictionary<string, string> AppProperties);
}
