using System.Text.RegularExpressions;
using System.Web;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Scanning;

/// <summary>
/// Extracts a Google Drive folder ID from raw folder IDs or Google Drive URLs.
/// </summary>
public static partial class DriveFolderInputParser
{
    public static string ExtractFolderId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException(CoreStrings.FolderInvalidInput, nameof(input));
        }

        var trimmed = input.Trim();
        if (string.Equals(trimmed, "root", StringComparison.OrdinalIgnoreCase))
        {
            return "root";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            // Match /folders/{id}
            var folderMatch = FoldersPathRegex().Match(uri.AbsolutePath);
            if (folderMatch.Success)
            {
                var id = Uri.UnescapeDataString(folderMatch.Groups["id"].Value);
                if (IsValidDriveId(id))
                {
                    return id;
                }
            }

            // Match ?id={id} (e.g., https://drive.google.com/open?id=... or /folderview?id=...)
            var query = HttpUtility.ParseQueryString(uri.Query);
            var queryId = query["id"];
            if (!string.IsNullOrWhiteSpace(queryId) && IsValidDriveId(queryId.Trim()))
            {
                return queryId.Trim();
            }

            throw new ArgumentException(CoreStrings.FolderInvalidInput, nameof(input));
        }

        // Allow "id=..." shorthand
        if (trimmed.StartsWith("id=", StringComparison.OrdinalIgnoreCase))
        {
            var raw = trimmed[3..].Trim();
            if (IsValidDriveId(raw))
            {
                return raw;
            }
        }

        if (IsValidDriveId(trimmed))
        {
            return trimmed;
        }

        throw new ArgumentException(CoreStrings.FolderInvalidInput, nameof(input));
    }

    private static bool IsValidDriveId(string candidate) =>
        !string.IsNullOrWhiteSpace(candidate) && ValidDriveIdRegex().IsMatch(candidate);

    [GeneratedRegex(@"/folders/(?<id>[A-Za-z0-9_-]+)")]
    private static partial Regex FoldersPathRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{3,256}$")]
    private static partial Regex ValidDriveIdRegex();
}
