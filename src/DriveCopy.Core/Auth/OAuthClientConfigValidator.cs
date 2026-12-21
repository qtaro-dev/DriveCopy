using System.Text.Json;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Auth;

/// <summary>
/// Validates OAuth 2.0 Desktop client credentials and parses Google Cloud client_secret_*.json files.
/// Strictly rejects empty values, placeholder credentials, and API-key-only inputs.
/// </summary>
public static class OAuthClientConfigValidator
{
    private static readonly string[] s_placeholderTokens =
    [
        "your_client_id",
        "your-client-id",
        "your_client_secret",
        "your-client-secret",
        "dummy",
        "placeholder",
        "changeme"
    ];

    public static OAuthClientConfig ParseFromGoogleDesktopJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new OAuthException(CoreStrings.OAuthInvalidClientJson, isPermanent: true);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new OAuthException(CoreStrings.OAuthInvalidClientJson, isPermanent: true);
            }

            if (root.TryGetProperty("web", out _) && !root.TryGetProperty("installed", out _))
            {
                throw new OAuthException(CoreStrings.OAuthWebClientJsonNotSupported, isPermanent: true);
            }

            if (!root.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object)
            {
                throw new OAuthException(CoreStrings.OAuthInvalidClientJson, isPermanent: true);
            }

            var clientId = installed.TryGetProperty("client_id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;
            var clientSecret = installed.TryGetProperty("client_secret", out var secretEl) && secretEl.ValueKind == JsonValueKind.String
                ? secretEl.GetString()
                : null;

            return Validate(clientId, clientSecret);
        }
        catch (OAuthException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new OAuthException(CoreStrings.OAuthInvalidClientJson, ex, isPermanent: true);
        }
    }

    public static OAuthClientConfig Validate(string? clientId, string? clientSecret)
    {
        var trimmedId = clientId?.Trim();
        var trimmedSecret = clientSecret?.Trim();

        if (LooksLikeGoogleApiKey(trimmedId) || LooksLikeGoogleApiKey(trimmedSecret))
        {
            throw new OAuthException(CoreStrings.OAuthApiKeyNotSupported, errorCode: "api_key_not_supported", isPermanent: true);
        }

        if (string.IsNullOrWhiteSpace(trimmedId))
        {
            throw new OAuthException(CoreStrings.OAuthClientIdRequired, errorCode: "client_id_required", isPermanent: true);
        }

        if (string.IsNullOrWhiteSpace(trimmedSecret))
        {
            throw new OAuthException(CoreStrings.OAuthClientSecretRequired, errorCode: "client_secret_required", isPermanent: true);
        }

        if (IsPlaceholder(trimmedId) || IsPlaceholder(trimmedSecret))
        {
            throw new OAuthException(CoreStrings.OAuthPlaceholderRejected, errorCode: "placeholder_rejected", isPermanent: true);
        }

        return new OAuthClientConfig(trimmedId, trimmedSecret);
    }

    private static bool LooksLikeGoogleApiKey(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.StartsWith("AIza", StringComparison.Ordinal);

    private static bool IsPlaceholder(string value)
    {
        if (value.StartsWith('<') && value.EndsWith('>'))
        {
            return true;
        }

        foreach (var token in s_placeholderTokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
