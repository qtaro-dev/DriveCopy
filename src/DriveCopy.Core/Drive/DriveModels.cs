using System.Net;
using System.Text.Json.Serialization;

namespace DriveCopy.Core.Drive;

public sealed record DriveEndpoints(Uri BaseApiUri, Uri BaseUploadUri)
{
    public static DriveEndpoints GoogleDefaults { get; } = new(
        new Uri("https://www.googleapis.com/drive/v3/"),
        new Uri("https://www.googleapis.com/upload/drive/v3/"));
}

public sealed record DriveAboutInfo(string DisplayName, string EmailAddress);

public sealed record DriveCapabilities(
    [property: JsonPropertyName("canDownload")] bool CanDownload = true,
    [property: JsonPropertyName("canCopy")] bool CanCopy = true);

public sealed record DriveShortcutDetails(
    [property: JsonPropertyName("targetId")] string? TargetId,
    [property: JsonPropertyName("targetMimeType")] string? TargetMimeType);

public sealed record DriveFileMetadata
{
    public const string FolderMimeType = "application/vnd.google-apps.folder";
    public const string ShortcutMimeType = "application/vnd.google-apps.shortcut";
    public const string GoogleAppsMimePrefix = "application/vnd.google-apps.";

    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("mimeType")]
    public string MimeType { get; init; } = string.Empty;

    [JsonPropertyName("parents")]
    public IReadOnlyList<string> Parents { get; init; } = [];

    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? Size { get; init; }

    [JsonPropertyName("md5Checksum")]
    public string? Md5Checksum { get; init; }

    [JsonPropertyName("sha256Checksum")]
    public string? Sha256Checksum { get; init; }

    [JsonPropertyName("modifiedTime")]
    public DateTimeOffset? ModifiedTime { get; init; }

    [JsonPropertyName("capabilities")]
    public DriveCapabilities? Capabilities { get; init; }

    [JsonPropertyName("shortcutDetails")]
    public DriveShortcutDetails? ShortcutDetails { get; init; }

    [JsonPropertyName("appProperties")]
    public IReadOnlyDictionary<string, string>? AppProperties { get; init; }

    [JsonIgnore]
    public bool IsFolder => string.Equals(MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsShortcut => string.Equals(MimeType, ShortcutMimeType, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsGoogleWorkspaceNative =>
        MimeType.StartsWith(GoogleAppsMimePrefix, StringComparison.OrdinalIgnoreCase)
        && !IsFolder
        && !IsShortcut;
}

public sealed record DriveFileListPage(
    IReadOnlyList<DriveFileMetadata> Files,
    string? NextPageToken);

public sealed record ResumableUploadStatus(
    bool IsCompleted,
    long BytesCommitted,
    DriveFileMetadata? CompletedFile);

public sealed class DriveApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? ErrorReason { get; }
    public bool IsPermanent { get; }

    public DriveApiException(
        string message,
        HttpStatusCode statusCode,
        string? errorReason = null,
        bool isPermanent = false)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorReason = errorReason;
        IsPermanent = isPermanent;
    }

    public DriveApiException(
        string message,
        HttpStatusCode statusCode,
        Exception innerException,
        string? errorReason = null,
        bool isPermanent = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorReason = errorReason;
        IsPermanent = isPermanent;
    }
}
