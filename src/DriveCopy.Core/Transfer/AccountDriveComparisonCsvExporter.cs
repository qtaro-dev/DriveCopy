using System.Globalization;
using System.Text;
using DriveCopy.Core.Verification;

namespace DriveCopy.Core.Transfer;

/// <summary>
/// Exports <see cref="AccountDriveComparisonReport"/> entries to UTF-8 BOM CSV with
/// secret redaction and CSV formula-injection neutralization.
/// </summary>
public static class AccountDriveComparisonCsvExporter
{
    public static async Task ExportAsync(
        string filePath,
        AccountDriveComparisonReport report,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        ArgumentNullException.ThrowIfNull(report);

        var fullPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        await using var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65536);

        await writer.WriteLineAsync(
            "ComparisonOutcome,OutcomeLabel,ItemCategory,RelativePath,FileName,MimeType,SourceSizeBytes,DestSizeBytes,VerificationMethod,SourceMd5,DestMd5,SourceSha256,DestSha256,SourceId,DestId,DestinationRelativePath,Reason")
            .ConfigureAwait(false);

        foreach (var entry in report.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = string.Join(
                ',',
                CsvLogExporter.EscapeCsvCell(entry.Outcome.ToString()),
                CsvLogExporter.EscapeCsvCell(entry.OutcomeLabel),
                CsvLogExporter.EscapeCsvCell(entry.ItemCategory),
                CsvLogExporter.EscapeCsvCell(entry.RelativePath),
                CsvLogExporter.EscapeCsvCell(entry.FileName),
                CsvLogExporter.EscapeCsvCell(entry.MimeType),
                CsvLogExporter.EscapeCsvCell(entry.SourceSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.VerificationMethod),
                CsvLogExporter.EscapeCsvCell(entry.SourceMd5 ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestMd5 ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.SourceSha256 ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestSha256 ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.SourceId ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestId ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestinationRelativePath ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.Reason ?? string.Empty));

            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
