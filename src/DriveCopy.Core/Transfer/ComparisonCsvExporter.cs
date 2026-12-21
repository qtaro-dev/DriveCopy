using System.Globalization;
using System.Text;
using DriveCopy.Core.Verification;

namespace DriveCopy.Core.Transfer;

/// <summary>
/// Exports <see cref="StructureComparisonReport"/> entries to UTF-8 BOM CSV with
/// secret redaction and CSV formula-injection neutralization.
/// </summary>
public static class ComparisonCsvExporter
{
    public static async Task ExportAsync(
        string filePath,
        StructureComparisonReport report,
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
            "SourceRelativePath,SourceName,DestinationRelativePath,DestinationName,ItemCategory,MimeType,SourceSizeBytes,DestSizeBytes,SourceId,DestId,ChecksumMethod,SourceChecksum,DestChecksum,ComparisonOutcome,OutcomeLabel,TransferState,DetailMessage")
            .ConfigureAwait(false);

        foreach (var entry in report.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = string.Join(
                ',',
                CsvLogExporter.EscapeCsvCell(entry.SourceRelativePath),
                CsvLogExporter.EscapeCsvCell(entry.SourceName),
                CsvLogExporter.EscapeCsvCell(entry.DestinationRelativePath ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestinationName ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.ItemCategory),
                CsvLogExporter.EscapeCsvCell(entry.MimeType),
                CsvLogExporter.EscapeCsvCell(entry.SourceSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.SourceId ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestId ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.ChecksumMethod ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.SourceChecksum ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.DestChecksum ?? string.Empty),
                CsvLogExporter.EscapeCsvCell(entry.Outcome.ToString()),
                CsvLogExporter.EscapeCsvCell(entry.OutcomeLabel),
                CsvLogExporter.EscapeCsvCell(entry.TransferState),
                CsvLogExporter.EscapeCsvCell(entry.DetailMessage ?? string.Empty));

            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
