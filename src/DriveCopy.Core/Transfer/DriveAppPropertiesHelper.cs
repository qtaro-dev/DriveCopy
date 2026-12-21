using System.Security.Cryptography;
using System.Text;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Transfer;

/// <summary>
/// Builds and validates Google Drive <c>appProperties</c> dictionaries while enforcing the
/// Drive API v3 limit of 124 UTF-8 bytes per (key + value) entry.
/// </summary>
public static class DriveAppPropertiesHelper
{
    public const int MaxEntryUtf8Bytes = 124;
    public const string JobKey = "dc_job";
    public const string SourceIdKey = "dc_src";
    public const string ModifiedTicksKey = "dc_mod";

    public static IReadOnlyDictionary<string, string> CreateForFolder(string jobId, string sourceId)
    {
        var dict = new Dictionary<string, string>
        {
            [JobKey] = NormalizeValue(JobKey, jobId),
            [SourceIdKey] = NormalizeValue(SourceIdKey, sourceId)
        };
        ValidateEntries(dict);
        return dict;
    }

    public static IReadOnlyDictionary<string, string> CreateForFile(
        string jobId,
        string sourceId,
        DateTimeOffset? modifiedTime)
    {
        var dict = new Dictionary<string, string>
        {
            [JobKey] = NormalizeValue(JobKey, jobId),
            [SourceIdKey] = NormalizeValue(SourceIdKey, sourceId)
        };

        if (modifiedTime.HasValue)
        {
            dict[ModifiedTicksKey] = modifiedTime.Value.UtcTicks.ToString("x");
        }

        ValidateEntries(dict);
        return dict;
    }

    public static string BuildAppPropertiesQuery(string parentId, string jobId, string sourceId)
    {
        var safeParent = EscapeQueryValue(parentId);
        var safeJob = EscapeQueryValue(NormalizeValue(JobKey, jobId));
        var safeSrc = EscapeQueryValue(NormalizeValue(SourceIdKey, sourceId));

        return $"'{safeParent}' in parents and appProperties has {{ key='{JobKey}' and value='{safeJob}' }} and appProperties has {{ key='{SourceIdKey}' and value='{safeSrc}' }} and trashed = false";
    }

    public static void ValidateEntries(IReadOnlyDictionary<string, string> appProperties)
    {
        ArgumentNullException.ThrowIfNull(appProperties);
        foreach (var kv in appProperties)
        {
            var byteCount = Encoding.UTF8.GetByteCount(kv.Key) + Encoding.UTF8.GetByteCount(kv.Value);
            if (byteCount > MaxEntryUtf8Bytes)
            {
                throw new ArgumentException(
                    CoreStrings.Format(CoreStrings.AppPropertiesLimitExceeded, kv.Key),
                    nameof(appProperties));
            }
        }
    }

    public static string NormalizeValue(string key, string rawValue)
    {
        var keyBytes = Encoding.UTF8.GetByteCount(key);
        var maxValBytes = MaxEntryUtf8Bytes - keyBytes;
        if (maxValBytes <= 0)
        {
            throw new ArgumentException(CoreStrings.Format(CoreStrings.AppPropertiesLimitExceeded, key), nameof(key));
        }

        if (Encoding.UTF8.GetByteCount(rawValue) <= maxValBytes)
        {
            return rawValue;
        }

        // Deterministic 64-byte SHA-256 hex fits comfortably inside 124 - keyBytes
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawValue)));
    }

    private static string EscapeQueryValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("'", "\\'", StringComparison.Ordinal);
}
