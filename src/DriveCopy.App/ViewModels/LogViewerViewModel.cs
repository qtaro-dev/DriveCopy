using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Security;
using DriveCopy.Core.Transfer;

namespace DriveCopy.App.ViewModels;

public sealed record LogStateFilterOption(TransferItemState? State, string Label)
{
    public override string ToString() => Label;
}

public sealed record LogEntryViewItem(
    DateTimeOffset TimestampUtc,
    string TimestampDisplay,
    string FileName,
    string SourcePath,
    string DestinationName,
    string SizeDisplay,
    string ChecksumMethod,
    TransferItemState State,
    string StateDisplay,
    int RetryCount,
    string Message,
    TransferLogEntry LogEntry,
    string DownloadDurationDisplay,
    string AvgDownloadSpeedDisplay,
    string UploadDurationDisplay,
    string AvgUploadSpeedDisplay,
    string VerifyDurationDisplay,
    string WaitDurationDisplay,
    string TotalDurationDisplay);

public sealed class LogViewerViewModel : ViewModelBase
{
    private readonly IDialogService _dialogService;
    private readonly SqliteJobRepository? _repository;
    private readonly string? _jobId;
    private readonly List<LogEntryViewItem> _inMemoryEntries;
    private readonly Dispatcher? _uiDispatcher;
    private readonly CrashLogService? _crashLogger;
    private long _refreshVersion;

    private string _searchText = string.Empty;
    private LogStateFilterOption _selectedStateFilter;

    public LogViewerViewModel(IDialogService dialogService, IEnumerable<TransferItemRecord> records)
        : this(dialogService, records, repository: null, jobId: null)
    {
    }

    public LogViewerViewModel(
        IDialogService dialogService,
        IEnumerable<TransferItemRecord> records,
        SqliteJobRepository? repository,
        string? jobId,
        CrashLogService? crashLogger = null,
        Dispatcher? uiDispatcher = null)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        ArgumentNullException.ThrowIfNull(records);
        _repository = repository;
        _jobId = jobId;
        _crashLogger = crashLogger;
        _uiDispatcher = UiDispatcherHelper.ResolveUiDispatcher(uiDispatcher);

        StateFilters =
        [
            new LogStateFilterOption(null, UiStrings.FilterAllStates),
            new LogStateFilterOption(TransferItemState.Verified, UiStrings.StateVerified),
            new LogStateFilterOption(TransferItemState.Failed, UiStrings.StateFailed),
            new LogStateFilterOption(TransferItemState.OnHold, UiStrings.StateOnHold),
            new LogStateFilterOption(TransferItemState.Pending, UiStrings.StatePending),
            new LogStateFilterOption(TransferItemState.Cancelled, UiStrings.StateCancelled)
        ];
        _selectedStateFilter = StateFilters[0];

