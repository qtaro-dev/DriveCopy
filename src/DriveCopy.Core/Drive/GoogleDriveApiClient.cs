using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Web;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Security;

namespace DriveCopy.Core.Drive;

/// <summary>
/// Google Drive API v3 client implementing strictly read, folder creation, media download,
/// and resumable upload operations. Never deletes, overwrites existing files, changes permissions,
/// or performs server-side copies.
/// </summary>
public sealed class GoogleDriveApiClient : IGoogleDriveClient
{
    public const int RequiredChunkAlignmentBytes = 256 * 1024; // 262,144 bytes (256 KiB)
    private const int StreamBufferSize = 262_144; // 256 KiB constant-memory streaming buffer

    private const string MetadataFields =
        "id,name,mimeType,parents,size,md5Checksum,sha256Checksum,modifiedTime,capabilities(canDownload,canCopy),shortcutDetails(targetId,targetMimeType),appProperties";

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly ConditionalWeakTable<HttpClient, SharedRateLimitCoordinator> s_coordinators = new();

    private readonly HttpClient _httpClient;
    private readonly DriveEndpoints _endpoints;
    private readonly Func<CancellationToken, Task<string>> _getAccessTokenAsync;
    private readonly Func<CancellationToken, Task<string>>? _forceRefreshAccessTokenAsync;
    private readonly SharedRateLimitCoordinator? _rateLimitCoordinator;

    public GoogleDriveApiClient(
        AccountRole role,
        GoogleOAuthService oauthService,
        HttpClient? httpClient = null,
        DriveEndpoints? endpoints = null,
        OAuthClientConfig? clientConfig = null)
        : this(
            httpClient ?? CreateDefaultHttpClient(),
            endpoints ?? DriveEndpoints.GoogleDefaults,
            ct => oauthService.GetValidAccessTokenAsync(role, clientConfig, ct),
            ct => oauthService.ForceRefreshAccessTokenAsync(role, clientConfig, ct))
    {
    }

    public GoogleDriveApiClient(
        HttpClient httpClient,
        DriveEndpoints endpoints,
        Func<CancellationToken, Task<string>> getAccessTokenAsync,
        Func<CancellationToken, Task<string>>? forceRefreshAccessTokenAsync = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        _getAccessTokenAsync = getAccessTokenAsync ?? throw new ArgumentNullException(nameof(getAccessTokenAsync));
        _forceRefreshAccessTokenAsync = forceRefreshAccessTokenAsync;
        s_coordinators.TryGetValue(_httpClient, out _rateLimitCoordinator);
    }

    internal SharedRateLimitCoordinator? RateLimitCoordinator => _rateLimitCoordinator;

    public static void RegisterRateLimitCoordinator(HttpClient httpClient, SharedRateLimitCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(coordinator);
        s_coordinators.AddOrUpdate(httpClient, coordinator);
    }

    public static HttpClient CreateDefaultHttpClient(
        RetryPolicyOptions? retryOptions = null,
        SharedRateLimitCoordinator? rateLimitCoordinator = null)
    {
        var coordinator = rateLimitCoordinator ?? new SharedRateLimitCoordinator();
        var inner = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64,
            EnableMultipleHttp2Connections = true
        };
        var retryHandler = new TransientHttpRetryHandler(inner, retryOptions, rateLimitCoordinator: coordinator);
        var client = new HttpClient(retryHandler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        s_coordinators.AddOrUpdate(client, coordinator);
        return client;
    }

