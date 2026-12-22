using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.Core.Security;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;

namespace DriveCopy.App.ViewModels;

public enum AccountComparisonVerdictKind
{
    Scanning = 0,
    SafeToDelete = 1,
    WarningGoogleNativeOnly = 2,
    DangerMissingOrMismatch = 3,
    Cancelled = 4,
    Error = 5
}

public enum AccountComparisonFilterKind
{
    All = 0,
    IssuesOnly = 1,
    Missing = 2,
    Mismatch = 3,
    Matched = 4,
    GoogleNative = 5,
    ExcludedSystem = 6,
    ExcludedExtension = 7,
    ExtraOnDest = 8
}

public sealed record AccountComparisonFilterOption(AccountComparisonFilterKind Kind, string Label)
{
    public override string ToString() => Label;
}

public sealed record AccountDriveComparisonEntryViewItem(
    AccountDriveComparisonEntry Entry,
    string SourceSizeDisplay,
    string DestSizeDisplay,
    string DestPathDisplay,
    string ReasonDisplay);

public sealed class AccountDriveComparisonViewModel : ViewModelBase
{
    private readonly IDialogService _dialogService;
    private readonly Dispatcher? _uiDispatcher;
    private readonly Func<IProgress<AccountComparisonProgress>, CancellationToken, Task<AccountDriveComparisonSession>>? _scanRunner;
    private readonly Func<bool, IProgress<AccountComparisonProgress>, CancellationToken, Task<AccountDriveComparisonSession>>? _scanRunnerWithShaOption;
    private readonly int _maxScanParallelism;
    private readonly Lock _scanSync = new();

    private AccountDriveComparisonSession? _session;
    private AccountDriveComparisonReport? _report;
    private List<AccountDriveComparisonEntryViewItem> _allEntries = [];
    private CancellationTokenSource? _scanCts;
    private CoalescingUiProgress<AccountComparisonProgress>? _activeProgress;
    private bool _isClosed;

    private AccountComparisonVerdictKind _verdictKind = AccountComparisonVerdictKind.Scanning;
    private string _verdictTitleText = UiStrings.AccountCompareVerdictScanningTitle;
    private string _verdictDetailText = UiStrings.AccountCompareVerdictScanningDetail;
    private string _comparedPathsText = string.Empty;
    private string _summaryMetricsText = string.Empty;
    private string _progressText = string.Empty;
    private bool _isScanning;
    private bool _excludeSystemFiles = true;
    private bool _mediaFilesOnly;
    private bool _verifySha256 = true;
    private bool _sessionHasSha256Computed = true;
    private string _searchText = string.Empty;
    private AccountComparisonFilterOption _selectedOutcomeFilter;

    public AccountDriveComparisonViewModel(
        IDialogService dialogService,
        AccountDriveComparisonReport report,
        Dispatcher? uiDispatcher = null)
        : this(dialogService, uiDispatcher, options: report.Options)
    {
        ArgumentNullException.ThrowIfNull(report);
        ApplyReport(report, autoSelectIssueFilter: true);
    }

