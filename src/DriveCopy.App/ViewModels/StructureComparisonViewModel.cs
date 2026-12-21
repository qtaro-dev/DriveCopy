using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;

namespace DriveCopy.App.ViewModels;

public sealed record ComparisonOutcomeFilterOption(StructureComparisonOutcome? Outcome, string Label)
{
    public override string ToString() => Label;
}

public sealed record StructureComparisonEntryViewItem(
    StructureComparisonEntry Entry,
    string SourceSizeDisplay,
    string DestSizeDisplay,
    string SourceIdDisplay,
    string DestIdDisplay,
    string ChecksumMethodDisplay,
    string DestPathDisplay,
    string DetailDisplay);

public sealed class StructureComparisonViewModel : ViewModelBase
{
    private readonly IDialogService _dialogService;
    private readonly StructureComparisonReport _report;
    private readonly List<StructureComparisonEntryViewItem> _allEntries;

    private string _searchText = string.Empty;
    private ComparisonOutcomeFilterOption _selectedOutcomeFilter;

    public StructureComparisonViewModel(
        IDialogService dialogService,
        StructureComparisonReport report)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _report = report ?? throw new ArgumentNullException(nameof(report));

        OutcomeFilters =
        [
            new ComparisonOutcomeFilterOption(null, UiStrings.ComparisonFilterAll),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.Matched, UiStrings.ComparisonFilterMatched),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.Renamed, UiStrings.ComparisonFilterRenamed),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.ExcludedOrHold, UiStrings.ComparisonFilterExcluded),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.Failed, UiStrings.ComparisonFilterFailed),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.MissingOnDestination, UiStrings.ComparisonFilterMissing),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.SizeOrChecksumMismatch, UiStrings.ComparisonFilterMismatch),
            new ComparisonOutcomeFilterOption(StructureComparisonOutcome.ExtraOrDuplicateOnDestination, UiStrings.ComparisonFilterDuplicateOrExtra)
        ];
        _selectedOutcomeFilter = OutcomeFilters[0];

        _allEntries = report.Entries
            .Select(e => new StructureComparisonEntryViewItem(
                Entry: e,
                SourceSizeDisplay: e.SourceSizeBytes.HasValue ? ByteSizeFormatter.FormatDecimal(e.SourceSizeBytes.Value) : "-",
                DestSizeDisplay: e.DestSizeBytes.HasValue ? ByteSizeFormatter.FormatDecimal(e.DestSizeBytes.Value) : "-",
                SourceIdDisplay: e.SourceId ?? "-",
                DestIdDisplay: e.DestId ?? "-",
                ChecksumMethodDisplay: string.IsNullOrWhiteSpace(e.ChecksumMethod) ? "-" : e.ChecksumMethod,
                DestPathDisplay: string.IsNullOrWhiteSpace(e.DestinationRelativePath) ? (e.DestinationName ?? "-") : e.DestinationRelativePath,
                DetailDisplay: e.DetailMessage ?? string.Empty))
            .ToList();

        FilteredEntries = new ObservableCollection<StructureComparisonEntryViewItem>(_allEntries);

        SummaryText = UiStrings.Format(
            UiStrings.ComparisonSummaryFormat,
            report.SourceFolderCount,
            report.SourceBinaryFileCount,
            ByteSizeFormatter.FormatDecimal(report.SourceBinaryBytes),
            report.DestFolderCount,
            report.DestFileCount,
            ByteSizeFormatter.FormatDecimal(report.DestTotalBytes),
            report.MatchedCount,
            report.RenamedCount,
            report.ExcludedCount,
            report.FailedCount,
            report.MissingCount,
            report.MismatchCount,
            report.DuplicateOrExtraCount);

        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    public StructureComparisonReport Report => _report;
    public string SummaryText { get; }
    public IReadOnlyList<ComparisonOutcomeFilterOption> OutcomeFilters { get; }
    public ObservableCollection<StructureComparisonEntryViewItem> FilteredEntries { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyFilter();
            }
        }
    }

    public ComparisonOutcomeFilterOption SelectedOutcomeFilter
    {
        get => _selectedOutcomeFilter;
        set
        {
            if (SetProperty(ref _selectedOutcomeFilter, value))
            {
                ApplyFilter();
            }
        }
    }

    public ICommand ExportCsvCommand { get; }
    public ICommand CloseCommand { get; }

    public event Action<bool>? RequestClose;

    private void ApplyFilter()
    {
        FilteredEntries.Clear();
        var term = SearchText.Trim();
        var targetOutcome = SelectedOutcomeFilter.Outcome;

        foreach (var item in _allEntries)
        {
            var e = item.Entry;
            if (targetOutcome.HasValue && e.Outcome != targetOutcome.Value)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(term) &&
                !e.SourceRelativePath.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !(e.DestinationRelativePath?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !e.SourceName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !(e.DestinationName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(e.SourceId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(e.DestId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !e.MimeType.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !(e.DetailMessage?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            FilteredEntries.Add(item);
        }
    }

    private async Task ExportCsvAsync()
    {
        var defaultName = string.Format(
            CultureInfo.InvariantCulture,
            "drivecopy-comparison-{0}.csv",
            DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var path = _dialogService.SelectSaveFile(UiStrings.ComparisonCsvSaveFilter, defaultName);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var filteredReport = _report with { Entries = FilteredEntries.Select(f => f.Entry).ToList() };
        await ComparisonCsvExporter.ExportAsync(path, filteredReport).ConfigureAwait(true);
        _dialogService.ShowInfo(UiStrings.Format(UiStrings.StatusComparisonCsvExported, path));
    }
}