    public async Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default)
    {
        var requestUri = new Uri(_endpoints.BaseApiUri, "about?fields=user(displayName,emailAddress)");
        using var response = await SendAuthenticatedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, requestUri),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("user", out var userEl))
        {
            throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, response.StatusCode);
        }

        var displayName = userEl.TryGetProperty("displayName", out var dnEl) ? dnEl.GetString() ?? string.Empty : string.Empty;
        var email = userEl.TryGetProperty("emailAddress", out var emEl) ? emEl.GetString() ?? string.Empty : string.Empty;
        return new DriveAboutInfo(displayName, email);
    }

    public async Task<DriveFileMetadata> GetFileMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId))
        {
            throw new ArgumentException("File ID must not be empty.", nameof(fileId));
        }

        var requestUri = new Uri(
            _endpoints.BaseApiUri,
            $"files/{Uri.EscapeDataString(fileId)}?fields={Uri.EscapeDataString(MetadataFields)}&supportsAllDrives=true");

        using var response = await SendAuthenticatedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, requestUri),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<DriveFileMetadata>(json, s_jsonOptions)
            ?? throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, response.StatusCode);
    }

    public async Task<DriveFileListPage> ListFilesPageAsync(
        string query,
        string? pageToken = null,
        int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        if (pageSize is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }

        var qs = HttpUtility.ParseQueryString(string.Empty);
        qs["q"] = query;
        qs["pageSize"] = pageSize.ToString();
        qs["fields"] = $"nextPageToken,files({MetadataFields})";
        qs["supportsAllDrives"] = "true";
        qs["includeItemsFromAllDrives"] = "true";
        if (!string.IsNullOrWhiteSpace(pageToken))
        {
            qs["pageToken"] = pageToken;
        }

        var requestUri = new Uri(_endpoints.BaseApiUri, $"files?{qs}");

        using var response = await SendAuthenticatedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, requestUri),
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var dto = JsonSerializer.Deserialize<ListFilesResponseDto>(json, s_jsonOptions)
            ?? throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, response.StatusCode);

        return new DriveFileListPage(dto.Files ?? [], dto.NextPageToken);
    }

    public async Task<DriveFileMetadata> CreateFolderAsync(
        string name,
        string parentId,
        IReadOnlyDictionary<string, string>? appProperties = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Folder name must not be empty.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(parentId))
        {
            throw new ArgumentException("Parent ID must not be empty.", nameof(parentId));
        }

        var requestUri = new Uri(
            _endpoints.BaseApiUri,
            $"files?fields={Uri.EscapeDataString(MetadataFields)}");

        var payload = JsonSerializer.Serialize(new
        {
            name,
            mimeType = DriveFileMetadata.FolderMimeType,
            parents = new[] { parentId },
            appProperties
        }, s_jsonOptions);

        using var response = await SendAuthenticatedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<DriveFileMetadata>(json, s_jsonOptions)
            ?? throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, response.StatusCode);
    }

    public async Task DownloadToStreamAsync(
        string fileId,
        Stream destination,
        long? rangeStart = null,
        long? rangeEndInclusive = null,
        IProgress<long>? bytesDownloadedProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId))
        {
            throw new ArgumentException("File ID must not be empty.", nameof(fileId));
        }

        ArgumentNullException.ThrowIfNull(destination);

        if (rangeStart.HasValue && rangeStart.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeStart));
        }

        if (rangeEndInclusive.HasValue && (!rangeStart.HasValue || rangeEndInclusive.Value < rangeStart.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(rangeEndInclusive));
        }

        var requestUri = new Uri(_endpoints.BaseApiUri, $"files/{Uri.EscapeDataString(fileId)}?alt=media");

        using var response = await SendAuthenticatedAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
                if (rangeStart.HasValue)
                {
                    req.Headers.Range = new RangeHeaderValue(rangeStart.Value, rangeEndInclusive);
                }

                return req;
            },
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);

        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            long totalRead = 0;
            int bytesRead;
            while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, StreamBufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                totalRead += bytesRead;
                bytesDownloadedProgress?.Report(totalRead);
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<Uri> InitiateResumableUploadAsync(
        string name,
        string parentId,
        string mimeType,
        long totalSize,
        IReadOnlyDictionary<string, string>? appProperties = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("File name must not be empty.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(parentId))
        {
            throw new ArgumentException("Parent ID must not be empty.", nameof(parentId));
        }

        if (totalSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalSize));
        }

        var effectiveMimeType = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType;
        var requestUri = new Uri(
            _endpoints.BaseUploadUri,
            $"files?uploadType=resumable&fields={Uri.EscapeDataString(MetadataFields)}");

        var payload = JsonSerializer.Serialize(new
        {
            name,
            parents = new[] { parentId },
            mimeType = effectiveMimeType,
            appProperties
        }, s_jsonOptions);

        using var response = await SendAuthenticatedAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.TryAddWithoutValidation("X-Upload-Content-Type", effectiveMimeType);
                req.Headers.TryAddWithoutValidation("X-Upload-Content-Length", totalSize.ToString());
                return req;
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);

        var location = response.Headers.Location
            ?? throw new DriveApiException(CoreStrings.DriveApiMissingUploadLocation, response.StatusCode);

        return location.IsAbsoluteUri ? location : new Uri(_endpoints.BaseUploadUri, location);
    }

    public async Task<ResumableUploadStatus> UploadChunkAsync(
        Uri sessionUri,
        ReadOnlyMemory<byte> chunkData,
        long offset,
        long totalSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionUri);

        if (totalSize < 0 || offset < 0 || offset > totalSize)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), CoreStrings.UploadRangeInvalidError);
        }

        if (totalSize == 0)
        {
            if (chunkData.Length != 0 || offset != 0)
            {
                throw new ArgumentException(CoreStrings.UploadRangeInvalidError, nameof(chunkData));
            }
        }
        else
        {
            if (chunkData.Length <= 0 || offset + chunkData.Length > totalSize)
            {
                throw new ArgumentException(CoreStrings.UploadRangeInvalidError, nameof(chunkData));
            }

            var isFinalChunk = offset + chunkData.Length == totalSize;
            if (!isFinalChunk && chunkData.Length % RequiredChunkAlignmentBytes != 0)
            {
                throw new ArgumentException(CoreStrings.UploadChunkAlignmentError, nameof(chunkData));
            }
        }

        using var response = await SendAuthenticatedAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Put, sessionUri);
                var content = new ReadOnlyMemoryContent(chunkData);
                if (totalSize > 0)
                {
                    content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + chunkData.Length - 1, totalSize);
                }

                content.Headers.ContentLength = chunkData.Length;
                req.Content = content;
                return req;
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        return await ParseResumableUploadResponseAsync(response, totalSize, cancellationToken).ConfigureAwait(false);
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

        ValidateChunkRange(offset, length, totalSize);

        using var response = await SendAuthenticatedAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Put, sessionUri);
                var content = new StreamSliceHttpContent(openStreamFunc, offset, length, bytesSentProgress);
                if (totalSize > 0)
                {
                    content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + length - 1, totalSize);
                }

                content.Headers.ContentLength = length;
                req.Content = content;
                return req;
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        return await ParseResumableUploadResponseAsync(response, totalSize, cancellationToken).ConfigureAwait(false);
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
        else
        {
            if (length <= 0 || offset + length > totalSize)
            {
                throw new ArgumentException(CoreStrings.UploadRangeInvalidError, nameof(length));
            }

            var isFinalChunk = offset + length == totalSize;
            if (!isFinalChunk && length % RequiredChunkAlignmentBytes != 0)
            {
                throw new ArgumentException(CoreStrings.UploadChunkAlignmentError, nameof(length));
            }
        }
    }

    public async Task<ResumableUploadStatus> QueryUploadSessionAsync(
        Uri sessionUri,
        long totalSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionUri);
        if (totalSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalSize));
        }

        using var response = await SendAuthenticatedAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Put, sessionUri);
                var content = new ByteArrayContent([]);
                content.Headers.ContentRange = new ContentRangeHeaderValue(totalSize);
                content.Headers.ContentLength = 0;
                req.Content = content;
                return req;
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);

        return await ParseResumableUploadResponseAsync(response, totalSize, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        var token = await _getAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        using var firstRequest = requestFactory();
        firstRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _httpClient.SendAsync(firstRequest, completionOption, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || _forceRefreshAccessTokenAsync is null)
        {
            return response;
        }

        response.Dispose();

        string refreshedToken;
        try
        {
            refreshedToken = await _forceRefreshAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthException ex)
        {
            throw new DriveApiException(
                SecretRedactor.RedactException(ex),
                HttpStatusCode.Unauthorized,
                ex,
                errorReason: ex.ErrorCode,
                isPermanent: true);
        }

        using var retryRequest = requestFactory();
        retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
        return await _httpClient.SendAsync(retryRequest, completionOption, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ResumableUploadStatus> ParseResumableUploadResponseAsync(
        HttpResponseMessage response,
        long totalSize,
        CancellationToken cancellationToken)
    {
        if ((int)response.StatusCode == 308)
        {
            long committed = 0;
            if (response.Headers.TryGetValues("Range", out var rangeValues))
            {
                committed = ParseCommittedBytesFromRangeHeader(rangeValues.FirstOrDefault());
            }

            return new ResumableUploadStatus(IsCompleted: false, BytesCommitted: committed, CompletedFile: null);
        }

        if (response.IsSuccessStatusCode)
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var metadata = JsonSerializer.Deserialize<DriveFileMetadata>(json, s_jsonOptions)
                ?? throw new DriveApiException(CoreStrings.DriveApiInvalidResponse, response.StatusCode);

            return new ResumableUploadStatus(IsCompleted: true, BytesCommitted: totalSize, CompletedFile: metadata);
        }

        await EnsureSuccessOrThrowDriveExceptionAsync(response, cancellationToken).ConfigureAwait(false);
        throw new DriveApiException(
            CoreStrings.Format(CoreStrings.UploadSessionFailed, (int)response.StatusCode),
            response.StatusCode);
    }

    internal static long ParseCommittedBytesFromRangeHeader(string? rangeHeader)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader))
        {
            return 0;
        }

        // Format: bytes=0-262143
        var eqIdx = rangeHeader.IndexOf('=', StringComparison.Ordinal);
        var dashIdx = rangeHeader.IndexOf('-', StringComparison.Ordinal);
        if (eqIdx < 0 || dashIdx <= eqIdx)
        {
            return 0;
        }

        var endSpan = rangeHeader.AsSpan()[(dashIdx + 1)..].Trim();
        return long.TryParse(endSpan, out var lastByteIndex) && lastByteIndex >= 0
            ? lastByteIndex + 1
            : 0;
    }

    private static async Task EnsureSuccessOrThrowDriveExceptionAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = response.Content is not null
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : string.Empty;

        var reason = TransientHttpRetryHandler.ParseGoogleErrorReason(Encoding.UTF8.GetBytes(body));
        var safeBody = SecretRedactor.Redact(body);
        var isPermanent = IsPermanentDriveError(response.StatusCode, reason);

        throw new DriveApiException(
            CoreStrings.Format(
                CoreStrings.DriveApiRequestFailed,
                (int)response.StatusCode,
                reason ?? "unknown",
                safeBody),
            response.StatusCode,
            reason,
            isPermanent);
    }

    private static bool IsPermanentDriveError(HttpStatusCode statusCode, string? reason)
    {
        if (statusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.NotFound
            or HttpStatusCode.Conflict
            or HttpStatusCode.Gone
            or HttpStatusCode.PreconditionFailed)
        {
            return true;
        }

        if (statusCode == HttpStatusCode.Forbidden)
        {
            return !string.Equals(reason, "rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(reason, "userRateLimitExceeded", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private sealed class ListFilesResponseDto
    {
        [JsonPropertyName("nextPageToken")]
        public string? NextPageToken { get; init; }

        [JsonPropertyName("files")]
        public List<DriveFileMetadata>? Files { get; init; }
    }
}