    public AccountDriveComparisonViewModel(
        IDialogService dialogService,
        AccountDriveComparisonSession session,
        AccountDriveComparisonOptions? initialOptions = null,
        Dispatcher? uiDispatcher = null)
        : this(dialogService, uiDispatcher, initialOptions)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        var report = _session.Evaluate(new AccountDriveComparisonOptions(_excludeSystemFiles, _mediaFilesOnly, _maxScanParallelism, _verifySha256));
        ApplyReport(report, autoSelectIssueFilter: true);
    }

    public AccountDriveComparisonViewModel(
        IDialogService dialogService,
        Func<IProgress<AccountComparisonProgress>, CancellationToken, Task<AccountDriveComparisonSession>> scanRunner,
        AccountDriveComparisonOptions? initialOptions = null,
        string? initialPathsText = null,
        Dispatcher? uiDispatcher = null)
        : this(dialogService, uiDispatcher, initialOptions)
    {
        _scanRunner = scanRunner ?? throw new ArgumentNullException(nameof(scanRunner));
        _comparedPathsText = initialPathsText ?? string.Empty;
    }

    public AccountDriveComparisonViewModel(
        IDialogService dialogService,
        Func<bool, IProgress<AccountComparisonProgress>, CancellationToken, Task<AccountDriveComparisonSession>> scanRunnerWithShaOption,
        AccountDriveComparisonOptions? initialOptions = null,
        string? initialPathsText = null,
        Dispatcher? uiDispatcher = null)
        : this(dialogService, uiDispatcher, initialOptions)
    {
        _scanRunnerWithShaOption = scanRunnerWithShaOption ?? throw new ArgumentNullException(nameof(scanRunnerWithShaOption));
        _comparedPathsText = initialPathsText ?? string.Empty;
    }

    private AccountDriveComparisonViewModel(
        IDialogService dialogService,
        Dispatcher? uiDispatcher,
        AccountDriveComparisonOptions? options)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _uiDispatcher = UiDispatcherHelper.ResolveUiDispatcher(uiDispatcher);

        var opts = options ?? new AccountDriveComparisonOptions();
        _excludeSystemFiles = opts.ExcludeSystemFiles;
        _mediaFilesOnly = opts.MediaFilesOnly;
        _verifySha256 = opts.VerifySha256;
        _sessionHasSha256Computed = opts.VerifySha256;
        _maxScanParallelism = Math.Max(1, opts.MaxScanParallelism);

        OutcomeFilters =
        [
            new AccountComparisonFilterOption(AccountComparisonFilterKind.All, UiStrings.AccountCompareFilterAll),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.IssuesOnly, UiStrings.AccountCompareFilterIssuesOnly),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.Missing, UiStrings.AccountCompareFilterMissing),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.Mismatch, UiStrings.AccountCompareFilterMismatch),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.Matched, UiStrings.AccountCompareFilterMatched),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.GoogleNative, UiStrings.AccountCompareFilterGoogleNative),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.ExcludedSystem, UiStrings.AccountCompareFilterExcludedSystem),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.ExcludedExtension, UiStrings.AccountCompareFilterExcludedExtension),
            new AccountComparisonFilterOption(AccountComparisonFilterKind.ExtraOnDest, UiStrings.AccountCompareFilterExtraOnDest)
        ];
        _selectedOutcomeFilter = OutcomeFilters[0];

        RescanCommand = new AsyncRelayCommand(StartScanAsync, () => !_isClosed && !IsScanning && (_scanRunnerWithShaOption is not null || _scanRunner is not null));
        CancelScanCommand = new RelayCommand(CancelScan, () => IsScanning);
        ExportCsvCommand = new AsyncRelayCommand(() => ExportCsvCoreAsync(issuesOnly: false), () => !IsScanning && _report is not null);
        ExportIssuesCsvCommand = new AsyncRelayCommand(() => ExportCsvCoreAsync(issuesOnly: true), () => !IsScanning && _report is not null && HasIssues);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    public AccountDriveComparisonSession? Session => _session;
    public AccountDriveComparisonReport? Report => _report;
    public IReadOnlyList<AccountComparisonFilterOption> OutcomeFilters { get; }
    public ObservableCollection<AccountDriveComparisonEntryViewItem> FilteredEntries { get; } = [];

    public AccountComparisonVerdictKind VerdictKind
    {
        get => _verdictKind;
        private set => SetProperty(ref _verdictKind, value);
    }

    public string VerdictTitleText
    {
        get => _verdictTitleText;
        private set => SetProperty(ref _verdictTitleText, value);
    }

    public string VerdictDetailText
    {
        get => _verdictDetailText;
        private set => SetProperty(ref _verdictDetailText, value);
    }

    public string ComparedPathsText
    {
        get => _comparedPathsText;
        private set => SetProperty(ref _comparedPathsText, value);
    }

    public string SummaryMetricsText
    {
        get => _summaryMetricsText;
        private set => SetProperty(ref _summaryMetricsText, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(IsNotScanning));
                RaiseCommandStates();
            }
        }
    }

    public bool IsNotScanning => !IsScanning;

    public bool HasIssues =>
        _report is not null && (_report.MissingCount + _report.MismatchCount + _report.ScanErrorCount) > 0;

    public bool ExcludeSystemFiles
    {
        get => _excludeSystemFiles;
        set
        {
            if (SetProperty(ref _excludeSystemFiles, value))
            {
                ReEvaluateSessionInMemory();
            }
        }
    }

    public bool MediaFilesOnly
    {
        get => _mediaFilesOnly;
        set
        {
            if (SetProperty(ref _mediaFilesOnly, value))
            {
                ReEvaluateSessionInMemory();
            }
        }
    }

    public bool VerifySha256
    {
        get => _verifySha256;
        set
        {
            if (SetProperty(ref _verifySha256, value))
            {
                if (value &&
                    !_sessionHasSha256Computed &&
                    (_scanRunnerWithShaOption is not null || _scanRunner is not null) &&
                    !IsScanning &&
                    !_isClosed)
                {
                    _ = StartScanAsync();
                }
                else
                {
                    ReEvaluateSessionInMemory();
                }
            }
        }
    }

    public AccountComparisonFilterOption SelectedOutcomeFilter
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

    public ICommand RescanCommand { get; }
    public ICommand CancelScanCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand ExportIssuesCsvCommand { get; }
    public ICommand CloseCommand { get; }

    public event Action<bool>? RequestClose;

    public async Task InitializeAsync()
    {
        if (_report is not null || _session is not null || (_scanRunnerWithShaOption is null && _scanRunner is null) || _isClosed)
        {
            return;
        }

        await StartScanAsync().ConfigureAwait(false);
    }

    public async Task StartScanAsync()
    {
        if ((_scanRunnerWithShaOption is null && _scanRunner is null) || _isClosed)
        {
            return;
        }

        var computeSha256 = _verifySha256;

        CancellationTokenSource cts;
        CoalescingUiProgress<AccountComparisonProgress> progress;
        lock (_scanSync)
        {
            if (_isClosed)
            {
                return;
            }

            _scanCts?.Cancel();
            _scanCts?.Dispose();
            cts = new CancellationTokenSource();
            _scanCts = cts;

            _activeProgress?.CancelPending();
            progress = new CoalescingUiProgress<AccountComparisonProgress>(
                _uiDispatcher,
                (p, _) =>
                {
                    if (_isClosed || cts.IsCancellationRequested)
                    {
                        return;
                    }

                    ProgressText = UiStrings.Format(
                        UiStrings.AccountCompareProgressFormat,
                        p.Phase,
                        p.SourceFoldersScanned,
                        p.SourceItemsDiscovered,
                        p.DestFoldersScanned,
                        p.DestItemsDiscovered,
                        p.CurrentFolderPath);
                });
            _activeProgress = progress;
        }

        await RunOnUiAsync(() =>
        {
            if (_isClosed)
            {
                return;
            }

            IsScanning = true;
            VerdictKind = AccountComparisonVerdictKind.Scanning;
            VerdictTitleText = UiStrings.AccountCompareVerdictScanningTitle;
            VerdictDetailText = UiStrings.AccountCompareVerdictScanningDetail;
            ProgressText = string.Empty;
            SummaryMetricsText = string.Empty;
            FilteredEntries.Clear();
        }).ConfigureAwait(false);

        try
        {
            var session = await Task.Run(
                () => _scanRunnerWithShaOption is not null
                    ? _scanRunnerWithShaOption(computeSha256, progress, cts.Token)
                    : _scanRunner!(progress, cts.Token),
                cts.Token).ConfigureAwait(false);
            progress.CancelPending();

            if (_isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            await RunOnUiAsync(() =>
            {
                if (_isClosed || cts.IsCancellationRequested)
                {
                    return;
                }

                _session = session;
                _sessionHasSha256Computed = computeSha256;
                var evaluated = session.Evaluate(new AccountDriveComparisonOptions(_excludeSystemFiles, _mediaFilesOnly, _maxScanParallelism, _verifySha256));
                ApplyReport(evaluated, autoSelectIssueFilter: true);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_isClosed || cts.IsCancellationRequested)
        {
            progress.CancelPending();
            if (!_isClosed)
            {
                await RunOnUiAsync(() =>
                {
                    if (_isClosed)
                    {
                        return;
                    }

                    VerdictKind = AccountComparisonVerdictKind.Cancelled;
                    VerdictTitleText = UiStrings.AccountCompareVerdictCancelledTitle;
                    VerdictDetailText = UiStrings.AccountCompareVerdictCancelledDetail;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            progress.CancelPending();
            var safe = SecretRedactor.RedactException(ex);
            await RunOnUiAsync(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                VerdictKind = AccountComparisonVerdictKind.Error;
                VerdictTitleText = UiStrings.AccountCompareVerdictErrorTitle;
                VerdictDetailText = safe;
            }).ConfigureAwait(false);
        }
        finally
        {
            progress.CancelPending();
            await RunOnUiAsync(() =>
            {
                if (!_isClosed)
                {
                    IsScanning = false;
                    ProgressText = string.Empty;
                    RaiseCommandStates();
                }
            }).ConfigureAwait(false);
        }
    }

    public void NotifyDialogClosed()
    {
        CancellationTokenSource? ctsToDispose;
        lock (_scanSync)
        {
            if (_isClosed)
            {
                return;
            }

            _isClosed = true;
            _activeProgress?.CancelPending();
            _activeProgress = null;
            ctsToDispose = _scanCts;
            _scanCts = null;
        }

        if (ctsToDispose is not null)
        {
            try
            {
                ctsToDispose.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            ctsToDispose.Dispose();
        }
    }

    private void CancelScan()
    {
        lock (_scanSync)
        {
            try
            {
                _scanCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void ReEvaluateSessionInMemory()
    {
        if (_session is null || IsScanning || _isClosed)
        {
            return;
        }

        var nextReport = _session.Evaluate(new AccountDriveComparisonOptions(_excludeSystemFiles, _mediaFilesOnly, _maxScanParallelism, _verifySha256));
        ApplyReport(nextReport, autoSelectIssueFilter: false);
    }

    private void ApplyReport(AccountDriveComparisonReport report, bool autoSelectIssueFilter)
    {
        _report = report;

        var suffix = report.WasDestSubfolderAutoAligned ? UiStrings.AccountComparePathsAutoAlignedSuffix : string.Empty;
        ComparedPathsText = UiStrings.Format(
            UiStrings.AccountComparePathsFormat,
            report.SourceRootPath,
            report.EffectiveDestRootPath + suffix);

        SummaryMetricsText = UiStrings.Format(
            UiStrings.AccountCompareSummaryFormat,
            report.SourceFileCount,
            ByteSizeFormatter.FormatDecimal(report.SourceTotalBytes),
            report.DestFileCount,
            ByteSizeFormatter.FormatDecimal(report.DestTotalBytes),
            report.MatchedCount,
            report.DistinctNameMatchedCount,
            report.GoogleNativeMatchedCount,
            report.MissingCount,
            report.MismatchCount,
            report.GoogleNativeSourceOnlyCount,
            report.ExtraOnDestCount,
            report.ExcludedSystemFileTotalCount,
            report.ExcludedByFilterSourceCount + report.ExcludedByFilterDestCount,
            report.ScanErrorCount);

        if (!report.IsBinaryComplete)
        {
            VerdictKind = AccountComparisonVerdictKind.DangerMissingOrMismatch;
            VerdictTitleText = UiStrings.AccountCompareVerdictDangerTitle;
            VerdictDetailText = UiStrings.Format(
                UiStrings.AccountCompareVerdictDangerDetail,
                report.MissingCount,
                report.MismatchCount,
                report.ScanErrorCount);
        }
        else if (report.GoogleNativeSourceOnlyCount > 0)
        {
            VerdictKind = AccountComparisonVerdictKind.WarningGoogleNativeOnly;
            VerdictTitleText = UiStrings.AccountCompareVerdictGoogleNativeWarningTitle;
            VerdictDetailText = UiStrings.Format(
                UiStrings.AccountCompareVerdictGoogleNativeWarningDetail,
                report.GoogleNativeSourceOnlyCount);
        }
        else
        {
            VerdictKind = AccountComparisonVerdictKind.SafeToDelete;
            VerdictTitleText = UiStrings.AccountCompareVerdictSafeTitle;
            VerdictDetailText = UiStrings.AccountCompareVerdictSafeDetail;
        }

        _allEntries = report.Entries
            .Select(e => new AccountDriveComparisonEntryViewItem(
                Entry: e,
                SourceSizeDisplay: e.SourceSizeBytes.HasValue ? ByteSizeFormatter.FormatDecimal(e.SourceSizeBytes.Value) : "-",
                DestSizeDisplay: e.DestSizeBytes.HasValue ? ByteSizeFormatter.FormatDecimal(e.DestSizeBytes.Value) : "-",
                DestPathDisplay: string.IsNullOrWhiteSpace(e.DestinationRelativePath) ? "-" : e.DestinationRelativePath,
                ReasonDisplay: e.Reason ?? string.Empty))
            .ToList();

        if (autoSelectIssueFilter)
        {
            var desiredKind = HasIssues ? AccountComparisonFilterKind.IssuesOnly : AccountComparisonFilterKind.All;
            _selectedOutcomeFilter = OutcomeFilters.First(o => o.Kind == desiredKind);
            OnPropertyChanged(nameof(SelectedOutcomeFilter));
        }

        ApplyFilter();
        OnPropertyChanged(nameof(HasIssues));
        RaiseCommandStates();
    }

    private void ApplyFilter()
    {
        if (_isClosed)
        {
            return;
        }

        FilteredEntries.Clear();
        var term = SearchText.Trim();
        var filterKind = SelectedOutcomeFilter.Kind;

        foreach (var item in _allEntries)
        {
            var e = item.Entry;
            if (!MatchesFilterKind(e.Outcome, filterKind))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(term) &&
                !e.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !e.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !(e.DestinationRelativePath?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(e.SourceId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(e.DestId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !e.MimeType.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !(e.Reason?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            FilteredEntries.Add(item);
        }
    }

    private static bool MatchesFilterKind(AccountComparisonOutcome outcome, AccountComparisonFilterKind kind) => kind switch
    {
        AccountComparisonFilterKind.All => true,
        AccountComparisonFilterKind.IssuesOnly => IsIssueOutcome(outcome),
        AccountComparisonFilterKind.Missing => outcome == AccountComparisonOutcome.MissingOnDestination,
        AccountComparisonFilterKind.Mismatch => outcome == AccountComparisonOutcome.SizeOrChecksumMismatch,
        AccountComparisonFilterKind.Matched => outcome is AccountComparisonOutcome.Matched or AccountComparisonOutcome.MatchedByDistinctName,
        AccountComparisonFilterKind.GoogleNative => outcome is AccountComparisonOutcome.GoogleNativeNameMatched or AccountComparisonOutcome.GoogleNativeOnlyOnSource,
        AccountComparisonFilterKind.ExcludedSystem => outcome == AccountComparisonOutcome.ExcludedSystemFile,
        AccountComparisonFilterKind.ExcludedExtension => outcome == AccountComparisonOutcome.ExcludedByExtensionFilter,
        AccountComparisonFilterKind.ExtraOnDest => outcome == AccountComparisonOutcome.ExtraOnDestination,
        _ => true
    };

    private static bool IsIssueOutcome(AccountComparisonOutcome outcome) =>
        outcome is AccountComparisonOutcome.MissingOnDestination or AccountComparisonOutcome.SizeOrChecksumMismatch or AccountComparisonOutcome.ScanError;

    private async Task ExportCsvCoreAsync(bool issuesOnly)
    {
        if (_report is null)
        {
            return;
        }

        var prefix = issuesOnly ? "drivecopy-comparison-issues" : "drivecopy-comparison";
        var defaultName = string.Format(
            CultureInfo.InvariantCulture,
            "{0}-{1}.csv",
            prefix,
            DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var path = _dialogService.SelectSaveFile(UiStrings.ComparisonCsvSaveFilter, defaultName);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var exportReport = issuesOnly
            ? _report with { Entries = _report.Entries.Where(e => IsIssueOutcome(e.Outcome)).ToList() }
            : _report;

        await AccountDriveComparisonCsvExporter.ExportAsync(path, exportReport).ConfigureAwait(true);
        _dialogService.ShowInfo(UiStrings.Format(UiStrings.AccountCompareStatusCsvExported, path));
    }

    private Task RunOnUiAsync(Action action) =>
        UiDispatcherHelper.InvokeOnUiAsync(_uiDispatcher, action);

    private void RaiseCommandStates()
    {
        ((AsyncRelayCommand)RescanCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CancelScanCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ExportCsvCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ExportIssuesCsvCommand).RaiseCanExecuteChanged();
    }
}