        _inMemoryEntries = records.Select(r => ToViewItemFromRecord(jobId ?? string.Empty, r)).ToList();
        FilteredEntries = new ObservableCollection<LogEntryViewItem>(_inMemoryEntries);

        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    public IReadOnlyList<LogStateFilterOption> StateFilters { get; }
    public ObservableCollection<LogEntryViewItem> FilteredEntries { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _ = RefreshSafeAsync();
            }
        }
    }

    public LogStateFilterOption SelectedStateFilter
    {
        get => _selectedStateFilter;
        set
        {
            if (SetProperty(ref _selectedStateFilter, value))
            {
                _ = RefreshSafeAsync();
            }
        }
    }

    public ICommand ExportCsvCommand { get; }
    public ICommand CloseCommand { get; }

    public event Action<bool>? RequestClose;

    private async Task RefreshSafeAsync()
    {
        try
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _crashLogger?.WriteCrashLog("LogViewerViewModel.RefreshSafeAsync", ex, isTerminating: false);
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }
    }

    public async Task RefreshAsync()
    {
        var version = Interlocked.Increment(ref _refreshVersion);
        if (_repository is not null)
        {
            var dbLogs = await _repository.QueryLogsAsync(
                _jobId,
                SelectedStateFilter.State,
                SearchText).ConfigureAwait(false);

            if (version != Volatile.Read(ref _refreshVersion))
            {
                return;
            }

            var viewItems = dbLogs.Select(ToViewItemFromLog).ToList();
            if (viewItems.Count > 0 || !string.IsNullOrWhiteSpace(SearchText) || SelectedStateFilter.State.HasValue)
            {
                await UiDispatcherHelper.InvokeOnUiAsync(_uiDispatcher, () =>
                {
                    if (version != Volatile.Read(ref _refreshVersion))
                    {
                        return;
                    }

                    FilteredEntries.Clear();
                    foreach (var item in viewItems)
                    {
                        FilteredEntries.Add(item);
                    }
                }, _crashLogger, "LogViewerViewModel.RefreshAsync").ConfigureAwait(false);
                return;
            }
        }

        await UiDispatcherHelper.InvokeOnUiAsync(_uiDispatcher, () =>
        {
            if (version != Volatile.Read(ref _refreshVersion))
            {
                return;
            }

            ApplyInMemoryFilter();
        }, _crashLogger, "LogViewerViewModel.ApplyInMemoryFilter").ConfigureAwait(false);
    }

    private void ApplyInMemoryFilter()
    {
        FilteredEntries.Clear();
        var term = SearchText.Trim();
        var targetState = SelectedStateFilter.State;

        foreach (var entry in _inMemoryEntries)
        {
            if (targetState.HasValue && entry.State != targetState.Value)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(term) &&
                !entry.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !entry.SourcePath.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !entry.Message.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredEntries.Add(entry);
        }
    }

    private async Task ExportCsvAsync()
    {
        var path = _dialogService.SelectSaveFile(UiStrings.CsvSaveFilter, $"drivecopy-log-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await CsvLogExporter.ExportAsync(path, FilteredEntries.Select(e => e.LogEntry)).ConfigureAwait(true);
        _dialogService.ShowInfo(UiStrings.Format(UiStrings.StatusCsvExported, path));
    }

    private static LogEntryViewItem ToViewItemFromLog(TransferLogEntry log)
    {
        var stateLabel = GetStateLabel(log.OutcomeState);
        var sizeDisplay = log.SizeBytes.HasValue ? $"{log.SizeBytes.Value:N0}" : "-";

        return new LogEntryViewItem(
            log.TimestampUtc,
            log.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            log.FileName,
            log.SourcePath,
            log.DestPath ?? log.FileName,
            sizeDisplay,
            log.ChecksumAlgorithm ?? string.Empty,
            log.OutcomeState,
            stateLabel,
            log.RetryCount,
            log.Message ?? string.Empty,
            log,
            ByteSizeFormatter.FormatDurationMs(log.DownloadDurationMs),
            FormatSpeedOrDash(log.AvgDownloadBps),
            ByteSizeFormatter.FormatDurationMs(log.UploadDurationMs),
            FormatSpeedOrDash(log.AvgUploadBps),
            ByteSizeFormatter.FormatDurationMs(log.VerifyDurationMs),
            ByteSizeFormatter.FormatDurationMs(log.WaitDurationMs),
            ByteSizeFormatter.FormatDurationMs(log.TotalDurationMs));
    }

    private static LogEntryViewItem ToViewItemFromRecord(string jobId, TransferItemRecord rec)
    {
        var stateLabel = GetStateLabel(rec.State);
        var message = rec.ErrorMessage ?? rec.HoldReason ?? string.Empty;
        var algo = rec.AlgorithmUsed?.ToString() ?? string.Empty;
        var sizeDisplay = rec.Item.Metadata.Size.HasValue ? $"{rec.Item.Metadata.Size.Value:N0}" : "-";
        var destName = rec.DestinationName ?? rec.Item.Metadata.Name;

        var entry = new TransferLogEntry(
            LogId: 0,
            JobId: jobId,
            TimestampUtc: rec.UpdatedAtUtc,
            SourceId: rec.Item.Metadata.Id,
            SourcePath: rec.Item.RelativePath,
            DestId: rec.DestinationId,
            DestPath: destName,
            FileName: rec.Item.Metadata.Name,
            SizeBytes: rec.Item.Metadata.Size,
            ChecksumAlgorithm: algo,
            ChecksumValue: rec.RemoteChecksum ?? rec.LocalSha256,
            DownloadStatus: stateLabel,
            UploadStatus: stateLabel,
            VerifyStatus: stateLabel,
            RetryCount: rec.RetryCount,
            OutcomeState: rec.State,
            Message: message);

        return new LogEntryViewItem(
            rec.UpdatedAtUtc,
            rec.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            rec.Item.Metadata.Name,
            rec.Item.RelativePath,
            destName,
            sizeDisplay,
            algo,
            rec.State,
            stateLabel,
            rec.RetryCount,
            message,
            entry,
            "-",
            "-",
            "-",
            "-",
            "-",
            "-",
            "-");
    }

    private static string FormatSpeedOrDash(double? bps) =>
        bps.HasValue
            ? UiStrings.Format(UiStrings.SpeedFormat, ByteSizeFormatter.FormatDecimal((long)bps.Value))
            : "-";

    private static string GetStateLabel(TransferItemState state) => state switch
    {
        TransferItemState.Pending => UiStrings.StatePending,
        TransferItemState.InProgress => UiStrings.StateInProgress,
        TransferItemState.Verified => UiStrings.StateVerified,
        TransferItemState.Failed => UiStrings.StateFailed,
        TransferItemState.OnHold => UiStrings.StateOnHold,
        TransferItemState.Cancelled => UiStrings.StateCancelled,
        _ => state.ToString()
    };
}
