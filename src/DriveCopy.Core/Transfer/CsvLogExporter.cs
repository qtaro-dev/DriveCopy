using System.Globalization;
using System.Text;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Security;

namespace DriveCopy.Core.Transfer;

public sealed record TransferLogRow(
    DateTimeOffset TimestampUtc,
    string SourcePath,
    string SourceId,
    string DestinationName,
    string? DestinationId,
    string FileName,
    long? SizeBytes,
    string? ChecksumMethod,
    string? ChecksumValue,
    string State,
    int RetryCount,
    string? Message,
    string DownloadStatus = "",
    string UploadStatus = "",
    string VerifyStatus = "",
    DateTimeOffset? DownloadStartedUtc = null,
    DateTimeOffset? DownloadEndedUtc = null,
    double? DownloadDurationMs = null,
    double? AvgDownloadBps = null,
    DateTimeOffset? UploadStartedUtc = null,
    DateTimeOffset? UploadEndedUtc = null,
    double? UploadDurationMs = null,
    double? AvgUploadBps = null,
    DateTimeOffset? VerifyStartedUtc = null,
    DateTimeOffset? VerifyEndedUtc = null,
    double? VerifyDurationMs = null,
    double? TotalDurationMs = null,
    double? WaitDurationMs = null,
    string? MimeType = null,
    string? ItemCategory = null,
    string? ConfiguredParallelism = null,
    string? EffectiveParallelism = null,
    double? DownloadWaitMs = null,
    double? UploadWaitMs = null,
    double? VerifyWaitMs = null,
    double? AvgVerifyBps = null,
    int? ThrottleCount = null,
    long? PeakTempBytes = null,
    string? ExclusionReason = null,
    string? ComparisonStatus = null);

/// <summary>
/// Exports transfer logs to UTF-8 CSV with BOM using constant-memory buffered streaming,
/// redacts sensitive tokens/URIs, and neutralizes CSV formula injection (=, +, -, @, Tab, CR).
/// </summary>
public static class CsvLogExporter
{
    public static Task ExportAsync(
        string filePath,
        IEnumerable<TransferLogEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var rows = entries.Select(e => new TransferLogRow(
            e.TimestampUtc,
            e.SourcePath,
            e.SourceId,
            e.DestPath ?? string.Empty,
            e.DestId,
            e.FileName,
            e.SizeBytes,
            e.ChecksumAlgorithm,
            e.ChecksumValue,
            e.OutcomeState.ToString(),
            e.RetryCount,
            e.Message,
            e.DownloadStatus,
            e.UploadStatus,
            e.VerifyStatus,
            e.DownloadStartedUtc,
            e.DownloadEndedUtc,
            e.DownloadDurationMs,
            e.AvgDownloadBps,
            e.UploadStartedUtc,
            e.UploadEndedUtc,
            e.UploadDurationMs,
            e.AvgUploadBps,
            e.VerifyStartedUtc,
            e.VerifyEndedUtc,
            e.VerifyDurationMs,
            e.TotalDurationMs,
            e.WaitDurationMs,
            e.MimeType,
            e.ItemCategory,
            e.ConfiguredParallelism,
            e.EffectiveParallelism,
            e.DownloadWaitMs,
            e.UploadWaitMs,
            e.VerifyWaitMs,
            e.AvgVerifyBps,
            e.ThrottleCount,
            e.PeakTempBytes,
            e.ExclusionReason,
            e.ComparisonStatus));
        return ExportAsync(filePath, rows, cancellationToken);
    }

    public static async Task ExportAsync(
        string filePath,
        IEnumerable<TransferLogRow> rows,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        ArgumentNullException.ThrowIfNull(rows);

        var fullPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        await using var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65536);

        await writer.WriteLineAsync(
            "TimestampUtc,SourcePath,SourceId,DestinationName,DestinationId,FileName,SizeBytes,ChecksumMethod,ChecksumValue,DownloadStatus,UploadStatus,VerifyStatus,State,RetryCount,Message,DownloadStartedUtc,DownloadEndedUtc,DownloadDurationMs,AvgDownloadBps,UploadStartedUtc,UploadEndedUtc,UploadDurationMs,AvgUploadBps,VerifyStartedUtc,VerifyEndedUtc,VerifyDurationMs,TotalDurationMs,WaitDurationMs,MimeType,ItemCategory,ConfiguredParallelism,EffectiveParallelism,DownloadWaitMs,UploadWaitMs,VerifyWaitMs,AvgVerifyBps,ThrottleCount,PeakTempBytes,ExclusionReason,ComparisonStatus")
            .ConfigureAwait(false);

        var sb = new StringBuilder(512);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Clear();

            sb.Append(EscapeCsvCell(row.TimestampUtc.ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(EscapeCsvCell(row.SourcePath)).Append(',');
            sb.Append(EscapeCsvCell(row.SourceId)).Append(',');
            sb.Append(EscapeCsvCell(row.DestinationName)).Append(',');
            sb.Append(EscapeCsvCell(row.DestinationId ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.FileName)).Append(',');
            sb.Append(EscapeCsvCell(row.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.ChecksumMethod ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.ChecksumValue ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.DownloadStatus)).Append(',');
            sb.Append(EscapeCsvCell(row.UploadStatus)).Append(',');
            sb.Append(EscapeCsvCell(row.VerifyStatus)).Append(',');
            sb.Append(EscapeCsvCell(row.State)).Append(',');
            sb.Append(EscapeCsvCell(row.RetryCount.ToString(CultureInfo.InvariantCulture))).Append(',');
            sb.Append(EscapeCsvCell(row.Message ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(FormatTimestamp(row.DownloadStartedUtc))).Append(',');
            sb.Append(EscapeCsvCell(FormatTimestamp(row.DownloadEndedUtc))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.DownloadDurationMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.AvgDownloadBps))).Append(',');
            sb.Append(EscapeCsvCell(FormatTimestamp(row.UploadStartedUtc))).Append(',');
            sb.Append(EscapeCsvCell(FormatTimestamp(row.UploadEndedUtc))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.UploadDurationMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.AvgUploadBps))).Append(',');
            sb.Append(EscapeCsvCell(FormatTimestamp(row.VerifyStartedUtc))).Append(',');
            sb.Append(EscapeCsvCell(FormatTimestamp(row.VerifyEndedUtc))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.VerifyDurationMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.TotalDurationMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.WaitDurationMs))).Append(',');
            sb.Append(EscapeCsvCell(row.MimeType ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.ItemCategory ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.ConfiguredParallelism ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.EffectiveParallelism ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.DownloadWaitMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.UploadWaitMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.VerifyWaitMs))).Append(',');
            sb.Append(EscapeCsvCell(FormatNumber(row.AvgVerifyBps))).Append(',');
            sb.Append(EscapeCsvCell(row.ThrottleCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.PeakTempBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.ExclusionReason ?? string.Empty)).Append(',');
            sb.Append(EscapeCsvCell(row.ComparisonStatus ?? string.Empty));

            await writer.WriteLineAsync(sb.ToString()).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static string EscapeCsvCell(string? raw)
    {
        var value = SecretRedactor.Redact(raw);

        // Neutralize spreadsheet formula injection
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        var mustQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (mustQuote)
        {
            value = $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return value;
    }

    private static string FormatTimestamp(DateTimeOffset? value) =>
        value.HasValue ? value.Value.ToString("O", CultureInfo.InvariantCulture) : string.Empty;

    private static string FormatNumber(double? value) =>
        value.HasValue ? value.Value.ToString("F2", CultureInfo.InvariantCulture) : string.Empty;
}
