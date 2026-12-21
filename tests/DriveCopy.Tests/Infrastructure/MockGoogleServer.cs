using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Web;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;

namespace DriveCopy.Tests.Infrastructure;

public sealed class MockGoogleServer : IAsyncDisposable
{
    public sealed record InjectedHttpFailure(
        HttpStatusCode StatusCode,
        string? GoogleErrorReason = null,
        TimeSpan? RetryAfterDelta = null,
        DateTimeOffset? RetryAfterDate = null,
        string? PathPrefix = null);

    public sealed record StoredMockFile
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string MimeType { get; set; } = "application/octet-stream";
        public List<string> Parents { get; init; } = [];
        public byte[] Content { get; set; } = [];
        public DateTimeOffset ModifiedTime { get; set; } = DateTimeOffset.UtcNow;
        public bool CanDownload { get; set; } = true;
        public bool CanCopy { get; set; } = true;
        public Dictionary<string, string>? AppProperties { get; set; }
        public bool OmitSha256 { get; set; }
        public bool OmitMd5 { get; set; }
        public bool OmitSize { get; set; }
        public bool Trashed { get; set; }
        public DriveShortcutDetails? ShortcutDetails { get; set; }
        public bool IsFolder => string.Equals(MimeType, DriveFileMetadata.FolderMimeType, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class UploadSessionState
    {
        public required string SessionId { get; init; }
        public required string UploadId { get; init; }
        public required string Name { get; init; }
        public required string ParentId { get; init; }
        public required string MimeType { get; init; }
        public required long ExpectedLength { get; init; }
        public Dictionary<string, string>? AppProperties { get; init; }
        public MemoryStream Buffer { get; } = new();
        public long CommittedBytes { get; set; }
        public DriveFileMetadata? CompletedMetadata { get; set; }
    }

    private sealed record AuthCodeRecord(
        string ClientId,
        string RedirectUri,
        string CodeChallenge,
        string Scope,
        string AccessToken,
        string RefreshToken);

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _listenLoopTask;

    private readonly ConcurrentDictionary<string, AuthCodeRecord> _authCodes = new();
    private readonly ConcurrentDictionary<string, (string RefreshToken, string ClientId, string Scope, string UserEmail, string DisplayName)> _accessTokens = new();
    private readonly ConcurrentDictionary<string, (string AccessToken, string ClientId, string Scope, string UserEmail, string DisplayName)> _refreshTokens = new();
    private readonly ConcurrentDictionary<string, StoredMockFile> _files = new();
    private readonly ConcurrentDictionary<string, UploadSessionState> _uploadSessions = new();
    private readonly ConcurrentQueue<InjectedHttpFailure> _injectedFailures = new();
    private readonly List<string> _requestLog = [];
    private readonly Lock _logLock = new();

    private int _tokenCounter;
    private int _fileCounter;

    public MockGoogleServer()
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = GetAvailablePort();
            var listener = new HttpListener();
            var baseUri = new Uri($"http://127.0.0.1:{port}/");
            listener.Prefixes.Add(baseUri.AbsoluteUri);
            try
            {
                listener.Start();
                _listener = listener;
                BaseUri = baseUri;
                break;
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                try { listener.Close(); } catch { }
            }
        }

