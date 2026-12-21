using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Auth;

public enum AccountRole
{
    Source = 0,
    Destination = 1
}

public sealed record OAuthClientConfig(string ClientId, string ClientSecret);

public sealed record OAuthEndpoints(Uri AuthEndpoint, Uri TokenEndpoint, Uri RevokeEndpoint)
{
    public static OAuthEndpoints GoogleDefaults { get; } = new(
        new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
        new Uri("https://oauth2.googleapis.com/token"),
        new Uri("https://oauth2.googleapis.com/revoke"));
}

public sealed record OAuthTokenSet(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc,
    string Scope,
    string TokenType)
{
    public bool IsExpiredOrExpiringSoon(TimeSpan? buffer = null, TimeProvider? timeProvider = null)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var effectiveBuffer = buffer ?? TimeSpan.FromMinutes(2);
        return ExpiresAtUtc <= now.Add(effectiveBuffer);
    }
}

public sealed record AuthenticatedAccount(
    AccountRole Role,
    string Email,
    string DisplayName,
    string Scope,
    DateTimeOffset AuthenticatedAtUtc);

public sealed record OAuthDisconnectResult(
    bool WasConnected,
    bool RemoteRevokeSucceeded,
    string? WarningMessage);

public sealed class OAuthException : Exception
{
    public string? ErrorCode { get; }
    public bool IsPermanent { get; }

    public OAuthException(string message, string? errorCode = null, bool isPermanent = false)
        : base(message)
    {
        ErrorCode = errorCode;
        IsPermanent = isPermanent;
    }

    public OAuthException(string message, Exception innerException, string? errorCode = null, bool isPermanent = false)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        IsPermanent = isPermanent;
    }
}

public static class OAuthScopes
{
    public const string DriveReadOnly = "https://www.googleapis.com/auth/drive.readonly";
    public const string DriveFull = "https://www.googleapis.com/auth/drive";

    public static string GetScopeForRole(AccountRole role) => role switch
    {
        AccountRole.Source => DriveReadOnly,
        AccountRole.Destination => DriveFull,
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    public static string GetRoleDisplayName(AccountRole role) => role switch
    {
        AccountRole.Source => CoreStrings.OAuthRoleSource,
        AccountRole.Destination => CoreStrings.OAuthRoleDestination,
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };
}
