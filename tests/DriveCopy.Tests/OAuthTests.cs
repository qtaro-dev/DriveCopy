using System.Net;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Security;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed class OAuthTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyOAuthTests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _server = null!;

    public Task InitializeAsync()
    {
        _server = new MockGoogleServer();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AuthenticateAsync_WithPkceAndState_SucceedsAndStoresSeparateSourceAndDestinationSessions()
    {
        var store = new DpapiSecretStore(_tempDir);
        var browser = new LoopbackTestBrowserLauncher();
        var oauthService = new GoogleOAuthService(store, new HttpClient(), browser, _server.OAuthEndpoints);
        var clientConfig = new OAuthClientConfig("test-client-id.apps.googleusercontent.com", "test-client-secret");

        _server.NextAuthUserEmail = "source@example.com";
        _server.NextAuthDisplayName = "Source User";
        var sourceToken = await oauthService.AuthenticateAsync(AccountRole.Source, clientConfig);
        var callbackHtml = await browser.LastCallbackResponseTask!;

        Assert.Equal(OAuthScopes.DriveReadOnly, sourceToken.Scope);
        Assert.Contains(CoreStrings.OAuthBrowserSuccessHeading, callbackHtml);

        _server.NextAuthUserEmail = "dest@example.com";
        _server.NextAuthDisplayName = "Dest User";
        var destToken = await oauthService.AuthenticateAsync(AccountRole.Destination, clientConfig);

        Assert.Equal(OAuthScopes.DriveFull, destToken.Scope);
        Assert.NotEqual(sourceToken.AccessToken, destToken.AccessToken);

        var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauthService, endpoints: _server.DriveEndpoints, clientConfig: clientConfig);
        var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauthService, endpoints: _server.DriveEndpoints, clientConfig: clientConfig);

        var sourceAbout = await sourceClient.GetAboutAsync();
        var destAbout = await destClient.GetAboutAsync();

        Assert.Equal("source@example.com", sourceAbout.EmailAddress);
        Assert.Equal("dest@example.com", destAbout.EmailAddress);

        // Disconnecting Source leaves Destination intact
        var disconnect = await oauthService.DisconnectAsync(AccountRole.Source);
        Assert.True(disconnect.WasConnected);
        Assert.True(disconnect.RemoteRevokeSucceeded);
        Assert.False(await oauthService.HasSessionAsync(AccountRole.Source));
        Assert.True(await oauthService.HasSessionAsync(AccountRole.Destination));
    }

    [Fact]
    public async Task AuthenticateAsync_WhenStateIsTampered_ThrowsOAuthExceptionAndDoesNotSaveToken()
    {
        _server.TamperOAuthState = true;
        var store = new DpapiSecretStore(_tempDir);
        var browser = new LoopbackTestBrowserLauncher();
        var oauthService = new GoogleOAuthService(store, new HttpClient(), browser, _server.OAuthEndpoints);
        var clientConfig = new OAuthClientConfig("test-client-id.apps.googleusercontent.com", "test-client-secret");

        var ex = await Assert.ThrowsAsync<OAuthException>(() =>
            oauthService.AuthenticateAsync(AccountRole.Source, clientConfig));

        Assert.Equal("state_mismatch", ex.ErrorCode);
        Assert.False(await oauthService.HasSessionAsync(AccountRole.Source));
    }

    [Fact]
    public async Task DisconnectAsync_WhenRemoteRevokeFails_StillRemovesLocalDpapiSecret()
    {
        var store = new DpapiSecretStore(_tempDir);
        var browser = new LoopbackTestBrowserLauncher();
        var oauthService = new GoogleOAuthService(store, new HttpClient(), browser, _server.OAuthEndpoints);
        var clientConfig = new OAuthClientConfig("test-client-id.apps.googleusercontent.com", "test-client-secret");

        await oauthService.AuthenticateAsync(AccountRole.Destination, clientConfig);
        Assert.True(await oauthService.HasSessionAsync(AccountRole.Destination));

        _server.FailRevokeEndpoint = true;
        var result = await oauthService.DisconnectAsync(AccountRole.Destination);

        Assert.True(result.WasConnected);
        Assert.False(result.RemoteRevokeSucceeded);
        Assert.NotNull(result.WarningMessage);
        Assert.False(await oauthService.HasSessionAsync(AccountRole.Destination));
    }

    [Fact]
    public async Task ForceRefreshAndAutomaticRefresh_UpdatesTokenAndRetries401()
    {
        var store = new DpapiSecretStore(_tempDir);
        var browser = new LoopbackTestBrowserLauncher();
        var oauthService = new GoogleOAuthService(store, new HttpClient(), browser, _server.OAuthEndpoints);
        var clientConfig = new OAuthClientConfig("test-client-id.apps.googleusercontent.com", "test-client-secret");

        _server.NextAuthUserEmail = "refresh@example.com";
        var initialToken = await oauthService.AuthenticateAsync(AccountRole.Source, clientConfig);

        // Inject one 401 Unauthorized on Drive API -> GoogleDriveApiClient should force-refresh and retry once
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(HttpStatusCode.Unauthorized, "authError"));
        var client = new GoogleDriveApiClient(AccountRole.Source, oauthService, endpoints: _server.DriveEndpoints, clientConfig: clientConfig);
        var about = await client.GetAboutAsync();

        Assert.Equal("refresh@example.com", about.EmailAddress);
        Assert.Equal(1, _server.TokenRefreshCount);

        var updatedToken = await oauthService.LoadTokenSetAsync(AccountRole.Source);
        Assert.NotNull(updatedToken);
        Assert.NotEqual(initialToken.AccessToken, updatedToken!.AccessToken);
    }

    [Theory]
    [InlineData("AIzaSyDummyApiKeyValue123456", "")]
    [InlineData("AIzaSyDummyApiKeyValue123456", "some-secret")]
    [InlineData("", "some-secret")]
    [InlineData("valid-client-id", "")]
    [InlineData("YOUR_CLIENT_ID", "valid-secret")]
    public void OAuthClientConfigValidator_RejectsApiKeyEmptyAndPlaceholderInputs(string clientId, string clientSecret)
    {
        var ex = Assert.Throws<OAuthException>(() => OAuthClientConfigValidator.Validate(clientId, clientSecret));
        Assert.True(ex.IsPermanent);
    }

    [Fact]
    public void OAuthClientConfigValidator_ParsesInstalledJsonAndRejectsWebJson()
    {
        const string installedJson = """
            {
              "installed": {
                "client_id": "1234567890-abc.apps.googleusercontent.com",
                "client_secret": "GOCSPX-valid-secret-value",
                "redirect_uris": ["http://localhost"]
              }
            }
            """;

        var parsed = OAuthClientConfigValidator.ParseFromGoogleDesktopJson(installedJson);
        Assert.Equal("1234567890-abc.apps.googleusercontent.com", parsed.ClientId);
        Assert.Equal("GOCSPX-valid-secret-value", parsed.ClientSecret);

        const string webJson = """
            {
              "web": {
                "client_id": "1234567890-abc.apps.googleusercontent.com",
                "client_secret": "GOCSPX-valid-secret-value"
              }
            }
            """;

        var webEx = Assert.Throws<OAuthException>(() => OAuthClientConfigValidator.ParseFromGoogleDesktopJson(webJson));
        Assert.Equal(CoreStrings.OAuthWebClientJsonNotSupported, webEx.Message);
    }

    private sealed class LoopbackTestBrowserLauncher : IBrowserLauncher
    {
        public Task<string>? LastCallbackResponseTask { get; private set; }

        public Task LaunchAsync(Uri authorizationUri, CancellationToken cancellationToken = default)
        {
            LastCallbackResponseTask = Task.Run(async () =>
            {
                using var handler = new HttpClientHandler { AllowAutoRedirect = true };
                using var http = new HttpClient(handler);
                using var response = await http.GetAsync(authorizationUri, cancellationToken).ConfigureAwait(false);
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken);

            return Task.CompletedTask;
        }
    }
}