        _listenLoopTask = Task.Run(ListenLoopAsync);
    }

    public Uri BaseUri { get; }

    public OAuthEndpoints OAuthEndpoints => new(
        new Uri(BaseUri, "oauth/auth"),
        new Uri(BaseUri, "oauth/token"),
        new Uri(BaseUri, "oauth/revoke"));

    public DriveEndpoints DriveEndpoints => new(
        new Uri(BaseUri, "drive/v3/"),
        new Uri(BaseUri, "upload/drive/v3/"));

    public bool TamperOAuthState { get; set; }
    public bool FailRevokeEndpoint { get; set; }
    public bool OmitDestinationChecksums { get; set; }
    public bool CorruptUploadedDestinationContent { get; set; }
    public bool DropFinalUploadResponseAfterCommitOnce { get; set; }
    public string NextAuthUserEmail { get; set; } = "user@example.com";
    public string NextAuthDisplayName { get; set; } = "Mock User";
    public int SimulatedRttMs { get; set; }
    public int TokenRefreshCount { get; private set; }
    public int RevokeCallCount { get; private set; }
    private int _driveRequestCount;
    public int DriveRequestCount => Volatile.Read(ref _driveRequestCount);

    public IReadOnlyList<string> GetRequestLog()
    {
        lock (_logLock)
        {
            return _requestLog.ToArray();
        }
    }

    public void EnqueueFailure(InjectedHttpFailure failure) => _injectedFailures.Enqueue(failure);

    public StoredMockFile AddFile(
        string id,
        string name,
        byte[] content,
        string parentId = "root",
        string mimeType = "application/octet-stream",
        bool omitSha256 = false,
        bool omitMd5 = false)
    {
        var file = new StoredMockFile
        {
            Id = id,
            Name = name,
            MimeType = mimeType,
            Parents = [parentId],
            Content = content,
            ModifiedTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            OmitSha256 = omitSha256,
            OmitMd5 = omitMd5
        };
        _files[id] = file;
        return file;
    }

    public StoredMockFile AddFolder(string id, string name, string parentId = "root") =>
        AddFile(id, name, [], parentId, DriveFileMetadata.FolderMimeType);

    public StoredMockFile AddGoogleDoc(string id, string name, string parentId = "root") =>
        AddFile(id, name, [], parentId, "application/vnd.google-apps.document");

    public StoredMockFile AddShortcut(string id, string name, string targetId, string parentId = "root")
    {
        var file = AddFile(id, name, [], parentId, DriveFileMetadata.ShortcutMimeType);
        file.ShortcutDetails = new DriveShortcutDetails(targetId, "application/octet-stream");
        return file;
    }

    public StoredMockFile AddRestrictedFile(string id, string name, byte[] content, string parentId = "root")
    {
        var file = AddFile(id, name, content, parentId);
        file.CanDownload = false;
        return file;
    }

    public StoredMockFile AddUnknownSizeFile(string id, string name, string parentId = "root")
    {
        var file = AddFile(id, name, [], parentId);
        file.OmitSize = true;
        return file;
    }

    public IReadOnlyList<StoredMockFile> GetAllStoredFiles() => _files.Values.ToArray();

    public StoredMockFile? GetStoredFile(string id) =>
        _files.TryGetValue(id, out var file) ? file : null;

    public void SimulateSourceModification(string fileId, byte[] newContent, DateTimeOffset newModifiedTime)
    {
        if (_files.TryGetValue(fileId, out var file))
        {
            file.Content = newContent;
            file.ModifiedTime = newModifiedTime;
        }
    }

    public void ExpireAllAccessTokens() => _accessTokens.Clear();

    private async Task ListenLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext? context = null;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleRequestAsync(context));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            var path = request.Url?.AbsolutePath ?? "/";
            lock (_logLock)
            {
                _requestLog.Add($"{request.HttpMethod} {request.Url?.PathAndQuery}");
            }

            if (path.StartsWith("/drive/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/upload/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _driveRequestCount);
                if (SimulatedRttMs > 0)
                {
                    await Task.Delay(SimulatedRttMs).ConfigureAwait(false);
                }

                if (await TryServeInjectedFailureAsync(path, response).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (path.Equals("/oauth/auth", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "GET")
            {
                await HandleOAuthAuthorizeAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/oauth/token", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "POST")
            {
                await HandleOAuthTokenAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/oauth/revoke", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "POST")
            {
                await HandleOAuthRevokeAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/drive/v3/about", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "GET")
            {
                await HandleDriveAboutAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/drive/v3/files", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "GET")
            {
                await HandleDriveListFilesAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/drive/v3/files", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "POST")
            {
                await HandleDriveCreateFolderAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/drive/v3/files/", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "GET")
            {
                var fileId = Uri.UnescapeDataString(path["/drive/v3/files/".Length..]);
                await HandleDriveGetOrDownloadFileAsync(fileId, request, response).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/upload/drive/v3/files", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "POST")
            {
                await HandleInitiateResumableUploadAsync(request, response).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/upload/drive/v3/sessions/", StringComparison.OrdinalIgnoreCase) && request.HttpMethod == "PUT")
            {
                var sessionId = path["/upload/drive/v3/sessions/".Length..];
                await HandleUploadChunkOrQueryAsync(sessionId, request, response).ConfigureAwait(false);
                return;
            }

            response.StatusCode = 404;
            await WriteJsonAsync(response, 404, new { error = new { code = 404, message = "Not Found" } }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(response, 500, new { error = ex.Message }).ConfigureAwait(false);
            }
            catch
            {
                // Ignore if already closed
            }
        }
    }

    private async Task<bool> TryServeInjectedFailureAsync(string path, HttpListenerResponse response)
    {
        if (_injectedFailures.TryPeek(out var peeked) &&
            (peeked.PathPrefix is null || path.StartsWith(peeked.PathPrefix, StringComparison.OrdinalIgnoreCase)) &&
            _injectedFailures.TryDequeue(out var failure))
        {
            if (failure.RetryAfterDelta.HasValue)
            {
                response.Headers["Retry-After"] = ((int)Math.Ceiling(failure.RetryAfterDelta.Value.TotalSeconds)).ToString();
            }
            else if (failure.RetryAfterDate.HasValue)
            {
                response.Headers["Retry-After"] = failure.RetryAfterDate.Value.ToString("R");
            }

            var reason = failure.GoogleErrorReason ?? "injectedError";
            await WriteJsonAsync(response, (int)failure.StatusCode, new
            {
                error = new
                {
                    code = (int)failure.StatusCode,
                    message = $"Injected {reason}",
                    errors = new[]
                    {
                        new { reason, message = $"Injected {reason}" }
                    }
                }
            }).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private Task HandleOAuthAuthorizeAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        var qs = HttpUtility.ParseQueryString(request.Url?.Query ?? string.Empty);
        var clientId = qs["client_id"] ?? string.Empty;
        var redirectUri = qs["redirect_uri"] ?? string.Empty;
        var state = qs["state"] ?? string.Empty;
        var codeChallenge = qs["code_challenge"] ?? string.Empty;
        var challengeMethod = qs["code_challenge_method"] ?? string.Empty;
        var scope = qs["scope"] ?? string.Empty;

        if (challengeMethod != "S256" || string.IsNullOrEmpty(codeChallenge))
        {
            return WriteJsonAsync(response, 400, new { error = "invalid_request", error_description = "PKCE S256 required" });
        }

        var seq = Interlocked.Increment(ref _tokenCounter);
        var code = $"mock-auth-code-{seq}-{Guid.NewGuid():N}";
        var accessToken = $"ya29.mock-access-{seq}-{Guid.NewGuid():N}";
        var refreshToken = $"1//mock-refresh-{seq}-{Guid.NewGuid():N}";

        _authCodes[code] = new AuthCodeRecord(clientId, redirectUri, codeChallenge, scope, accessToken, refreshToken);
        _accessTokens[accessToken] = (refreshToken, clientId, scope, NextAuthUserEmail, NextAuthDisplayName);
        _refreshTokens[refreshToken] = (accessToken, clientId, scope, NextAuthUserEmail, NextAuthDisplayName);

        var outgoingState = TamperOAuthState ? state + "-tampered" : state;
        var location = $"{redirectUri}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(outgoingState)}";
        response.StatusCode = 302;
        response.RedirectLocation = location;
        response.Close();
        return Task.CompletedTask;
    }

    private async Task HandleOAuthTokenAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        var body = await ReadBodyStringAsync(request).ConfigureAwait(false);
        var form = HttpUtility.ParseQueryString(body);
        var grantType = form["grant_type"];

        if (grantType == "authorization_code")
        {
            var code = form["code"] ?? string.Empty;
            var clientId = form["client_id"] ?? string.Empty;
            var redirectUri = form["redirect_uri"] ?? string.Empty;
            var codeVerifier = form["code_verifier"] ?? string.Empty;

            if (!_authCodes.TryRemove(code, out var record))
            {
                await WriteJsonAsync(response, 400, new { error = "invalid_grant" }).ConfigureAwait(false);
                return;
            }

            if (record.ClientId != clientId || record.RedirectUri != redirectUri)
            {
                await WriteJsonAsync(response, 400, new { error = "invalid_client" }).ConfigureAwait(false);
                return;
            }

            var computedChallenge = GoogleOAuthService.ComputeS256CodeChallenge(codeVerifier);
            if (!string.Equals(computedChallenge, record.CodeChallenge, StringComparison.Ordinal))
            {
                await WriteJsonAsync(response, 400, new { error = "invalid_grant", error_description = "PKCE verifier mismatch" }).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(response, 200, new
            {
                access_token = record.AccessToken,
                refresh_token = record.RefreshToken,
                expires_in = 3600,
                scope = record.Scope,
                token_type = "Bearer"
            }).ConfigureAwait(false);
            return;
        }

        if (grantType == "refresh_token")
        {
            var refreshToken = form["refresh_token"] ?? string.Empty;
            var clientId = form["client_id"] ?? string.Empty;

            if (!_refreshTokens.TryGetValue(refreshToken, out var info) || info.ClientId != clientId)
            {
                await WriteJsonAsync(response, 400, new { error = "invalid_grant" }).ConfigureAwait(false);
                return;
            }

            TokenRefreshCount++;
            var seq = Interlocked.Increment(ref _tokenCounter);
            var newAccessToken = $"ya29.mock-refreshed-{seq}-{Guid.NewGuid():N}";
            _accessTokens[newAccessToken] = (refreshToken, clientId, info.Scope, info.UserEmail, info.DisplayName);
            _refreshTokens[refreshToken] = (newAccessToken, clientId, info.Scope, info.UserEmail, info.DisplayName);

            await WriteJsonAsync(response, 200, new
            {
                access_token = newAccessToken,
                expires_in = 3600,
                scope = info.Scope,
                token_type = "Bearer"
            }).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(response, 400, new { error = "unsupported_grant_type" }).ConfigureAwait(false);
    }

    private async Task HandleOAuthRevokeAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        RevokeCallCount++;
        if (FailRevokeEndpoint)
        {
            await WriteJsonAsync(response, 503, new { error = "temporarily_unavailable" }).ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyStringAsync(request).ConfigureAwait(false);
        var form = HttpUtility.ParseQueryString(body);
        var token = form["token"] ?? string.Empty;

        _accessTokens.TryRemove(token, out _);
        _refreshTokens.TryRemove(token, out _);

        response.StatusCode = 200;
        response.Close();
    }

    private async Task HandleDriveAboutAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (!TryValidateAccessToken(request, out var info))
        {
            await WriteJsonAsync(response, 401, new { error = new { code = 401, message = "Invalid Credentials" } }).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(response, 200, new
        {
            user = new
            {
                displayName = info.DisplayName,
                emailAddress = info.UserEmail
            }
        }).ConfigureAwait(false);
    }

    private async Task HandleDriveListFilesAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (!TryValidateAccessToken(request, out _))
        {
            await WriteJsonAsync(response, 401, new { error = new { code = 401, message = "Invalid Credentials" } }).ConfigureAwait(false);
            return;
        }

        var qs = HttpUtility.ParseQueryString(request.Url?.Query ?? string.Empty);
        var q = qs["q"] ?? string.Empty;
        var pageSize = int.TryParse(qs["pageSize"], out var ps) ? ps : 100;
        var offset = int.TryParse(qs["pageToken"], out var pt) ? pt : 0;

        IEnumerable<StoredMockFile> filtered = _files.Values;

        if (q.Contains("trashed = false", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(f => !f.Trashed);
        }

        var parentMatch = System.Text.RegularExpressions.Regex.Match(q, @"'([^']+)'\s+in\s+parents");
        if (parentMatch.Success)
        {
            var parentId = parentMatch.Groups[1].Value.Replace("\\'", "'", StringComparison.Ordinal);
            filtered = filtered.Where(f => f.Parents.Contains(parentId, StringComparer.Ordinal));
        }

        var mimeMatch = System.Text.RegularExpressions.Regex.Match(q, @"mimeType\s*=\s*'([^']+)'");
        if (mimeMatch.Success)
        {
            var mime = mimeMatch.Groups[1].Value;
            filtered = filtered.Where(f => string.Equals(f.MimeType, mime, StringComparison.OrdinalIgnoreCase));
        }

        var appPropMatches = System.Text.RegularExpressions.Regex.Matches(
            q,
            @"appProperties\s+has\s*\{\s*key\s*=\s*'([^']+)'\s+and\s+value\s*=\s*'([^']+)'\s*\}");
        foreach (System.Text.RegularExpressions.Match apMatch in appPropMatches)
        {
            var key = apMatch.Groups[1].Value.Replace("\\'", "'", StringComparison.Ordinal);
            var val = apMatch.Groups[2].Value.Replace("\\'", "'", StringComparison.Ordinal);
            filtered = filtered.Where(f =>
                f.AppProperties is not null &&
                f.AppProperties.TryGetValue(key, out var actual) &&
                string.Equals(actual, val, StringComparison.Ordinal));
        }

        var all = filtered.OrderBy(f => f.Id, StringComparer.Ordinal).Select(ToDriveMetadataDto).ToList();
        var page = all.Skip(offset).Take(pageSize).ToList();
        var nextToken = offset + page.Count < all.Count ? (offset + page.Count).ToString() : null;

        await WriteJsonAsync(response, 200, new
        {
            nextPageToken = nextToken,
            files = page
        }).ConfigureAwait(false);
    }

    private async Task HandleDriveCreateFolderAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (!TryValidateAccessToken(request, out _))
        {
            await WriteJsonAsync(response, 401, new { error = new { code = 401, message = "Invalid Credentials" } }).ConfigureAwait(false);
            return;
        }

        var json = await ReadBodyStringAsync(request).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var name = doc.RootElement.GetProperty("name").GetString() ?? "folder";
        var parentId = doc.RootElement.TryGetProperty("parents", out var pEl) && pEl.GetArrayLength() > 0
            ? pEl[0].GetString() ?? "root"
            : "root";

        var id = $"dest-folder-{Interlocked.Increment(ref _fileCounter)}";
        var folder = AddFolder(id, name, parentId);
        await WriteJsonAsync(response, 200, ToDriveMetadataDto(folder)).ConfigureAwait(false);
    }

    private async Task HandleDriveGetOrDownloadFileAsync(
        string fileId,
        HttpListenerRequest request,
        HttpListenerResponse response)
    {
        if (!TryValidateAccessToken(request, out _))
        {
            await WriteJsonAsync(response, 401, new { error = new { code = 401, message = "Invalid Credentials" } }).ConfigureAwait(false);
            return;
        }

        if (fileId.Equals("root", StringComparison.OrdinalIgnoreCase) && !_files.ContainsKey("root"))
        {
            await WriteJsonAsync(response, 200, new DriveFileMetadata
            {
                Id = "root",
                Name = "My Drive",
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = []
            }).ConfigureAwait(false);
            return;
        }

        if (!_files.TryGetValue(fileId, out var file))
        {
            await WriteJsonAsync(response, 404, new { error = new { code = 404, message = "File not found" } }).ConfigureAwait(false);
            return;
        }

        var alt = HttpUtility.ParseQueryString(request.Url?.Query ?? string.Empty)["alt"];
        if (!string.Equals(alt, "media", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(response, 200, ToDriveMetadataDto(file)).ConfigureAwait(false);
            return;
        }

        var rangeHeader = request.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var rangeSpec = rangeHeader["bytes=".Length..].Split('-');
            var start = long.Parse(rangeSpec[0]);
            var end = rangeSpec.Length > 1 && !string.IsNullOrEmpty(rangeSpec[1])
                ? long.Parse(rangeSpec[1])
                : file.Content.LongLength - 1;
            end = Math.Min(end, file.Content.LongLength - 1);
            var length = (int)(end - start + 1);

            response.StatusCode = 206;
            response.ContentType = file.MimeType;
            response.Headers["Content-Range"] = $"bytes {start}-{end}/{file.Content.LongLength}";
            response.ContentLength64 = length;
            await response.OutputStream.WriteAsync(file.Content.AsMemory((int)start, length)).ConfigureAwait(false);
            response.Close();
            return;
        }

        response.StatusCode = 200;
        response.ContentType = file.MimeType;
        response.ContentLength64 = file.Content.LongLength;
        await response.OutputStream.WriteAsync(file.Content).ConfigureAwait(false);
        response.Close();
    }

    private async Task HandleInitiateResumableUploadAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (!TryValidateAccessToken(request, out _))
        {
            await WriteJsonAsync(response, 401, new { error = new { code = 401, message = "Invalid Credentials" } }).ConfigureAwait(false);
            return;
        }

        var json = await ReadBodyStringAsync(request).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var name = doc.RootElement.GetProperty("name").GetString() ?? "uploaded.bin";
        var mimeType = doc.RootElement.TryGetProperty("mimeType", out var mtEl) ? mtEl.GetString() ?? "application/octet-stream" : "application/octet-stream";
        var parentId = doc.RootElement.TryGetProperty("parents", out var pEl) && pEl.GetArrayLength() > 0
            ? pEl[0].GetString() ?? "root"
            : "root";

        Dictionary<string, string>? appProps = null;
        if (doc.RootElement.TryGetProperty("appProperties", out var apEl) && apEl.ValueKind == JsonValueKind.Object)
        {
            appProps = new Dictionary<string, string>();
            foreach (var prop in apEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    appProps[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        var expectedLength = long.TryParse(request.Headers["X-Upload-Content-Length"], out var len) ? len : 0;
        var sessionId = Guid.NewGuid().ToString("N");
        var uploadId = $"ABg5-mock-{Guid.NewGuid():N}";

        _uploadSessions[sessionId] = new UploadSessionState
        {
            SessionId = sessionId,
            UploadId = uploadId,
            Name = name,
            ParentId = parentId,
            MimeType = mimeType,
            ExpectedLength = expectedLength,
            AppProperties = appProps
        };

        response.StatusCode = 200;
        response.Headers["Location"] = $"{BaseUri}upload/drive/v3/sessions/{sessionId}?upload_id={uploadId}";
        response.Close();
    }

    private async Task HandleUploadChunkOrQueryAsync(
        string sessionId,
        HttpListenerRequest request,
        HttpListenerResponse response)
    {
        if (!_uploadSessions.TryGetValue(sessionId, out var session))
        {
            await WriteJsonAsync(response, 404, new { error = new { code = 404, message = "Upload session not found" } }).ConfigureAwait(false);
            return;
        }

        var contentRange = request.Headers["Content-Range"];

        // Status query: Content-Range: bytes */total
        if (!string.IsNullOrWhiteSpace(contentRange) && contentRange.StartsWith("bytes */", StringComparison.OrdinalIgnoreCase))
        {
            if (session.CompletedMetadata is not null)
            {
                await WriteJsonAsync(response, 200, session.CompletedMetadata).ConfigureAwait(false);
                return;
            }

            response.StatusCode = 308;
            if (session.CommittedBytes > 0)
            {
                response.Headers["Range"] = $"bytes=0-{session.CommittedBytes - 1}";
            }

            response.Close();
            return;
        }

        var chunkBytes = await ReadBodyBytesAsync(request).ConfigureAwait(false);

        if (session.ExpectedLength == 0 && chunkBytes.Length == 0)
        {
            var emptyMeta = FinalizeUploadedFile(session, []);
            await WriteJsonAsync(response, 200, emptyMeta).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(contentRange) || !contentRange.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(response, 400, new { error = "Missing Content-Range" }).ConfigureAwait(false);
            return;
        }

        // Format: bytes start-end/total
        var slashParts = contentRange["bytes ".Length..].Split('/');
        var dashParts = slashParts[0].Split('-');
        var start = long.Parse(dashParts[0]);
        var end = long.Parse(dashParts[1]);
        var total = long.Parse(slashParts[1]);

        var chunkLen = end - start + 1;
        if (chunkBytes.Length != chunkLen || start != session.CommittedBytes)
        {
            await WriteJsonAsync(response, 400, new { error = "Invalid chunk range or offset" }).ConfigureAwait(false);
            return;
        }

        var isFinal = end + 1 == total;
        if (!isFinal && chunkLen % GoogleDriveApiClient.RequiredChunkAlignmentBytes != 0)
        {
            await WriteJsonAsync(response, 400, new { error = "Non-final chunk size must be a multiple of 256 KiB" }).ConfigureAwait(false);
            return;
        }

        await session.Buffer.WriteAsync(chunkBytes).ConfigureAwait(false);
        session.CommittedBytes = end + 1;

        if (!isFinal)
        {
            response.StatusCode = 308;
            response.Headers["Range"] = $"bytes=0-{end}";
            response.Close();
            return;
        }

        var bytes = session.Buffer.ToArray();
        if (CorruptUploadedDestinationContent && bytes.Length > 0)
        {
            bytes[0] ^= 0xFF;
        }

        var completed = FinalizeUploadedFile(session, bytes);
        if (DropFinalUploadResponseAfterCommitOnce)
        {
            DropFinalUploadResponseAfterCommitOnce = false;
            response.Abort();
            return;
        }

        await WriteJsonAsync(response, 200, completed).ConfigureAwait(false);
    }

    private DriveFileMetadata FinalizeUploadedFile(UploadSessionState session, byte[] bytes)
    {
        var destId = $"dest-file-{Interlocked.Increment(ref _fileCounter)}";
        var stored = new StoredMockFile
        {
            Id = destId,
            Name = session.Name,
            MimeType = session.MimeType,
            Parents = [session.ParentId],
            Content = bytes,
            ModifiedTime = DateTimeOffset.UtcNow,
            AppProperties = session.AppProperties,
            OmitSha256 = OmitDestinationChecksums,
            OmitMd5 = OmitDestinationChecksums
        };
        _files[destId] = stored;

        var meta = ToDriveMetadataDto(stored);
        session.CompletedMetadata = meta;
        return meta;
    }

    private DriveFileMetadata ToDriveMetadataDto(StoredMockFile file)
    {
        string? sha256 = null;
        string? md5 = null;
        if (!file.IsFolder)
        {
            if (!file.OmitSha256)
            {
                sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Content));
            }

            if (!file.OmitMd5)
            {
                md5 = Convert.ToHexStringLower(MD5.HashData(file.Content));
            }
        }

        return new DriveFileMetadata
        {
            Id = file.Id,
            Name = file.Name,
            MimeType = file.MimeType,
            Parents = file.Parents.ToArray(),
            Size = file.IsFolder || file.OmitSize ? null : file.Content.LongLength,
            Sha256Checksum = sha256,
            Md5Checksum = md5,
            ModifiedTime = file.ModifiedTime,
            Capabilities = new DriveCapabilities(file.CanDownload, file.CanCopy),
            ShortcutDetails = file.ShortcutDetails,
            AppProperties = file.AppProperties
        };
    }

    private bool TryValidateAccessToken(
        HttpListenerRequest request,
        out (string RefreshToken, string ClientId, string Scope, string UserEmail, string DisplayName) info)
    {
        info = default;
        var auth = request.Headers["Authorization"];
        if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = auth["Bearer ".Length..].Trim();
        return _accessTokens.TryGetValue(token, out info);
    }

    private static async Task<string> ReadBodyStringAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBodyBytesAsync(HttpListenerRequest request)
    {
        using var ms = new MemoryStream();
        await request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        var bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static int GetAvailablePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_listener.IsListening)
            {
                _listener.Stop();
            }

            _listener.Close();
        }
        catch
        {
            // Ignore shutdown errors
        }

        try
        {
            await _listenLoopTask.ConfigureAwait(false);
        }
        catch
        {
            // Ignore
        }

        _cts.Dispose();
    }
}
