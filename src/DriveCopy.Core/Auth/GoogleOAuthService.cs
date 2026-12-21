using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Security;

namespace DriveCopy.Core.Auth;

/// <summary>
/// Handles Google OAuth 2.0 Native App authorization (PKCE S256 + state + loopback redirect),
/// independent Source/Destination token storage via DPAPI, refresh, re-authentication, and disconnect/revoke.
/// </summary>
public sealed class GoogleOAuthService
{
    private const string ClientConfigSecretKey = "oauth_client_config";

    private readonly ISecretStore _secretStore;
    private readonly HttpClient _httpClient;
    private readonly IBrowserLauncher _browserLauncher;
    private readonly OAuthEndpoints _endpoints;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _sourceLock = new(1, 1);
    private readonly SemaphoreSlim _destinationLock = new(1, 1);

    public GoogleOAuthService(
        ISecretStore secretStore,
        HttpClient? httpClient = null,
        IBrowserLauncher? browserLauncher = null,
        OAuthEndpoints? endpoints = null,
        TimeProvider? timeProvider = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _httpClient = httpClient ?? new HttpClient();
        _browserLauncher = browserLauncher ?? new SystemBrowserLauncher();
        _endpoints = endpoints ?? OAuthEndpoints.GoogleDefaults;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static string GetTokenSecretKey(AccountRole role) => role switch
    {
        AccountRole.Source => "oauth_token_source",
        AccountRole.Destination => "oauth_token_destination",
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    public async Task SaveClientConfigAsync(OAuthClientConfig config, CancellationToken cancellationToken = default)
    {
        var validated = OAuthClientConfigValidator.Validate(config.ClientId, config.ClientSecret);
        var json = JsonSerializer.Serialize(validated);
        await _secretStore.SaveSecretAsync(ClientConfigSecretKey, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthClientConfig?> LoadClientConfigAsync(CancellationToken cancellationToken = default)
    {
        var json = await _secretStore.LoadSecretAsync(ClientConfigSecretKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var loaded = JsonSerializer.Deserialize<OAuthClientConfig>(json);
        return loaded is null ? null : OAuthClientConfigValidator.Validate(loaded.ClientId, loaded.ClientSecret);
    }

    public async Task<OAuthTokenSet> AuthenticateAsync(
        AccountRole role,
        OAuthClientConfig clientConfig,
        CancellationToken cancellationToken = default)
    {
        var validatedConfig = OAuthClientConfigValidator.Validate(clientConfig.ClientId, clientConfig.ClientSecret);
        var scope = OAuthScopes.GetScopeForRole(role);

        var codeVerifier = GenerateRandomBase64Url(32);
        var codeChallenge = ComputeS256CodeChallenge(codeVerifier);
        var expectedState = GenerateRandomBase64Url(32);

        var port = GetAvailableLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/callback/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        try
        {
            var contextTask = listener.GetContextAsync();
            var authUri = BuildAuthorizationUri(validatedConfig.ClientId, redirectUri, scope, codeChallenge, expectedState);
            await _browserLauncher.LaunchAsync(authUri, cancellationToken).ConfigureAwait(false);

            var context = await contextTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            var query = HttpUtility.ParseQueryString(context.Request.Url?.Query ?? string.Empty);

            var receivedState = query["state"];
            if (!FixedTimeStringEquals(expectedState, receivedState))
            {
                await WriteHtmlResponseAsync(
                    context.Response,
                    HttpStatusCode.BadRequest,
                    CoreStrings.OAuthBrowserErrorTitle,
                    CoreStrings.OAuthBrowserErrorHeading,
                    CoreStrings.Format(CoreStrings.OAuthBrowserErrorBody, CoreStrings.OAuthStateMismatch)).ConfigureAwait(false);

                throw new OAuthException(CoreStrings.OAuthStateMismatch, errorCode: "state_mismatch", isPermanent: true);
            }

            var error = query["error"];
            if (!string.IsNullOrWhiteSpace(error))
            {
                var safeError = SecretRedactor.Redact(error);
                var message = CoreStrings.Format(CoreStrings.OAuthAuthorizationError, safeError);
                await WriteHtmlResponseAsync(
                    context.Response,
                    HttpStatusCode.BadRequest,
                    CoreStrings.OAuthBrowserErrorTitle,
                    CoreStrings.OAuthBrowserErrorHeading,
                    CoreStrings.Format(CoreStrings.OAuthBrowserErrorBody, safeError)).ConfigureAwait(false);

                throw new OAuthException(message, errorCode: safeError, isPermanent: true);
            }

            var code = query["code"];
            if (string.IsNullOrWhiteSpace(code))
            {
                await WriteHtmlResponseAsync(
                    context.Response,
                    HttpStatusCode.BadRequest,
                    CoreStrings.OAuthBrowserErrorTitle,
                    CoreStrings.OAuthBrowserErrorHeading,
                    CoreStrings.Format(CoreStrings.OAuthBrowserErrorBody, CoreStrings.OAuthAuthorizationCodeMissing)).ConfigureAwait(false);

                throw new OAuthException(CoreStrings.OAuthAuthorizationCodeMissing, errorCode: "missing_code", isPermanent: true);
            }

            await WriteHtmlResponseAsync(
                context.Response,
                HttpStatusCode.OK,
                CoreStrings.OAuthBrowserSuccessTitle,
                CoreStrings.OAuthBrowserSuccessHeading,
                CoreStrings.OAuthBrowserSuccessBody).ConfigureAwait(false);

            var tokenSet = await ExchangeAuthorizationCodeAsync(
                validatedConfig,
                code,
                redirectUri,
                codeVerifier,
                scope,
                cancellationToken).ConfigureAwait(false);

            await SaveTokenSetAsync(role, tokenSet, cancellationToken).ConfigureAwait(false);
            return tokenSet;
        }
        finally
        {
            try
            {
                if (listener.IsListening)
                {
                    listener.Stop();
                }

                listener.Close();
            }
            catch
            {
                // Best-effort listener shutdown
            }
        }
    }

    public Task<OAuthTokenSet> ReauthenticateAsync(
        AccountRole role,
        OAuthClientConfig clientConfig,
        CancellationToken cancellationToken = default) =>
        AuthenticateAsync(role, clientConfig, cancellationToken);

    public async Task<bool> HasSessionAsync(AccountRole role, CancellationToken cancellationToken = default) =>
        await _secretStore.ExistsAsync(GetTokenSecretKey(role), cancellationToken).ConfigureAwait(false);

    public async Task<OAuthTokenSet?> LoadTokenSetAsync(AccountRole role, CancellationToken cancellationToken = default)
    {
        var json = await _secretStore.LoadSecretAsync(GetTokenSecretKey(role), cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<OAuthTokenSet>(json);
    }

    public Task<string> GetValidAccessTokenAsync(
        AccountRole role,
        OAuthClientConfig? clientConfig = null,
        CancellationToken cancellationToken = default) =>
        GetAccessTokenInternalAsync(role, clientConfig, forceRefresh: false, cancellationToken);

    public Task<string> ForceRefreshAccessTokenAsync(
        AccountRole role,
        OAuthClientConfig? clientConfig = null,
        CancellationToken cancellationToken = default) =>
        GetAccessTokenInternalAsync(role, clientConfig, forceRefresh: true, cancellationToken);

    public async Task<OAuthDisconnectResult> DisconnectAsync(
        AccountRole role,
        CancellationToken cancellationToken = default)
    {
        var roleLock = GetRoleLock(role);
        await roleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tokenKey = GetTokenSecretKey(role);
            var tokenSet = await LoadTokenSetAsync(role, cancellationToken).ConfigureAwait(false);
            if (tokenSet is null)
            {
                await _secretStore.DeleteSecretAsync(tokenKey, cancellationToken).ConfigureAwait(false);
                return new OAuthDisconnectResult(WasConnected: false, RemoteRevokeSucceeded: true, WarningMessage: null);
            }

            var remoteRevokeSucceeded = false;
            string? warning = null;

            try
            {
                var tokenToRevoke = !string.IsNullOrWhiteSpace(tokenSet.RefreshToken)
                    ? tokenSet.RefreshToken
                    : tokenSet.AccessToken;

                using var content = new FormUrlEncodedContent(
                [
                    new KeyValuePair<string, string>("token", tokenToRevoke)
                ]);

                using var response = await _httpClient.PostAsync(_endpoints.RevokeEndpoint, content, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    remoteRevokeSucceeded = true;
                }
                else
                {
                    var body = SecretRedactor.Redact(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    warning = CoreStrings.Format(
                        CoreStrings.OAuthDisconnectRemoteRevokeWarning,
                        $"HTTP {(int)response.StatusCode} {body}".Trim());
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warning = CoreStrings.Format(
                    CoreStrings.OAuthDisconnectRemoteRevokeWarning,
                    SecretRedactor.RedactException(ex));
            }
            finally
            {
                // Always remove local DPAPI token even when remote revoke fails.
                await _secretStore.DeleteSecretAsync(tokenKey, cancellationToken).ConfigureAwait(false);
            }

            return new OAuthDisconnectResult(
                WasConnected: true,
                RemoteRevokeSucceeded: remoteRevokeSucceeded,
                WarningMessage: warning);
        }
        finally
        {
            roleLock.Release();
        }
    }

    private async Task<string> GetAccessTokenInternalAsync(
        AccountRole role,
        OAuthClientConfig? clientConfig,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var roleLock = GetRoleLock(role);
        await roleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tokenSet = await LoadTokenSetAsync(role, cancellationToken).ConfigureAwait(false);
            if (tokenSet is null)
            {
                throw new OAuthException(
                    CoreStrings.Format(CoreStrings.OAuthNotAuthenticated, OAuthScopes.GetRoleDisplayName(role)),
                    errorCode: "not_authenticated",
                    isPermanent: true);
            }

            if (!forceRefresh && !tokenSet.IsExpiredOrExpiringSoon(timeProvider: _timeProvider))
            {
                return tokenSet.AccessToken;
            }

            if (string.IsNullOrWhiteSpace(tokenSet.RefreshToken))
            {
                throw new OAuthException(CoreStrings.OAuthNoRefreshToken, errorCode: "no_refresh_token", isPermanent: true);
            }

            var resolvedConfig = clientConfig is not null
                ? OAuthClientConfigValidator.Validate(clientConfig.ClientId, clientConfig.ClientSecret)
                : await LoadClientConfigAsync(cancellationToken).ConfigureAwait(false);

            if (resolvedConfig is null)
            {
                throw new OAuthException(CoreStrings.OAuthClientIdRequired, errorCode: "missing_client_config", isPermanent: true);
            }

            var refreshed = await RefreshTokenAsync(resolvedConfig, tokenSet, cancellationToken).ConfigureAwait(false);
            await SaveTokenSetAsync(role, refreshed, cancellationToken).ConfigureAwait(false);
            return refreshed.AccessToken;
        }
        finally
        {
            roleLock.Release();
        }
    }

    private async Task<OAuthTokenSet> ExchangeAuthorizationCodeAsync(
        OAuthClientConfig config,
        string code,
        string redirectUri,
        string codeVerifier,
        string defaultScope,
        CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("client_id", config.ClientId),
            new KeyValuePair<string, string>("client_secret", config.ClientSecret),
            new KeyValuePair<string, string>("redirect_uri", redirectUri),
            new KeyValuePair<string, string>("code_verifier", codeVerifier)
        ]);

        using var response = await _httpClient.PostAsync(_endpoints.TokenEndpoint, form, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var safeBody = SecretRedactor.Redact(body);
            throw new OAuthException(
                CoreStrings.Format(CoreStrings.OAuthTokenExchangeFailed, (int)response.StatusCode, safeBody),
                isPermanent: IsPermanentOAuthStatus(response.StatusCode));
        }

        return ParseTokenResponse(body, existingRefreshToken: null, defaultScope: defaultScope);
    }

    private async Task<OAuthTokenSet> RefreshTokenAsync(
        OAuthClientConfig config,
        OAuthTokenSet currentTokenSet,
        CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new KeyValuePair<string, string>("refresh_token", currentTokenSet.RefreshToken!),
            new KeyValuePair<string, string>("client_id", config.ClientId),
            new KeyValuePair<string, string>("client_secret", config.ClientSecret)
        ]);

        using var response = await _httpClient.PostAsync(_endpoints.TokenEndpoint, form, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var safeBody = SecretRedactor.Redact(body);
            throw new OAuthException(
                CoreStrings.Format(CoreStrings.OAuthTokenRefreshFailed, (int)response.StatusCode, safeBody),
                isPermanent: IsPermanentOAuthStatus(response.StatusCode));
        }

        return ParseTokenResponse(body, currentTokenSet.RefreshToken, currentTokenSet.Scope);
    }

    private OAuthTokenSet ParseTokenResponse(string json, string? existingRefreshToken, string defaultScope)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var accessToken = root.TryGetProperty("access_token", out var atEl) ? atEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new OAuthException(CoreStrings.DriveApiInvalidResponse, isPermanent: false);
        }

        var refreshToken = root.TryGetProperty("refresh_token", out var rtEl) && rtEl.ValueKind == JsonValueKind.String
            ? rtEl.GetString()
            : existingRefreshToken;

        var expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt64(out var seconds)
            ? seconds
            : 3600;

        var scope = root.TryGetProperty("scope", out var scEl) && scEl.ValueKind == JsonValueKind.String
            ? scEl.GetString() ?? defaultScope
            : defaultScope;

        var tokenType = root.TryGetProperty("token_type", out var ttEl) && ttEl.ValueKind == JsonValueKind.String
            ? ttEl.GetString() ?? "Bearer"
            : "Bearer";

        var expiresAt = _timeProvider.GetUtcNow().AddSeconds(expiresIn);
        return new OAuthTokenSet(accessToken, refreshToken, expiresAt, scope, tokenType);
    }

