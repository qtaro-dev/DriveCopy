using System.Text.RegularExpressions;

namespace DriveCopy.Core.Security;

/// <summary>
/// Masks sensitive tokens, credentials, authorization codes, and resumable upload session URIs
/// before writing logs or surfacing exception messages.
/// </summary>
public static partial class SecretRedactor
{
    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = input;

        // Redact Bearer tokens (e.g. Authorization: Bearer ya29.xxx)
        result = BearerRegex().Replace(result, "Bearer [REDACTED]");

        // Redact full resumable upload URIs (https://.../upload/... or http://.../upload/...)
        result = UploadUriRegex().Replace(result, "[REDACTED_UPLOAD_URI]");

        // Redact JSON token/secret fields ("access_token": "...")
        result = JsonSecretFieldRegex().Replace(result, "\"$1\":\"[REDACTED]\"");

        // Redact query/form parameters (access_token=..., refresh_token=..., client_secret=..., code=..., upload_id=...)
        result = QuerySecretParamRegex().Replace(result, "$1=[REDACTED]");

        return result;
    }

    public static string RedactException(Exception? exception)
    {
        if (exception is null)
        {
            return string.Empty;
        }

        return Redact(exception.Message);
    }

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]+=*")]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"(?i)https?://[^\s""'<>]*/upload/[^\s""'<>]*")]
    private static partial Regex UploadUriRegex();

    [GeneratedRegex(@"(?i)""(access_token|refresh_token|client_secret|id_token|code_verifier|code|upload_id|session_uri|uploadSessionUri)""\s*:\s*""[^""]*""")]
    private static partial Regex JsonSecretFieldRegex();

    [GeneratedRegex(@"(?i)\b(access_token|refresh_token|client_secret|id_token|code_verifier|code|upload_id|token)=([^&\s""'<>]+)")]
    private static partial Regex QuerySecretParamRegex();
}