    private Task SaveTokenSetAsync(AccountRole role, OAuthTokenSet tokenSet, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(tokenSet);
        return _secretStore.SaveSecretAsync(GetTokenSecretKey(role), json, cancellationToken);
    }

    private SemaphoreSlim GetRoleLock(AccountRole role) => role switch
    {
        AccountRole.Source => _sourceLock,
        AccountRole.Destination => _destinationLock,
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    private Uri BuildAuthorizationUri(
        string clientId,
        string redirectUri,
        string scope,
        string codeChallenge,
        string state)
    {
        var builder = new UriBuilder(_endpoints.AuthEndpoint);
        NameValueCollection query = HttpUtility.ParseQueryString(string.Empty);
        query["client_id"] = clientId;
        query["redirect_uri"] = redirectUri;
        query["response_type"] = "code";
        query["scope"] = scope;
        query["code_challenge"] = codeChallenge;
        query["code_challenge_method"] = "S256";
        query["state"] = state;
        query["access_type"] = "offline";
        query["prompt"] = "consent select_account";
        builder.Query = query.ToString();
        return builder.Uri;
    }

    private static int GetAvailableLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static string GenerateRandomBase64Url(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Base64UrlEncode(bytes);
    }

    internal static string ComputeS256CodeChallenge(string codeVerifier)
    {
        var asciiBytes = Encoding.ASCII.GetBytes(codeVerifier);
        var hash = SHA256.HashData(asciiBytes);
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static bool FixedTimeStringEquals(string expected, string? actual)
    {
        if (actual is null)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static async Task WriteHtmlResponseAsync(
        HttpListenerResponse response,
        HttpStatusCode statusCode,
        string title,
        string heading,
        string body)
    {
        var html =
            $$"""
              <!DOCTYPE html>
              <html lang="ja">
              <head>
                <meta charset="utf-8" />
                <title>{{WebUtility.HtmlEncode(title)}}</title>
                <style>
                  body { font-family: "Yu Gothic UI", "Meiryo", sans-serif; margin: 48px; background: #f8fafc; color: #0f172a; }
                  .card { max-width: 560px; padding: 24px 28px; background: #ffffff; border: 1px solid #cbd5e1; border-radius: 10px; }
                  h1 { font-size: 20px; margin: 0 0 12px 0; }
                  p { font-size: 14px; line-height: 1.6; margin: 0; }
                </style>
              </head>
              <body>
                <div class="card">
                  <h1>{{WebUtility.HtmlEncode(heading)}}</h1>
                  <p>{{WebUtility.HtmlEncode(body)}}</p>
                </div>
              </body>
              </html>
              """;

        var buffer = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)statusCode;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        await response.OutputStream.WriteAsync(buffer).ConfigureAwait(false);
        await response.OutputStream.FlushAsync().ConfigureAwait(false);
        response.Close();
    }

    private static bool IsPermanentOAuthStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}
