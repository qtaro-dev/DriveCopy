using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows.Input;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;

namespace DriveCopy.App.ViewModels;

public enum ScanStatusKind
{
    NotScanned = 0,
    Scanning = 1,
    Completed = 2,
    RescanRequired = 3,
    Failed = 4
}

public enum ProcessStateVisualKind
{
    Normal = 0,
    Active = 1,
    Success = 2,
    Warning = 3,
    Error = 4
}

public sealed record EnumOption<T>(T Value, string DisplayName) where T : struct, Enum
{
    public override string ToString() => DisplayName;
}

public sealed class ActiveTransferViewItem : ViewModelBase
{
    private string _stageDisplay = string.Empty;
    private string _progressDisplay = string.Empty;
    private string _speedDisplay = string.Empty;

    public required string SourceId { get; init; }
    public required string FileName { get; init; }
    public required string RelativePath { get; init; }

    public string StageDisplay
    {
        get => _stageDisplay;
        set => SetProperty(ref _stageDisplay, value);
    }

    public string ProgressDisplay
    {
        get => _progressDisplay;
        set => SetProperty(ref _progressDisplay, value);
    }

    public string SpeedDisplay
    {
        get => _speedDisplay;
        set => SetProperty(ref _speedDisplay, value);
    }
}

public sealed class MainViewModel : ViewModelBase
{
    private readonly ISecretStore _secretStore;
    private readonly GoogleOAuthService _oauthService;
    private readonly IDialogService _dialogService;
    private readonly IDiskSpaceProvider _diskSpaceProvider;
    private readonly SqliteJobRepository _repository;
    private readonly DriveEndpoints _driveEndpoints;
    private readonly HttpClient _driveHttpClient;
    private readonly DriveFolderResolver _folderResolver = new();
    private readonly DriveTreeScanner _treeScanner;
    private readonly IThemeService _themeService;
    private readonly IAppInfoProvider _appInfoProvider;
    private readonly IAppSettingsService _settingsService;
    private readonly IGoogleDriveDesktopDetector _desktopDetector;
    private readonly CrashLogService? _crashLogger;
    private readonly Dispatcher? _uiDispatcher;
    private readonly bool _allowAutoDiscoverClientJson;

    private OAuthClientConfig? _clientConfig;
    private DriveAboutInfo? _sourceAbout;
    private DriveAboutInfo? _destAbout;
    private MountedGoogleDriveInfo? _selectedSourceMount;
    private MountedGoogleDriveInfo? _selectedDestMount;
    private bool _isDesktopDriveInstalled;
    private int _detectedMountCount;
    private string _desktopConnectionStatusText = string.Empty;
    private bool _suppressMountSideEffects;
    private ResolvedFolderInfo? _resolvedSourceFolder;
    private ResolvedFolderInfo? _resolvedDestFolder;
    private ScanSummary? _lastScanSummary;
    private TransferExecutionResult? _lastTransferResult;
    private PersistedJobRecord? _latestPersistedJob;
    private string? _historicalJobId;
    private string? _activeRunJobId;
    private long _operationGeneration;
    private long _lastAppliedProgressSequence;
    private TransferEngine? _activeEngine;
    private CancellationTokenSource? _scanCts;
    private HistoricalTransferStats? _cachedHistoricalStats;
    private DurationEstimateResult _lastPreTransferEstimate = new(false, null, false);
    private int _consecutiveLongTransferHits;
    private bool _isLongTransferWarningLatched;
    private bool _suppressSettingsSave;
    private TransferBackendMode _backendMode;

    private string _sourceFolderInput = string.Empty;
    private string _destFolderInput = string.Empty;
    private string _tempFolderPath;
    private string _maxQuotaGbText = "20";
    private string _downloadParallelismText = TransferOptions.DefaultStageParallelism.ToString(CultureInfo.InvariantCulture);
    private string _uploadParallelismText = TransferOptions.DefaultStageParallelism.ToString(CultureInfo.InvariantCulture);
    private string _verifyParallelismText = TransferOptions.DefaultStageParallelism.ToString(CultureInfo.InvariantCulture);
    private EnumOption<OversizeFilePolicy> _selectedOversizePolicy;
    private EnumOption<DestinationConflictPolicy> _selectedConflictPolicy;

    private string _diskFreeText = UiStrings.ValueUnmeasured;
    private string _tempUsedText = UiStrings.ValueUnmeasured;
    private string _tempReservedText = UiStrings.ValueUnmeasured;
    private string _tempRemainingText = UiStrings.ValueUnmeasured;

    private string _statusMessage = UiStrings.StatusReady;
    private string _currentProcessStateText = UiStrings.ProcessStateWaitingScan;
    private ProcessStateVisualKind _processStateKind = ProcessStateVisualKind.Normal;
    private string _statusDetailText = string.Empty;
    private bool _isLongTransferWarningVisible;
    private string _estimatedDurationHintText = string.Empty;
    private string _currentFileName = UiStrings.ValueUnprocessed;
    private string _currentRelativePath = UiStrings.ValueUnprocessed;
    private ScanStatusKind _scanStatusKind = ScanStatusKind.NotScanned;
    private string _scanStatusText = UiStrings.ScanStatusNotScanned;
    private string _scanTargetFolderName = UiStrings.ScanNotAvailable;
    private string _scanFolderCountText = UiStrings.ScanNotAvailable;
    private string _scanBinaryFileCountText = UiStrings.ScanNotAvailable;
    private string _scanTotalItemCountText = UiStrings.ScanNotAvailable;
    private string _scanTotalBytesText = UiStrings.ScanNotAvailable;
    private string _scanHoldCountText = UiStrings.ScanNotAvailable;
    private bool _hasSpecialScanBreakdown;
    private string _specialScanBreakdownText = string.Empty;
    private double _downloadProgressPercent;
    private double _uploadProgressPercent;
    private double _verifyProgressPercent;
    private double _overallProgressPercent;
    private string _processedCountText = UiStrings.Format(UiStrings.CountPairFormat, 0, 0);
    private string _verifiedCountText = "0";
    private string _failedCountText = "0";
    private string _onHoldCountText = "0";
    private string _speedText = UiStrings.ValueUnmeasured;
    private string _downloadSpeedText = UiStrings.ValueUnmeasured;
    private string _uploadSpeedText = UiStrings.ValueUnmeasured;
    private string _verifySpeedText = UiStrings.ValueUnmeasured;
    private string _effectiveSpeedText = UiStrings.ValueUnmeasured;
    private string _elapsedText = ByteSizeFormatter.FormatDuration(TimeSpan.Zero);
    private string _etaText = UiStrings.ValueUnmeasured;
    private double _byteProgressPercent;
    private string _byteProgressText = UiStrings.Format(UiStrings.ByteProgressFormat, ByteSizeFormatter.FormatDecimal(0), ByteSizeFormatter.FormatDecimal(0), 0.0);
    private string _itemProgressText = UiStrings.Format(UiStrings.ItemProgressFormat, 0, 0, 0.0);
    private string _activeWaitingText = UiStrings.Format(UiStrings.ActiveWaitingFormat, 0, 0);
    private string _downloadStageActivityText = string.Empty;
    private string _uploadStageActivityText = string.Empty;
    private string _verifyStageActivityText = string.Empty;
    private bool _isApiThrottlingVisible;
    private string _apiThrottlingStatusText = string.Empty;
    private bool _isBusy;
    private bool _isPaused;
    private bool _isScanning;

    public MainViewModel()
        : this(themeService: null, appInfoProvider: null)
    {
    }

    public MainViewModel(
        IThemeService? themeService,
        IAppInfoProvider? appInfoProvider = null,
        ISecretStore? secretStore = null,
        SqliteJobRepository? repository = null,
        CrashLogService? crashLogger = null,
        string? defaultTempFolderPath = null,
        IAppSettingsService? settingsService = null,
        TransferBackendMode? backendModeOverride = null,
        IGoogleDriveDesktopDetector? desktopDetector = null)
        : this(
            secretStore ?? new DpapiSecretStore(),
            new WpfDialogService(),
            new WindowsDiskSpaceProvider(),
            DriveEndpoints.GoogleDefaults,
            themeService,
            appInfoProvider,
            repository,
            crashLogger,
            defaultTempFolderPath,
            settingsService ?? new AppSettingsService(),
            backendModeOverride,
            desktopDetector ?? new GoogleDriveDesktopDetector(),
            allowAutoDiscoverClientJson: secretStore is null)
    {
    }

    private MainViewModel(
        ISecretStore secretStore,
        IDialogService dialogService,
        IDiskSpaceProvider diskSpaceProvider,
        DriveEndpoints driveEndpoints,
        IThemeService? themeService,
        IAppInfoProvider? appInfoProvider,
        SqliteJobRepository? repository,
        CrashLogService? crashLogger,
        string? defaultTempFolderPath,
        IAppSettingsService? settingsService,
        TransferBackendMode? backendModeOverride,
        IGoogleDriveDesktopDetector desktopDetector,
        bool allowAutoDiscoverClientJson)
        : this(
            secretStore,
            new GoogleOAuthService(secretStore),
            dialogService,
            diskSpaceProvider,
            driveEndpoints,
            GoogleDriveApiClient.CreateDefaultHttpClient(),
            repository ?? new SqliteJobRepository(),
            themeService,
            appInfoProvider,
            crashLogger,
            uiDispatcher: null,
            defaultTempFolderPath: defaultTempFolderPath,
            settingsService: settingsService,
            backendMode: ResolveStartupBackendMode(
                settingsService ?? new AppSettingsService(),
                desktopDetector,
                backendModeOverride),
            desktopDetector: desktopDetector,
            allowAutoDiscoverClientJson: allowAutoDiscoverClientJson)
    {
    }

    internal MainViewModel(
        ISecretStore secretStore,
        GoogleOAuthService oauthService,
        IDialogService dialogService,
        IDiskSpaceProvider diskSpaceProvider,
        DriveEndpoints? driveEndpoints = null,
        HttpClient? driveHttpClient = null,
        SqliteJobRepository? repository = null,
        IThemeService? themeService = null,
        IAppInfoProvider? appInfoProvider = null,
        CrashLogService? crashLogger = null,
        Dispatcher? uiDispatcher = null,
        string? defaultTempFolderPath = null,
        IAppSettingsService? settingsService = null,
        TransferBackendMode backendMode = TransferBackendMode.GoogleDriveOAuth,
        IGoogleDriveDesktopDetector? desktopDetector = null,
        bool allowAutoDiscoverClientJson = false)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _oauthService = oauthService ?? throw new ArgumentNullException(nameof(oauthService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _diskSpaceProvider = diskSpaceProvider ?? throw new ArgumentNullException(nameof(diskSpaceProvider));
        _driveEndpoints = driveEndpoints ?? DriveEndpoints.GoogleDefaults;
        _driveHttpClient = driveHttpClient ?? GoogleDriveApiClient.CreateDefaultHttpClient();
        _repository = repository ?? new SqliteJobRepository();
        _treeScanner = new DriveTreeScanner(_folderResolver);
        _settingsService = settingsService ?? new InMemoryAppSettingsService();
        _desktopDetector = desktopDetector ?? new GoogleDriveDesktopDetector();
        _themeService = themeService ?? new ThemeService(_settingsService, new WindowsSystemThemeDetector());
        _appInfoProvider = appInfoProvider ?? new AppInfoProvider();
        _crashLogger = crashLogger;
        _uiDispatcher = UiDispatcherHelper.ResolveUiDispatcher(uiDispatcher);
        _allowAutoDiscoverClientJson = allowAutoDiscoverClientJson;
        _themeService.ThemeChanged += (_, _) =>
            UiDispatcherHelper.InvokeOnUi(_uiDispatcher, RaiseThemeProperties, _crashLogger, "MainViewModel.ThemeChanged");

        var initialSettings = _settingsService.Load();
        _backendMode = backendMode;
        _downloadParallelismText = initialSettings.DownloadParallelism.ToString(CultureInfo.InvariantCulture);
        _uploadParallelismText = initialSettings.UploadParallelism.ToString(CultureInfo.InvariantCulture);
        _verifyParallelismText = initialSettings.VerifyParallelism.ToString(CultureInfo.InvariantCulture);
        ResetStageActivityLabels(
            initialSettings.DownloadParallelism,
            initialSettings.UploadParallelism,
            initialSettings.VerifyParallelism);

        if (!string.IsNullOrWhiteSpace(defaultTempFolderPath))
        {
            _tempFolderPath = defaultTempFolderPath;
        }
        else if (!string.IsNullOrWhiteSpace(initialSettings.LastTempFolderPath))
        {
            _tempFolderPath = initialSettings.LastTempFolderPath;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _tempFolderPath = Path.Combine(localAppData, "DriveCopy", "temp");
        }

        OversizePolicyOptions =
        [
            new EnumOption<OversizeFilePolicy>(OversizeFilePolicy.Hold, UiStrings.PolicyOversizeHold),
            new EnumOption<OversizeFilePolicy>(OversizeFilePolicy.ChunkedStream, UiStrings.PolicyOversizeChunkedStream)
        ];
        _selectedOversizePolicy = OversizePolicyOptions[0];

        ConflictPolicyOptions =
        [
            new EnumOption<DestinationConflictPolicy>(DestinationConflictPolicy.CreateDistinctName, UiStrings.PolicyConflictDistinctName),
            new EnumOption<DestinationConflictPolicy>(DestinationConflictPolicy.Hold, UiStrings.PolicyConflictHold)
        ];
        _selectedConflictPolicy = ConflictPolicyOptions[0];

        ConfigureOAuthCommand = new AsyncRelayCommand(ConfigureOAuthAsync, () => !IsBusy);
        AuthenticateSourceCommand = new AsyncRelayCommand(() => AuthenticateAccountAsync(AccountRole.Source, false), () => !IsBusy);
        ReauthSourceCommand = new AsyncRelayCommand(() => AuthenticateAccountAsync(AccountRole.Source, true), () => !IsBusy && IsSourceAuthenticated);
        DisconnectSourceCommand = new AsyncRelayCommand(() => DisconnectAccountAsync(AccountRole.Source), () => !IsBusy && IsSourceAuthenticated);

        AuthenticateDestCommand = new AsyncRelayCommand(() => AuthenticateAccountAsync(AccountRole.Destination, false), () => !IsBusy);
        ReauthDestCommand = new AsyncRelayCommand(() => AuthenticateAccountAsync(AccountRole.Destination, true), () => !IsBusy && IsDestAuthenticated);
        DisconnectDestCommand = new AsyncRelayCommand(() => DisconnectAccountAsync(AccountRole.Destination), () => !IsBusy && IsDestAuthenticated);

        ResolveSourceFolderCommand = new AsyncRelayCommand(() => ResolveFolderAsync(AccountRole.Source), () => !IsBusy && IsSourceReady);
        BrowseSourceFolderCommand = new AsyncRelayCommand(() => BrowseFolderAsync(AccountRole.Source), () => !IsBusy && IsSourceReady);
        ResolveDestFolderCommand = new AsyncRelayCommand(() => ResolveFolderAsync(AccountRole.Destination), () => !IsBusy && IsDestReady);
        BrowseDestFolderCommand = new AsyncRelayCommand(() => BrowseFolderAsync(AccountRole.Destination), () => !IsBusy && IsDestReady);
        BrowseTempFolderCommand = new RelayCommand(BrowseTempFolder, () => !IsBusy);

        ScanCommand = new AsyncRelayCommand(
            ToggleOrRunScanAsync,
            () => IsScanning || (!IsBusy && IsSourceReady && (_resolvedSourceFolder is not null || (IsLocalFolderMode && !string.IsNullOrWhiteSpace(SourceFolderInput)))))
        {
            AllowConcurrentExecution = true
        };
        StartCommand = new AsyncRelayCommand(
            StartTransferAsync,
            () => !IsBusy && _lastScanSummary is not null && (_resolvedDestFolder is not null || (IsLocalFolderMode && IsDestReady && !string.IsNullOrWhiteSpace(DestFolderInput))));
        PauseCommand = new RelayCommand(PauseTransfer, () => IsBusy && _activeEngine is not null && !IsPaused);
        ResumeCommand = new AsyncRelayCommand(ResumeOrContinuePersistedJobAsync, () => (IsBusy && _activeEngine is not null && IsPaused) || (!IsBusy && CanResumePersistedJob));
        CancelCommand = new RelayCommand(CancelTransfer, () => IsBusy && _activeEngine is not null);
        RetryFailedCommand = new AsyncRelayCommand(RetryFailedAsync, () => !IsBusy && HasRetryableItems);
        OpenLogsCommand = new RelayCommand(OpenLogs, () => _lastTransferResult is not null || _latestPersistedJob is not null || _historicalJobId is not null);
        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync, () => _lastTransferResult is not null || _latestPersistedJob is not null || _historicalJobId is not null);
        CompareStructureCommand = new AsyncRelayCommand(
            CompareStructureAsync,
            () => !IsBusy && IsDestReady && (_lastTransferResult is not null || _latestPersistedJob is not null || _historicalJobId is not null) && IsCurrentModeCompatibleWithActiveJob());
        CompareDrivesCommand = new AsyncRelayCommand(
            CompareDrivesAsync,
            () => !IsBusy && IsSourceReady && IsDestReady && ((_resolvedSourceFolder is not null && _resolvedDestFolder is not null) || (IsLocalFolderMode && !string.IsNullOrWhiteSpace(SourceFolderInput) && !string.IsNullOrWhiteSpace(DestFolderInput))));
        SetSystemThemeCommand = new RelayCommand(() => _themeService.SetThemeMode(AppThemeMode.System));
        SetLightThemeCommand = new RelayCommand(() => _themeService.SetThemeMode(AppThemeMode.Light));
        SetDarkThemeCommand = new RelayCommand(() => _themeService.SetThemeMode(AppThemeMode.Dark));
        SetLocalFolderModeCommand = new RelayCommand(() => SwitchBackendMode(TransferBackendMode.LocalFolder), () => !IsBusy);
        SetOAuthModeCommand = new RelayCommand(() => SwitchBackendMode(TransferBackendMode.GoogleDriveOAuth), () => !IsBusy);
        AddGoogleDriveAccountCommand = new RelayCommand(AddGoogleDriveAccount, () => !IsBusy);
        SwapMountsCommand = new RelayCommand(SwapMounts, () => IsIdle && (EffectiveSourceMount is not null || EffectiveDestMount is not null));
        RefreshMountedDrivesCommand = new RelayCommand(() => RefreshMountedDrives(preserveCurrentSelectionOnly: true), () => !IsBusy);
        SelectCustomSourceMountCommand = new RelayCommand(() => SelectCustomMount(AccountRole.Source), () => !IsBusy);
        SelectCustomDestMountCommand = new RelayCommand(() => SelectCustomMount(AccountRole.Destination), () => !IsBusy);
        OpenUserManualCommand = new RelayCommand(OpenUserManual);
        OpenAboutCommand = new RelayCommand(OpenAbout);

        _suppressSettingsSave = true;
        try
        {
            if (IsLocalFolderMode)
            {
                RefreshMountedDrives(preserveCurrentSelectionOnly: false);
            }
        }
        finally
        {
            _suppressSettingsSave = false;
        }

        RefreshQuotaMetrics();
    }

    private static TransferBackendMode ResolveStartupBackendMode(
        IAppSettingsService settingsService,
        IGoogleDriveDesktopDetector desktopDetector,
        TransferBackendMode? backendModeOverride)
    {
        return backendModeOverride ?? TransferBackendMode.GoogleDriveOAuth;
    }

    public IReadOnlyList<EnumOption<OversizeFilePolicy>> OversizePolicyOptions { get; }
    public IReadOnlyList<EnumOption<DestinationConflictPolicy>> ConflictPolicyOptions { get; }

    public ObservableCollection<MountedGoogleDriveInfo> SourceMountOptions { get; } = [];
    public ObservableCollection<MountedGoogleDriveInfo> DestMountOptions { get; } = [];

    private MountedGoogleDriveInfo? EffectiveSourceMount =>
        _selectedSourceMount is { IsUnselected: false } m ? m : null;

    private MountedGoogleDriveInfo? EffectiveDestMount =>
        _selectedDestMount is { IsUnselected: false } m ? m : null;

    public MountedGoogleDriveInfo? SelectedSourceMount
    {
        get => _selectedSourceMount;
        set
        {
            if (!EqualityComparer<MountedGoogleDriveInfo?>.Default.Equals(_selectedSourceMount, value))
            {
                _selectedSourceMount = value;
                var effective = EffectiveSourceMount;
                OnPropertyChanged();
                if (!_suppressMountSideEffects)
                {
                    if (!_suppressSettingsSave)
                    {
                        SaveUpdatedSettings(s => s with
                        {
                            LastLocalSourceMountPath = effective?.MyDriveRootPath,
                            LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                        });
                    }

                    if (_resolvedSourceFolder is not null &&
                        (effective is null || !IsLocalSubOrEqual(_resolvedSourceFolder.Id, effective.MyDriveRootPath)))
                    {
                        _resolvedSourceFolder = null;
                        _sourceFolderInput = string.Empty;
                        OnPropertyChanged(nameof(SourceFolderInput));
                        OnPropertyChanged(nameof(SourceFolderResolvedName));
                        OnPropertyChanged(nameof(SourceFolderResolvedPath));
                        InvalidateScanSummary();
                    }
                }

                OnPropertyChanged(nameof(DesktopMountWarningText));
                RaiseAllCommandCanExecute();
            }
        }
    }

    public MountedGoogleDriveInfo? SelectedDestMount
    {
        get => _selectedDestMount;
        set
        {
            if (!EqualityComparer<MountedGoogleDriveInfo?>.Default.Equals(_selectedDestMount, value))
            {
                _selectedDestMount = value;
                var effective = EffectiveDestMount;
                OnPropertyChanged();
                if (!_suppressMountSideEffects)
                {
                    if (!_suppressSettingsSave)
                    {
                        SaveUpdatedSettings(s => s with
                        {
                            LastLocalDestMountPath = effective?.MyDriveRootPath,
                            LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                        });
                    }

                    if (_resolvedDestFolder is not null &&
                        (effective is null || !IsLocalSubOrEqual(_resolvedDestFolder.Id, effective.MyDriveRootPath)))
                    {
                        _resolvedDestFolder = null;
                        _destFolderInput = string.Empty;
                        OnPropertyChanged(nameof(DestFolderInput));
                        OnPropertyChanged(nameof(DestFolderResolvedName));
                        OnPropertyChanged(nameof(DestFolderResolvedPath));
                        InvalidateScanSummary();
                    }
                }

                OnPropertyChanged(nameof(DesktopMountWarningText));
                RaiseAllCommandCanExecute();
            }
        }
    }

    public bool IsDesktopDriveAvailable => _isDesktopDriveInstalled || _detectedMountCount > 0;

    public string DesktopConnectionStatusText
    {
        get => _desktopConnectionStatusText;
        private set => SetProperty(ref _desktopConnectionStatusText, value);
    }

    public string DesktopMountWarningText
    {
        get
        {
            if (!IsLocalFolderMode)
            {
                return string.Empty;
            }

            if (EffectiveSourceMount is not null &&
                EffectiveDestMount is not null &&
                AreSameLocalPaths(EffectiveSourceMount.MyDriveRootPath, EffectiveDestMount.MyDriveRootPath))
            {
                return UiStrings.DesktopWarningSameMount;
            }

            return string.Empty;
        }
    }

    public string OAuthConfigStatusText =>
        _clientConfig is null ? UiStrings.OAuthNotConfiguredLabel : UiStrings.OAuthConfiguredLabel;

    public TransferBackendMode BackendMode => _backendMode;
    public bool IsLocalFolderMode => _backendMode == TransferBackendMode.LocalFolder;
    public bool IsOAuthModeEnabled => _backendMode == TransferBackendMode.GoogleDriveOAuth;

    public string AppSubtitleText => UiStrings.AppSubtitle;
    public string SectionFoldersHeaderText => UiStrings.SectionFoldersTitle;
    public string SourceFolderLabelText => UiStrings.LabelSourceFolder;
    public string DestFolderLabelText => UiStrings.LabelDestFolder;
    public string BrowseFolderButtonText => UiStrings.ButtonBrowseFolder;

    private bool IsSourceReady => IsLocalFolderMode ? EffectiveSourceMount is not null : IsSourceAuthenticated;
    private bool IsDestReady => IsLocalFolderMode ? EffectiveDestMount is not null : IsDestAuthenticated;

    public bool IsSourceAuthenticated => _sourceAbout is not null;
    public bool IsDestAuthenticated => _destAbout is not null;

    public string SourceAccountDisplay =>
        _sourceAbout is null
            ? UiStrings.AccountNotAuthenticated
            : UiStrings.Format(UiStrings.AccountAuthenticatedFormat, _sourceAbout.DisplayName, _sourceAbout.EmailAddress);

    public string DestAccountDisplay =>
        _destAbout is null
            ? UiStrings.AccountNotAuthenticated
            : UiStrings.Format(UiStrings.AccountAuthenticatedFormat, _destAbout.DisplayName, _destAbout.EmailAddress);

    public string AccountWarningText =>
        _sourceAbout is not null &&
        _destAbout is not null &&
        string.Equals(_sourceAbout.EmailAddress, _destAbout.EmailAddress, StringComparison.OrdinalIgnoreCase)
            ? UiStrings.Format(UiStrings.AccountSameEmailWarning, _sourceAbout.EmailAddress)
            : string.Empty;

    public string SourceFolderInput
    {
        get => _sourceFolderInput;
        set
        {
            if (SetProperty(ref _sourceFolderInput, value))
            {
                if (_resolvedSourceFolder is not null)
                {
                    _resolvedSourceFolder = null;
                    OnPropertyChanged(nameof(SourceFolderResolvedName));
                    OnPropertyChanged(nameof(SourceFolderResolvedPath));
                }

                InvalidateScanSummary();
                RaiseAllCommandCanExecute();
            }
        }
    }

    public string DestFolderInput
    {
        get => _destFolderInput;
        set
        {
            if (SetProperty(ref _destFolderInput, value))
            {
                if (_resolvedDestFolder is not null)
                {
                    _resolvedDestFolder = null;
                    OnPropertyChanged(nameof(DestFolderResolvedName));
                    OnPropertyChanged(nameof(DestFolderResolvedPath));
                }

                InvalidateScanSummary();
                RaiseAllCommandCanExecute();
            }
        }
    }

    public string SourceFolderResolvedName => _resolvedSourceFolder?.Name ?? string.Empty;
    public string SourceFolderResolvedPath => _resolvedSourceFolder?.FullPath ?? string.Empty;
    public string DestFolderResolvedName => _resolvedDestFolder?.Name ?? string.Empty;
    public string DestFolderResolvedPath => _resolvedDestFolder?.FullPath ?? string.Empty;

    public string TempFolderPath
    {
        get => _tempFolderPath;
        set
        {
            if (SetProperty(ref _tempFolderPath, value))
            {
                RefreshQuotaMetrics();
                if (!_suppressSettingsSave && !string.IsNullOrWhiteSpace(_tempFolderPath))
                {
                    SaveUpdatedSettings(s => s with
                    {
                        LastTempFolderPath = _tempFolderPath,
                        LastTempFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                }
            }
        }
    }

    public string MaxQuotaGbText
    {
        get => _maxQuotaGbText;
        set
        {
            if (SetProperty(ref _maxQuotaGbText, value))
            {
                RefreshQuotaMetrics();
            }
        }
    }

    public string DownloadParallelismText
    {
        get => _downloadParallelismText;
        set
        {
            if (SetProperty(ref _downloadParallelismText, value))
            {
                OnStageParallelismChanged();
            }
        }
    }

    public string UploadParallelismText
    {
        get => _uploadParallelismText;
        set
        {
            if (SetProperty(ref _uploadParallelismText, value))
            {
                OnPropertyChanged(nameof(MaxParallelismText));
                OnStageParallelismChanged();
            }
        }
    }

    public string VerifyParallelismText
    {
        get => _verifyParallelismText;
        set
        {
            if (SetProperty(ref _verifyParallelismText, value))
            {
                OnStageParallelismChanged();
            }
        }
    }

    public string MaxParallelismText
    {
        get => _uploadParallelismText;
        set
        {
            var changed = false;
            if (SetProperty(ref _downloadParallelismText, value, nameof(DownloadParallelismText)))
            {
                changed = true;
            }

            if (SetProperty(ref _uploadParallelismText, value, nameof(UploadParallelismText)))
            {
                changed = true;
            }

            if (SetProperty(ref _verifyParallelismText, value, nameof(VerifyParallelismText)))
            {
                changed = true;
            }

            if (changed)
            {
                OnPropertyChanged(nameof(MaxParallelismText));
                OnStageParallelismChanged();
            }
        }
    }

    public EnumOption<OversizeFilePolicy> SelectedOversizePolicy
    {
        get => _selectedOversizePolicy;
        set => SetProperty(ref _selectedOversizePolicy, value);
    }

    public EnumOption<DestinationConflictPolicy> SelectedConflictPolicy
    {
        get => _selectedConflictPolicy;
        set => SetProperty(ref _selectedConflictPolicy, value);
    }

    public string DiskFreeText
    {
        get => _diskFreeText;
        private set => SetProperty(ref _diskFreeText, value);
    }

    public string TempUsedText
    {
        get => _tempUsedText;
        private set => SetProperty(ref _tempUsedText, value);
    }

    public string TempReservedText
    {
        get => _tempReservedText;
        private set => SetProperty(ref _tempReservedText, value);
    }

    public string TempRemainingText
    {
        get => _tempRemainingText;
        private set => SetProperty(ref _tempRemainingText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string CurrentProcessStateText
    {
        get => _currentProcessStateText;
        private set => SetProperty(ref _currentProcessStateText, value);
    }

    public ProcessStateVisualKind ProcessStateKind
    {
        get => _processStateKind;
        private set => SetProperty(ref _processStateKind, value);
    }

    public string StatusDetailText
    {
        get => _statusDetailText;
        private set
        {
            if (SetProperty(ref _statusDetailText, value))
            {
                OnPropertyChanged(nameof(HasStatusDetail));
            }
        }
    }

    public bool HasStatusDetail => !string.IsNullOrWhiteSpace(_statusDetailText);

    public bool IsLongTransferWarningVisible
    {
        get => _isLongTransferWarningVisible;
        private set => SetProperty(ref _isLongTransferWarningVisible, value);
    }

    public string EstimatedDurationHintText
    {
        get => _estimatedDurationHintText;
        private set => SetProperty(ref _estimatedDurationHintText, value);
    }

    public string CurrentFileName
    {
        get => _currentFileName;
        private set => SetProperty(ref _currentFileName, value);
    }

    public string CurrentRelativePath
    {
        get => _currentRelativePath;
        private set => SetProperty(ref _currentRelativePath, value);
    }

    public ScanStatusKind ScanStatusKind
    {
        get => _scanStatusKind;
        private set => SetProperty(ref _scanStatusKind, value);
    }

    public string ScanStatusText
    {
        get => _scanStatusText;
        private set => SetProperty(ref _scanStatusText, value);
    }

    public string ScanTargetFolderName
    {
        get => _scanTargetFolderName;
        private set => SetProperty(ref _scanTargetFolderName, value);
    }

    public string ScanFolderCountText
    {
        get => _scanFolderCountText;
        private set => SetProperty(ref _scanFolderCountText, value);
    }

    public string ScanBinaryFileCountText
    {
        get => _scanBinaryFileCountText;
        private set => SetProperty(ref _scanBinaryFileCountText, value);
    }

    public string ScanTotalItemCountText
    {
        get => _scanTotalItemCountText;
        private set => SetProperty(ref _scanTotalItemCountText, value);
    }

    public string ScanTotalBytesText
    {
        get => _scanTotalBytesText;
        private set => SetProperty(ref _scanTotalBytesText, value);
    }

    public string ScanHoldCountText
    {
        get => _scanHoldCountText;
        private set => SetProperty(ref _scanHoldCountText, value);
    }

    public bool HasSpecialScanBreakdown
    {
        get => _hasSpecialScanBreakdown;
        private set => SetProperty(ref _hasSpecialScanBreakdown, value);
    }

    public string SpecialScanBreakdownText
    {
        get => _specialScanBreakdownText;
        private set => SetProperty(ref _specialScanBreakdownText, value);
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        private set => SetProperty(ref _downloadProgressPercent, value);
    }

    public double UploadProgressPercent
    {
        get => _uploadProgressPercent;
        private set => SetProperty(ref _uploadProgressPercent, value);
    }

    public double VerifyProgressPercent
    {
        get => _verifyProgressPercent;
        private set => SetProperty(ref _verifyProgressPercent, value);
    }

    public double OverallProgressPercent
    {
        get => _overallProgressPercent;
        private set => SetProperty(ref _overallProgressPercent, value);
    }

    public string ProcessedCountText
    {
        get => _processedCountText;
        private set => SetProperty(ref _processedCountText, value);
    }

    public string VerifiedCountText
    {
        get => _verifiedCountText;
        private set => SetProperty(ref _verifiedCountText, value);
    }

    public string FailedCountText
    {
        get => _failedCountText;
        private set => SetProperty(ref _failedCountText, value);
    }

    public string OnHoldCountText
    {
        get => _onHoldCountText;
        private set => SetProperty(ref _onHoldCountText, value);
    }

    public string SpeedText
    {
        get => _speedText;
        private set => SetProperty(ref _speedText, value);
    }

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => SetProperty(ref _downloadSpeedText, value);
    }

    public string UploadSpeedText
    {
        get => _uploadSpeedText;
        private set => SetProperty(ref _uploadSpeedText, value);
    }

    public string VerifySpeedText
    {
        get => _verifySpeedText;
        private set => SetProperty(ref _verifySpeedText, value);
    }

    public string EffectiveSpeedText
    {
        get => _effectiveSpeedText;
        private set => SetProperty(ref _effectiveSpeedText, value);
    }

    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetProperty(ref _elapsedText, value);
    }

    public string EtaText
    {
        get => _etaText;
        private set => SetProperty(ref _etaText, value);
    }

    public double ByteProgressPercent
    {
        get => _byteProgressPercent;
        private set => SetProperty(ref _byteProgressPercent, value);
    }

    public string ByteProgressText
    {
        get => _byteProgressText;
        private set => SetProperty(ref _byteProgressText, value);
    }

    public string ItemProgressText
    {
        get => _itemProgressText;
        private set => SetProperty(ref _itemProgressText, value);
    }

    public string ActiveWaitingText
    {
        get => _activeWaitingText;
        private set => SetProperty(ref _activeWaitingText, value);
    }

    public string DownloadStageActivityText
    {
        get => _downloadStageActivityText;
        private set => SetProperty(ref _downloadStageActivityText, value);
    }

    public string UploadStageActivityText
    {
        get => _uploadStageActivityText;
        private set => SetProperty(ref _uploadStageActivityText, value);
    }

    public string VerifyStageActivityText
    {
        get => _verifyStageActivityText;
        private set => SetProperty(ref _verifyStageActivityText, value);
    }

    public bool IsApiThrottlingVisible
    {
        get => _isApiThrottlingVisible;
        private set => SetProperty(ref _isApiThrottlingVisible, value);
    }

    public string ApiThrottlingStatusText
    {
        get => _apiThrottlingStatusText;
        private set => SetProperty(ref _apiThrottlingStatusText, value);
    }

    public ObservableCollection<ActiveTransferViewItem> ActiveTransfers { get; } = [];

    public bool IsIdle => !IsBusy;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                RaiseAllCommandCanExecute();
            }
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
            {
                RaiseAllCommandCanExecute();
            }
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                RaiseAllCommandCanExecute();
            }
        }
    }

    public ScanSummary? LastScanSummary => _lastScanSummary;
    public TransferExecutionResult? LastTransferResult => _lastTransferResult;

    private bool HasRetryableItems =>
        _lastTransferResult is not null &&
        IsCurrentModeCompatibleWithActiveJob() &&
        _lastTransferResult.Records.Any(r => r.State is TransferItemState.Failed or TransferItemState.Cancelled or TransferItemState.Pending or TransferItemState.InProgress);

    private bool CanResumePersistedJob =>
        _latestPersistedJob is not null &&
        IsSourceReady &&
        IsDestReady &&
        HasRetryableItems;

    private bool IsCurrentModeCompatibleWithActiveJob()
    {
        var sourceId = _latestPersistedJob?.SourceFolderId
            ?? _lastTransferResult?.Records.FirstOrDefault()?.Item.Metadata.Id;
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return true;
        }

        return IsLocalFolderMode == Path.IsPathRooted(sourceId);
    }

    public ICommand ConfigureOAuthCommand { get; }
    public ICommand AuthenticateSourceCommand { get; }
    public ICommand ReauthSourceCommand { get; }
    public ICommand DisconnectSourceCommand { get; }
    public ICommand AuthenticateDestCommand { get; }
    public ICommand ReauthDestCommand { get; }
    public ICommand DisconnectDestCommand { get; }
    public ICommand ResolveSourceFolderCommand { get; }
    public ICommand BrowseSourceFolderCommand { get; }
    public ICommand ResolveDestFolderCommand { get; }
    public ICommand BrowseDestFolderCommand { get; }
    public ICommand BrowseTempFolderCommand { get; }
    public ICommand ScanCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand RetryFailedCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand CompareStructureCommand { get; }
    public ICommand CompareDrivesCommand { get; }
    public bool DefaultExcludeSystemFiles { get; set; } = true;
    public bool DefaultMediaFilesOnly { get; set; } = false;
    public ICommand SetSystemThemeCommand { get; }
    public ICommand SetLightThemeCommand { get; }
    public ICommand SetDarkThemeCommand { get; }
    public ICommand SetLocalFolderModeCommand { get; }
    public ICommand SetOAuthModeCommand { get; }
    public ICommand AddGoogleDriveAccountCommand { get; }
    public ICommand SwapMountsCommand { get; }
    public ICommand RefreshMountedDrivesCommand { get; }
    public ICommand SelectCustomSourceMountCommand { get; }
    public ICommand SelectCustomDestMountCommand { get; }
    public ICommand OpenUserManualCommand { get; }
    public ICommand OpenAboutCommand { get; }

    public bool IsThemeSystem => _themeService.CurrentMode == AppThemeMode.System;
    public bool IsThemeLight => _themeService.CurrentMode == AppThemeMode.Light;
    public bool IsThemeDark => _themeService.CurrentMode == AppThemeMode.Dark;

    public async Task InitializeAsync()
    {
        try
        {
            if (IsOAuthModeEnabled)
            {
                await RefreshOAuthStateAsync().ConfigureAwait(true);
            }

            _suppressSettingsSave = true;
            try
            {
                if (IsLocalFolderMode)
                {
                    RefreshMountedDrives(preserveCurrentSelectionOnly: true);
                }

                await LoadPersistedJobStateAsync().ConfigureAwait(true);
                RestoreLastConfiguredFoldersFromSettings();
            }
            finally
            {
                _suppressSettingsSave = false;
            }

            await CleanupCompletedOrCancelledJobTempsSafeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = SecretRedactor.RedactException(ex);
        }
        finally
        {
            RefreshQuotaMetrics();
            RaiseAllCommandCanExecute();
        }
    }

    private async Task RefreshOAuthStateAsync()
    {
        _clientConfig = await _oauthService.LoadClientConfigAsync().ConfigureAwait(true);
        if (_clientConfig is null && _allowAutoDiscoverClientJson)
        {
            await TryAutoImportDefaultClientJsonAsync().ConfigureAwait(true);
        }

        OnPropertyChanged(nameof(OAuthConfigStatusText));

        if (_sourceAbout is null && await _oauthService.HasSessionAsync(AccountRole.Source).ConfigureAwait(true))
        {
            await TryRefreshAboutAsync(AccountRole.Source).ConfigureAwait(true);
        }

        if (_destAbout is null && await _oauthService.HasSessionAsync(AccountRole.Destination).ConfigureAwait(true))
        {
            await TryRefreshAboutAsync(AccountRole.Destination).ConfigureAwait(true);
        }
    }

    private Task<bool> TryAutoImportDefaultClientJsonAsync()
    {
        if (!_allowAutoDiscoverClientJson)
        {
            return Task.FromResult(false);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return TryAutoImportClientJsonFromDirectoriesAsync(
        [
            AppContext.BaseDirectory,
            Path.Combine(localAppData, "DriveCopy")
        ]);
    }

    internal async Task<bool> TryAutoImportClientJsonFromDirectoriesAsync(IEnumerable<string> directories)
    {
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            string[] files;
            try
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                files = Directory.GetFiles(dir, "client_secret*.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var json = await File.ReadAllTextAsync(file).ConfigureAwait(true);
                    var parsed = OAuthClientConfigValidator.ParseFromGoogleDesktopJson(json);
                    await _oauthService.SaveClientConfigAsync(parsed).ConfigureAwait(true);
                    _clientConfig = parsed;
                    OnPropertyChanged(nameof(OAuthConfigStatusText));
                    return true;
                }
                catch
                {
                    // Skip invalid or inaccessible JSON candidates
                }
            }
        }

        return false;
    }

    private async Task ConfigureOAuthAsync()
    {
        var updated = _dialogService.ShowOAuthSetupDialog(_clientConfig);
        if (updated is null)
        {
            return;
        }

        try
        {
            await _oauthService.SaveClientConfigAsync(updated).ConfigureAwait(true);
            _clientConfig = updated;
            OnPropertyChanged(nameof(OAuthConfigStatusText));
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }
    }

    private async Task AuthenticateAccountAsync(AccountRole role, bool isReauth)
    {
        if (_clientConfig is null)
        {
            _clientConfig = await _oauthService.LoadClientConfigAsync().ConfigureAwait(true);
            if (_clientConfig is null && _allowAutoDiscoverClientJson)
            {
                await TryAutoImportDefaultClientJsonAsync().ConfigureAwait(true);
            }
        }

        if (_clientConfig is null)
        {
            await ConfigureOAuthAsync().ConfigureAwait(true);
            if (_clientConfig is null)
            {
                return;
            }
        }

        IsBusy = true;
        try
        {
            if (isReauth)
            {
                await _oauthService.ReauthenticateAsync(role, _clientConfig).ConfigureAwait(true);
            }
            else
            {
                await _oauthService.AuthenticateAsync(role, _clientConfig).ConfigureAwait(true);
            }

            await TryRefreshAboutAsync(role).ConfigureAwait(true);
            TryRestoreSavedFolderForRoleIfUnresolved(role);
            InvalidateScanSummary();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DisconnectAccountAsync(AccountRole role)
    {
        IsBusy = true;
        try
        {
            var result = await _oauthService.DisconnectAsync(role).ConfigureAwait(true);
            SetAccountAbout(role, null);
            if (role == AccountRole.Source)
            {
                _resolvedSourceFolder = null;
                OnPropertyChanged(nameof(SourceFolderResolvedName));
                OnPropertyChanged(nameof(SourceFolderResolvedPath));
                SaveUpdatedSettings(s => s with
                {
                    LastSourceFolderId = null,
                    LastSourceFolderName = null,
                    LastSourceFolderPath = null,
                    LastSourceAccountEmail = null,
                    LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                });
            }
            else
            {
                _resolvedDestFolder = null;
                OnPropertyChanged(nameof(DestFolderResolvedName));
                OnPropertyChanged(nameof(DestFolderResolvedPath));
                SaveUpdatedSettings(s => s with
                {
                    LastDestFolderId = null,
                    LastDestFolderName = null,
                    LastDestFolderPath = null,
                    LastDestAccountEmail = null,
                    LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                });
            }

            InvalidateScanSummary();
            if (ScanStatusKind != ScanStatusKind.RescanRequired)
            {
                SetProcessState(ProcessStateVisualKind.Normal, UiStrings.ProcessStateWaitingScan, UiStrings.StatusDisconnectDone);
            }
            else
            {
                StatusDetailText = UiStrings.StatusDisconnectDone;
                StatusMessage = UiStrings.StatusDisconnectDone;
            }
            if (!string.IsNullOrWhiteSpace(result.WarningMessage))
            {
                _dialogService.ShowWarning(result.WarningMessage);
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ResolveFolderAsync(AccountRole role)
    {
        var input = role == AccountRole.Source ? SourceFolderInput : DestFolderInput;
        IsBusy = true;
        try
        {
            if (IsLocalFolderMode)
            {
                var mount = role == AccountRole.Source ? EffectiveSourceMount : EffectiveDestMount;
                var localClient = CreateDriveClient(role);
                var localResolved = await _folderResolver.ResolveFolderAsync(localClient, input).ConfigureAwait(true);

                if (role == AccountRole.Source &&
                    (mount is null || !mount.IsCustomFolder) &&
                    await IsRootFolderAsync(localClient, localResolved).ConfigureAwait(true))
                {
                    _dialogService.ShowError(UiStrings.ErrorSourceCannotSelectRoot);
                    return;
                }

                ApplyResolvedFolder(role, localResolved);
                return;
            }

            var extractedId = DriveFolderInputParser.ExtractFolderId(input);
            if (role == AccountRole.Source && string.Equals(extractedId, "root", StringComparison.OrdinalIgnoreCase))
            {
                _dialogService.ShowError(UiStrings.ErrorSourceCannotSelectRoot);
                return;
            }

            var client = CreateDriveClient(role);
            var resolved = await _folderResolver.ResolveFolderAsync(client, input).ConfigureAwait(true);

            if (role == AccountRole.Source && await IsRootFolderAsync(client, resolved).ConfigureAwait(true))
            {
                _dialogService.ShowError(UiStrings.ErrorSourceCannotSelectRoot);
                return;
            }

            ApplyResolvedFolder(role, resolved);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static async Task<bool> IsRootFolderAsync(IGoogleDriveClient client, ResolvedFolderInfo resolved)
    {
        if (string.Equals(resolved.Id, "root", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (resolved.Metadata.Parents.Count > 0)
        {
            return false;
        }

        try
        {
            var rootMeta = await client.GetFileMetadataAsync("root").ConfigureAwait(true);
            return string.Equals(resolved.Id, rootMeta.Id, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private Task BrowseFolderAsync(AccountRole role)
    {
        try
        {
            var client = CreateDriveClient(role);
            var initialFolderId = role == AccountRole.Source ? _resolvedSourceFolder?.Id : _resolvedDestFolder?.Id;
            var resolved = _dialogService.ShowFolderPickerDialog(client, role, initialFolderId);
            if (resolved is not null)
            {
                ApplyResolvedFolder(role, resolved);
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }

        return Task.CompletedTask;
    }

    private async Task<bool> TryAutoResolveLocalFolderIfNeededAsync(AccountRole role, bool invalidateScanIfChanged = true)
    {
        if (!IsLocalFolderMode)
        {
            return true;
        }

        var existing = role == AccountRole.Source ? _resolvedSourceFolder : _resolvedDestFolder;
        if (existing is not null)
        {
            return true;
        }

        var input = role == AccountRole.Source ? SourceFolderInput : DestFolderInput;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            var mount = role == AccountRole.Source ? EffectiveSourceMount : EffectiveDestMount;
            var client = CreateDriveClient(role);
            var resolved = await _folderResolver.ResolveFolderAsync(client, input).ConfigureAwait(true);

            if (role == AccountRole.Source &&
                (mount is null || !mount.IsCustomFolder) &&
                await IsRootFolderAsync(client, resolved).ConfigureAwait(true))
            {
                _dialogService.ShowError(UiStrings.ErrorSourceCannotSelectRoot);
                return false;
            }

            ApplyResolvedFolder(role, resolved, invalidateScanIfChanged);
            return true;
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
            return false;
        }
    }

    private void BrowseTempFolder()
    {
        var selected = _dialogService.SelectLocalFolder(TempFolderPath);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            TempFolderPath = selected;
        }
    }

    private Task ToggleOrRunScanAsync()
    {
        if (IsScanning)
        {
            try
            {
                _scanCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            return Task.CompletedTask;
        }

        return ScanAsync();
    }

    private async Task ScanAsync()
    {
        if (!IsSourceReady)
        {
            _dialogService.ShowError(UiStrings.ErrorAccountNotAuthenticated);
            return;
        }

        if (!await TryAutoResolveLocalFolderIfNeededAsync(AccountRole.Source).ConfigureAwait(true) || _resolvedSourceFolder is null)
        {
            if (_resolvedSourceFolder is null && string.IsNullOrWhiteSpace(SourceFolderInput))
            {
                _dialogService.ShowError(UiStrings.ErrorFoldersNotResolved);
            }
            return;
        }

        ResetTransferProgressForNewScan();
        var scanGen = Volatile.Read(ref _operationGeneration);
        using var scanCts = new CancellationTokenSource();
        _scanCts = scanCts;
        IsScanning = true;
        IsBusy = true;
        SetProcessState(ProcessStateVisualKind.Active, UiStrings.ProcessStateScanning);
        CoalescingUiProgress<ScanProgress>? scanProgress = null;
        try
        {
            var sourceClient = CreateDriveClient(AccountRole.Source);
            scanProgress = new CoalescingUiProgress<ScanProgress>(
                _uiDispatcher,
                (p, _) =>
                {
                    if (scanGen != Volatile.Read(ref _operationGeneration))
                    {
                        return;
                    }

                    CurrentRelativePath = string.IsNullOrWhiteSpace(p.CurrentFolderPath)
                        ? UiStrings.ValueUnprocessed
                        : p.CurrentFolderPath;
                },
                _crashLogger);

            var summary = await _treeScanner
                .ScanAsync(sourceClient, _resolvedSourceFolder.Id, scanProgress, scanCts.Token)
                .ConfigureAwait(true);
            scanProgress.CancelPending();
            if (scanGen != Volatile.Read(ref _operationGeneration))
            {
                return;
            }

            _lastScanSummary = summary;
            ApplyScanSummarySuccess(summary);

            _cachedHistoricalStats = await LoadHistoricalTransferStatsSafeAsync().ConfigureAwait(true);
            if (scanGen == Volatile.Read(ref _operationGeneration))
            {
                var (dl, ul, ver) = GetEffectiveStageParallelismsOrDefault();
                UpdatePreTransferEstimate(summary, dl, ul, ver);
                SetProcessState(ProcessStateVisualKind.Success, UiStrings.ProcessStateScanCompleted);
            }
        }
        catch (OperationCanceledException) when (scanCts.IsCancellationRequested)
        {
            _lastScanSummary = null;
            ApplyScanCancelledState();
        }
        catch (Exception ex)
        {
            _lastScanSummary = null;
            ApplyScanFailureState();
            var safe = SecretRedactor.RedactException(ex);
            _crashLogger?.WriteCrashLog("MainViewModel.ScanAsync", ex, isTerminating: false);
            _dialogService.ShowError(safe);
            SetProcessState(ProcessStateVisualKind.Error, UiStrings.ProcessStateErrorCheckLogs, safe);
        }
        finally
        {
            if (ReferenceEquals(_scanCts, scanCts))
            {
                _scanCts = null;
            }

            scanProgress?.CancelPending();
            IsScanning = false;
            IsBusy = false;
            RaiseAllCommandCanExecute();
        }
    }

    private async Task StartTransferAsync()
    {
        if (!IsSourceReady || !IsDestReady)
        {
            _dialogService.ShowError(UiStrings.ErrorAccountNotAuthenticated);
            return;
        }

        if (!await TryAutoResolveLocalFolderIfNeededAsync(AccountRole.Destination, invalidateScanIfChanged: false).ConfigureAwait(true))
        {
            return;
        }

        if (_resolvedSourceFolder is null || _resolvedDestFolder is null)
        {
            _dialogService.ShowError(UiStrings.ErrorFoldersNotResolved);
            return;
        }

        if (_lastScanSummary is null)
        {
            _dialogService.ShowError(UiStrings.ErrorScanRequired);
            return;
        }

        if (IsLocalFolderMode && !ValidateLocalFolderSelfContainment(_resolvedSourceFolder.Id, _resolvedDestFolder.Id, TempFolderPath))
        {
            return;
        }

        if (!TryParseTransferSettings(out var maxQuotaBytes, out var quotaGb, out var dlParallelism, out var ulParallelism, out var verParallelism))
        {
            return;
        }

        var stats = _cachedHistoricalStats ?? await LoadHistoricalTransferStatsSafeAsync().ConfigureAwait(true);
        _cachedHistoricalStats = stats;
        var preEstimate = TransferDurationEstimator.EstimatePreTransfer(_lastScanSummary, stats, dlParallelism, ulParallelism, verParallelism);
        _lastPreTransferEstimate = preEstimate;

        var srcAccountLabel = IsLocalFolderMode
            ? (EffectiveSourceMount?.DisplayName ?? UiStrings.LocalSourceAccountLabel)
            : SourceAccountDisplay;
        var dstAccountLabel = IsLocalFolderMode
            ? (EffectiveDestMount?.DisplayName ?? UiStrings.LocalDestAccountLabel)
            : DestAccountDisplay;

        var confirmVm = new PreStartConfirmViewModel(
            srcAccountLabel,
            dstAccountLabel,
            _resolvedSourceFolder.FullPath,
            _resolvedDestFolder.FullPath,
            UiStrings.Format(UiStrings.PreStartHierarchyFormat, _resolvedDestFolder.FullPath, _lastScanSummary.SourceRoot.Name),
            UiStrings.Format(
                UiStrings.PreStartCountsFormat,
                _lastScanSummary.TotalFolderCount,
                _lastScanSummary.TotalBinaryFileCount,
                _lastScanSummary.TotalHoldCount),
            ByteSizeFormatter.FormatDecimal(_lastScanSummary.TotalBinaryBytes),
            UiStrings.Format(UiStrings.QuotaCapFormat, quotaGb, maxQuotaBytes),
            preEstimate,
            UiStrings.Format(UiStrings.PreStartParallelismFormat, dlParallelism, ulParallelism, verParallelism));

        if (!_dialogService.ShowPreStartConfirmationDialog(confirmVm))
        {
            return;
        }

        ApplyPreStartWarningLatch(preEstimate);

        var runGen = Interlocked.Increment(ref _operationGeneration);
        var transferJobId = Guid.NewGuid().ToString("N");
        await ExecuteEngineRunAsync(
            maxQuotaBytes,
            runGen,
            transferJobId,
            UiStrings.ProcessStateCopying,
            (engine, progress) => engine.ExecuteAndPersistAsync(
                _lastScanSummary,
                _resolvedDestFolder,
                new TransferOptions
                {
                    JobId = transferJobId,
                    MaxParallelism = ulParallelism,
                    DownloadParallelism = dlParallelism,
                    UploadParallelism = ulParallelism,
                    VerifyParallelism = verParallelism,
                    OversizePolicy = SelectedOversizePolicy.Value,
                    ConflictPolicy = SelectedConflictPolicy.Value
                },
                progress)).ConfigureAwait(true);
    }

    private async Task RetryFailedAsync()
    {
        if (_lastTransferResult is null || _resolvedDestFolder is null)
        {
            return;
        }

        if (!TryParseTransferSettings(out var maxQuotaBytes, out _, out var dlParallelism, out var ulParallelism, out var verParallelism))
        {
            return;
        }

        var runGen = Interlocked.Increment(ref _operationGeneration);
        var jobId = _lastTransferResult.JobId;
        await ExecuteEngineRunAsync(
            maxQuotaBytes,
            runGen,
            jobId,
            UiStrings.ProcessStateRetryingFailed,
            (engine, progress) => engine.RetryFailedAsync(
                _lastTransferResult,
                _resolvedDestFolder.Id,
                new TransferOptions
                {
                    JobId = jobId,
                    MaxParallelism = ulParallelism,
                    DownloadParallelism = dlParallelism,
                    UploadParallelism = ulParallelism,
                    VerifyParallelism = verParallelism,
                    OversizePolicy = SelectedOversizePolicy.Value,
                    ConflictPolicy = SelectedConflictPolicy.Value
                },
                progress)).ConfigureAwait(true);
    }

    private async Task ExecuteEngineRunAsync(
        long maxQuotaBytes,
        long runGen,
        string activeJobId,
        string activeProcessStateText,
        Func<TransferEngine, IProgress<TransferProgressSnapshot>, Task<TransferExecutionResult>> runFunc)
    {
        IsBusy = true;
        IsPaused = false;
        _consecutiveLongTransferHits = 0;
        _lastAppliedProgressSequence = 0;
        _activeRunJobId = activeJobId;
        IsApiThrottlingVisible = false;
        ApiThrottlingStatusText = string.Empty;
        SetProcessState(ProcessStateVisualKind.Active, activeProcessStateText);

        // Create progress reporter on UI dispatcher BEFORE Task.Run so CollectionView updates stay on UI thread
        var progressReporter = new CoalescingUiProgress<TransferProgressSnapshot>(
            _uiDispatcher,
            (snap, seq) => ApplyTransferProgressIfGeneration(snap, runGen, seq),
            _crashLogger);

        try
        {
            var quotaManager = new TempQuotaManager(TempFolderPath, maxQuotaBytes, _diskSpaceProvider);
            var engine = new TransferEngine(
                CreateDriveClient(AccountRole.Source),
                CreateDriveClient(AccountRole.Destination),
                quotaManager,
                secretStore: _secretStore,
                repository: _repository);

            _activeEngine = engine;
            RaiseAllCommandCanExecute();

            var result = await Task.Run(() => runFunc(engine, progressReporter)).ConfigureAwait(true);
            progressReporter.CancelPending();

            _lastTransferResult = result;
            _historicalJobId = result.JobId;
            _latestPersistedJob = await _repository.GetJobAsync(result.JobId).ConfigureAwait(true);
            var summaryText = result.AuditResult?.SummaryMessage ?? result.SummaryMessage;

            if (result.WasCancelled)
            {
                SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateCancelled, summaryText);
            }
            else if (result.AuditResult?.Outcome == JobCompletionOutcome.CompleteSuccess || result.IsFullyVerified)
            {
                SetProcessState(ProcessStateVisualKind.Success, UiStrings.ProcessStateCompletedVerified, summaryText);
            }
            else
            {
                SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateCompletedCheckLogs, summaryText);
            }

            // Finalize completion telemetry deterministically after engine finishes
            IsBusy = false;
            ApplyFinalResultMetrics(result);
            await CleanupCompletedOrCancelledJobTempsSafeAsync().ConfigureAwait(true);
            RefreshQuotaMetrics();
        }
        catch (Exception ex)
        {
            progressReporter.CancelPending();
            _crashLogger?.WriteCrashLog("MainViewModel.ExecuteEngineRunAsync", ex, isTerminating: false, jobIdOverride: activeJobId);
            var safe = SecretRedactor.RedactException(ex);
            SetProcessState(ProcessStateVisualKind.Error, UiStrings.ProcessStateErrorCheckLogs, safe);
            _dialogService.ShowError(safe);
        }
        finally
        {
            progressReporter.CancelPending();
            _activeEngine = null;
            _activeRunJobId = null;
            IsPaused = false;
            IsBusy = false;
            ActiveTransfers.Clear();
            IsApiThrottlingVisible = false;
            ApiThrottlingStatusText = string.Empty;
            var (dl, ul, ver) = GetEffectiveStageParallelismsOrDefault();
            ResetStageActivityLabels(dl, ul, ver);
            ClearLongTransferWarning();
            NormalizeIdleMeasuringLabels();
        }
    }

    private void PauseTransfer()
    {
        if (_activeEngine is null)
        {
            return;
        }

        _activeEngine.Pause();
        IsPaused = true;
        SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStatePaused);
    }

    private async Task ResumeOrContinuePersistedJobAsync()
    {
        if (IsBusy && _activeEngine is not null && IsPaused)
        {
            _activeEngine.Resume();
            IsPaused = false;
            SetProcessState(ProcessStateVisualKind.Active, UiStrings.ProcessStateResuming);
            return;
        }

        if (!IsBusy && _latestPersistedJob is not null)
        {
            if (!TryParseTransferSettings(out var maxQuotaBytes, out _, out var dlParallelism, out var ulParallelism, out var verParallelism))
            {
                return;
            }

            var runGen = Interlocked.Increment(ref _operationGeneration);
            var jobId = _latestPersistedJob.JobId;
            await ExecuteEngineRunAsync(
                maxQuotaBytes,
                runGen,
                jobId,
                UiStrings.ProcessStateResuming,
                (engine, progress) => engine.ResumeJobAsync(
                    jobId,
                    new TransferOptions
                    {
                        JobId = jobId,
                        MaxParallelism = ulParallelism,
                        DownloadParallelism = dlParallelism,
                        UploadParallelism = ulParallelism,
                        VerifyParallelism = verParallelism,
                        OversizePolicy = SelectedOversizePolicy.Value,
                        ConflictPolicy = SelectedConflictPolicy.Value
                    },
                    progress)).ConfigureAwait(true);
        }
    }

    private void CancelTransfer()
    {
        if (_activeEngine is null)
        {
            return;
        }

        _activeEngine.Cancel();
        SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateCancelling);
    }

    private void OpenLogs()
    {
        var records = _lastTransferResult?.Records ?? [];
        var jobId = _lastTransferResult?.JobId ?? _latestPersistedJob?.JobId ?? _historicalJobId;
        if (jobId is null && records.Count == 0)
        {
            return;
        }

        var vm = new LogViewerViewModel(_dialogService, records, _repository, jobId, _crashLogger, _uiDispatcher);
        _dialogService.ShowLogViewerDialog(vm);
    }

    private async Task ExportCsvAsync()
    {
        var records = _lastTransferResult?.Records ?? [];
        var jobId = _lastTransferResult?.JobId ?? _latestPersistedJob?.JobId ?? _historicalJobId;
        if (jobId is null && records.Count == 0)
        {
            return;
        }

        var path = _dialogService.SelectSaveFile(UiStrings.CsvSaveFilter, $"drivecopy-log-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var dbLogs = await _repository.QueryLogsAsync(jobId).ConfigureAwait(true);
        if (dbLogs.Count > 0)
        {
            await CsvLogExporter.ExportAsync(path, dbLogs).ConfigureAwait(true);
        }
        else
        {
            var logVm = new LogViewerViewModel(_dialogService, records);
            await CsvLogExporter.ExportAsync(path, logVm.FilteredEntries.Select(e => e.LogEntry)).ConfigureAwait(true);
        }

        var exportedMsg = UiStrings.Format(UiStrings.StatusCsvExported, path);
        StatusDetailText = exportedMsg;
        StatusMessage = exportedMsg;
    }

    private async Task CompareStructureAsync()
    {
        if (!IsDestAuthenticated)
        {
            _dialogService.ShowError(UiStrings.ErrorAccountNotAuthenticated);
            return;
        }

        var jobId = _lastTransferResult?.JobId ?? _latestPersistedJob?.JobId ?? _historicalJobId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return;
        }

        IsBusy = true;
        try
        {
            IReadOnlyList<TransferItemRecord> records;
            string? destParentId = _resolvedDestFolder?.Id;

            if (_lastTransferResult is not null &&
                string.Equals(_lastTransferResult.JobId, jobId, StringComparison.Ordinal))
            {
                records = _lastTransferResult.Records;
            }
            else
            {
                var persistedItems = await _repository.GetJobItemsAsync(jobId).ConfigureAwait(true);
                records = persistedItems.Select(i => i.ToTransferItemRecord()).ToList();
            }

            if (string.IsNullOrWhiteSpace(destParentId))
            {
                var job = _latestPersistedJob ?? await _repository.GetJobAsync(jobId).ConfigureAwait(true);
                destParentId = job?.DestParentId;
            }

            if (string.IsNullOrWhiteSpace(destParentId) || records.Count == 0)
            {
                return;
            }

            var destClient = CreateDriveClient(AccountRole.Destination);
            var report = await Task.Run(() =>
                JobStructureComparisonService.CompareAsync(jobId, records, destParentId, destClient)).ConfigureAwait(true);

            var vm = new StructureComparisonViewModel(_dialogService, report);
            _dialogService.ShowStructureComparisonDialog(vm);
        }
        catch (Exception ex)
        {
            _crashLogger?.WriteCrashLog("MainViewModel.CompareStructureAsync", ex, isTerminating: false, jobIdOverride: jobId);
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CompareDrivesAsync()
    {
        if (!IsSourceReady || !IsDestReady)
        {
            _dialogService.ShowError(UiStrings.ErrorAccountNotAuthenticated);
            return;
        }

        if (!await TryAutoResolveLocalFolderIfNeededAsync(AccountRole.Source).ConfigureAwait(true) ||
            !await TryAutoResolveLocalFolderIfNeededAsync(AccountRole.Destination).ConfigureAwait(true))
        {
            return;
        }

        if (_resolvedSourceFolder is null || _resolvedDestFolder is null)
        {
            _dialogService.ShowError(UiStrings.ErrorFoldersNotResolved);
            return;
        }

        var sourceId = _resolvedSourceFolder.Id;
        var destId = _resolvedDestFolder.Id;
        var initialPathsText = UiStrings.Format(
            UiStrings.AccountComparePathsFormat,
            _resolvedSourceFolder.FullPath,
            _resolvedDestFolder.FullPath);

        var options = new AccountDriveComparisonOptions(
            ExcludeSystemFiles: DefaultExcludeSystemFiles,
            MediaFilesOnly: DefaultMediaFilesOnly,
            MaxScanParallelism: DriveTreeScanner.DefaultScanParallelism,
            VerifySha256: true);

        var vm = new AccountDriveComparisonViewModel(
            _dialogService,
            (verifySha256, progress, ct) => AccountDriveComparisonService.ScanTreesAsync(
                CreateDriveClient(AccountRole.Source),
                sourceId,
                CreateDriveClient(AccountRole.Destination),
                destId,
                options.MaxScanParallelism,
                progress,
                ct,
                verifySha256),
            options,
            initialPathsText,
            _uiDispatcher);

        _dialogService.ShowAccountDriveComparisonDialog(vm);
    }

    private async Task LoadPersistedJobStateAsync()
    {
        var latestJob = await _repository.GetLatestJobAsync().ConfigureAwait(true);
        if (latestJob is null)
        {
            return;
        }

        var job = latestJob;
        var items = await _repository.GetJobItemsAsync(latestJob.JobId).ConfigureAwait(true);
        var latestHasUnfinished = items.Any(i => i.State is TransferItemState.Pending or TransferItemState.InProgress or TransferItemState.Failed or TransferItemState.Cancelled);

        // If the newest job is already completely verified, do NOT resurrect an older abandoned Running job
        if (!(latestJob.Status == JobStatus.CompletedVerified && !latestHasUnfinished))
        {
            var resumable = await _repository.GetLatestResumableJobAsync().ConfigureAwait(true);
            if (resumable is not null &&
                !string.Equals(resumable.JobId, latestJob.JobId, StringComparison.Ordinal) &&
                (latestHasUnfinished == false || resumable.UpdatedAtUtc >= latestJob.UpdatedAtUtc))
            {
                job = resumable;
                items = await _repository.GetJobItemsAsync(job.JobId).ConfigureAwait(true);
            }
        }

        _historicalJobId = job.JobId;
        if (IsLocalFolderMode != Path.IsPathRooted(job.SourceFolderId))
        {
            return;
        }

        _latestPersistedJob = job;
        var records = items.Select(i => i.ToTransferItemRecord()).ToList();

        var folderMap = records
            .Where(r => r.Item.Kind == ItemTransferKind.Folder && !string.IsNullOrWhiteSpace(r.DestinationId))
            .ToDictionary(r => r.Item.Metadata.Id, r => r.DestinationId!, StringComparer.Ordinal);

        var audit = JobCompletionAuditor.Audit(records, folderMap, job.Status == JobStatus.Cancelled);
        _lastTransferResult = new TransferExecutionResult(
            job.JobId,
            audit.Outcome == JobCompletionOutcome.CompleteSuccess,
            job.Status == JobStatus.Cancelled,
            records,
            folderMap,
            audit.SummaryMessage,
            audit);

        _resolvedSourceFolder = new ResolvedFolderInfo(
            job.SourceFolderId,
            job.SourceFolderName,
            job.SourceFolderPath,
            new DriveFileMetadata { Id = job.SourceFolderId, Name = job.SourceFolderName, MimeType = DriveFileMetadata.FolderMimeType });
        _sourceFolderInput = job.SourceFolderId;

        _resolvedDestFolder = new ResolvedFolderInfo(
            job.DestParentId,
            job.DestFolderName,
            job.DestFolderPath,
            new DriveFileMetadata { Id = job.DestParentId, Name = job.DestFolderName, MimeType = DriveFileMetadata.FolderMimeType });
        _destFolderInput = job.DestParentId;

        TempFolderPath = job.TempDir;
        MaxQuotaGbText = (job.MaxQuotaBytes / (double)TempQuotaManager.BytesPerDecimalGigabyte).ToString(CultureInfo.InvariantCulture);

        var dlP = job.EffectiveDownloadParallelism;
        var ulP = job.EffectiveUploadParallelism;
        var verP = job.EffectiveVerifyParallelism;
        _downloadParallelismText = dlP.ToString(CultureInfo.InvariantCulture);
        _uploadParallelismText = ulP.ToString(CultureInfo.InvariantCulture);
        _verifyParallelismText = verP.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(DownloadParallelismText));
        OnPropertyChanged(nameof(UploadParallelismText));
        OnPropertyChanged(nameof(VerifyParallelismText));
        OnPropertyChanged(nameof(MaxParallelismText));
        ResetStageActivityLabels(dlP, ulP, verP);

        SelectedOversizePolicy = OversizePolicyOptions.FirstOrDefault(o => o.Value == job.OversizePolicy) ?? OversizePolicyOptions[0];
        SelectedConflictPolicy = ConflictPolicyOptions.FirstOrDefault(o => o.Value == job.ConflictPolicy) ?? ConflictPolicyOptions[0];

        OnPropertyChanged(nameof(SourceFolderInput));
        OnPropertyChanged(nameof(SourceFolderResolvedName));
        OnPropertyChanged(nameof(SourceFolderResolvedPath));
        OnPropertyChanged(nameof(DestFolderInput));
        OnPropertyChanged(nameof(DestFolderResolvedName));
        OnPropertyChanged(nameof(DestFolderResolvedPath));

        var verified = records.Count(r => r.State == TransferItemState.Verified);
        var failed = records.Count(r => r.State == TransferItemState.Failed);
        var onHold = records.Count(r => r.State == TransferItemState.OnHold);
        var unfinished = records.Count(r => r.State is TransferItemState.Pending or TransferItemState.InProgress or TransferItemState.Failed or TransferItemState.Cancelled);
        var processed = records.Count(r => r.State is TransferItemState.Verified or TransferItemState.Failed or TransferItemState.OnHold or TransferItemState.Cancelled);

        ProcessedCountText = UiStrings.Format(UiStrings.CountPairFormat, processed, records.Count);
        VerifiedCountText = verified.ToString(CultureInfo.CurrentUICulture);
        FailedCountText = failed.ToString(CultureInfo.CurrentUICulture);
        OnHoldCountText = onHold.ToString(CultureInfo.CurrentUICulture);
        var pct = records.Count == 0 ? 0 : processed * 100.0 / records.Count;
        OverallProgressPercent = pct;
        ItemProgressText = UiStrings.Format(UiStrings.ItemProgressFormat, processed, records.Count, pct);

        var expectedBytes = audit.ExpectedBinaryBytes;
        var verifiedBytes = audit.VerifiedBinaryBytes;
        var bytePct = expectedBytes > 0 ? Math.Clamp(verifiedBytes * 100.0 / expectedBytes, 0.0, 100.0) : pct;
        ByteProgressPercent = bytePct;
        ByteProgressText = UiStrings.Format(
            UiStrings.ByteProgressFormat,
            ByteSizeFormatter.FormatDecimal(verifiedBytes),
            ByteSizeFormatter.FormatDecimal(expectedBytes),
            bytePct);
        ActiveWaitingText = UiStrings.Format(UiStrings.ActiveWaitingFormat, 0, unfinished);

        var breakdown = ScanSummary.ComputeBreakdown(records.Select(r => r.Item).ToList());
        ApplyScanPanelValues(
            job.SourceFolderName,
            breakdown.FolderCount,
            breakdown.BinaryFileCount,
            records.Count,
            expectedBytes,
            breakdown.UnsupportedCount,
            UiStrings.ScanStatusCompleted,
            ScanStatusKind.Completed,
            breakdown);

        if (unfinished > 0)
        {
            SetProcessState(
                ProcessStateVisualKind.Warning,
                UiStrings.ProcessStateCompletedCheckLogs,
                UiStrings.Format(UiStrings.StatusResumableJobFound, job.SourceFolderName, verified, unfinished));
        }
        else if (job.Status == JobStatus.Cancelled)
        {
            SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateCancelled, audit.SummaryMessage);
        }
        else if (audit.Outcome == JobCompletionOutcome.CompleteSuccess)
        {
            SetProcessState(ProcessStateVisualKind.Success, UiStrings.ProcessStateCompletedVerified, audit.SummaryMessage);
        }
        else
        {
            SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateCompletedCheckLogs, audit.SummaryMessage);
        }
    }

    private void ApplyFinalResultMetrics(TransferExecutionResult result)
    {
        var records = result.Records;
        var processed = records.Count(r => r.State is TransferItemState.Verified or TransferItemState.Failed or TransferItemState.OnHold or TransferItemState.Cancelled);
        var verified = records.Count(r => r.State == TransferItemState.Verified);
        var failed = records.Count(r => r.State == TransferItemState.Failed);
        var onHold = records.Count(r => r.State == TransferItemState.OnHold);
        var waiting = records.Count(r => r.State is TransferItemState.Pending or TransferItemState.InProgress);

        ProcessedCountText = UiStrings.Format(UiStrings.CountPairFormat, processed, records.Count);
        VerifiedCountText = verified.ToString(CultureInfo.CurrentUICulture);
        FailedCountText = failed.ToString(CultureInfo.CurrentUICulture);
        OnHoldCountText = onHold.ToString(CultureInfo.CurrentUICulture);

        var itemPct = records.Count == 0 ? 100.0 : processed * 100.0 / records.Count;
        ItemProgressText = UiStrings.Format(UiStrings.ItemProgressFormat, processed, records.Count, itemPct);

        if (processed >= records.Count)
        {
            OverallProgressPercent = 100.0;
        }

        if (result.AuditResult is not null)
        {
            var expectedBytes = result.AuditResult.ExpectedBinaryBytes;
            var verifiedBytes = result.AuditResult.VerifiedBinaryBytes;
            var bytePct = expectedBytes > 0 ? Math.Clamp(verifiedBytes * 100.0 / expectedBytes, 0.0, 100.0) : itemPct;
            ByteProgressPercent = bytePct;
            ByteProgressText = UiStrings.Format(
                UiStrings.ByteProgressFormat,
                ByteSizeFormatter.FormatDecimal(verifiedBytes),
                ByteSizeFormatter.FormatDecimal(expectedBytes),
                bytePct);
        }

        ActiveWaitingText = UiStrings.Format(UiStrings.ActiveWaitingFormat, 0, waiting);
        ActiveTransfers.Clear();
    }

    internal long CurrentOperationGeneration => Volatile.Read(ref _operationGeneration);

    public CrashExecutionContext GetCrashExecutionContext() =>
        new(CurrentProcessStateText, _activeRunJobId ?? _lastTransferResult?.JobId ?? _latestPersistedJob?.JobId ?? _historicalJobId);

    public void CancelActiveEngineForFatalShutdown()
    {
        try
        {
            _activeEngine?.Cancel();
        }
        catch
        {
            // Best-effort cancellation during fatal shutdown
        }

        try
        {
            _scanCts?.Cancel();
        }
        catch
        {
            // Best-effort cancellation during fatal shutdown
        }
    }

    public void ReportWindowLoadFailure(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var safe = SecretRedactor.RedactException(ex);
        SetProcessState(ProcessStateVisualKind.Error, UiStrings.ProcessStateErrorCheckLogs, safe);
        _dialogService.ShowError(UiStrings.Format(UiStrings.ErrorWindowLoadFormat, safe));
    }

    internal void ApplyTransferProgressIfGeneration(
        TransferProgressSnapshot snap,
        long expectedGeneration,
        long sequence = long.MaxValue)
    {
        if (_uiDispatcher is not null)
        {
            if (_uiDispatcher.HasShutdownStarted || _uiDispatcher.HasShutdownFinished)
            {
                return;
            }

            if (!_uiDispatcher.CheckAccess())
            {
                UiDispatcherHelper.InvokeOnUi(
                    _uiDispatcher,
                    () => ApplyTransferProgressIfGenerationCore(snap, expectedGeneration, sequence),
                    _crashLogger,
                    "MainViewModel.ApplyTransferProgress");
                return;
            }
        }

        ApplyTransferProgressIfGenerationCore(snap, expectedGeneration, sequence);
    }

    private void ApplyTransferProgressIfGenerationCore(
        TransferProgressSnapshot snap,
        long expectedGeneration,
        long sequence)
    {
        if (_uiDispatcher is not null && (_uiDispatcher.HasShutdownStarted || _uiDispatcher.HasShutdownFinished))
        {
            return;
        }

        if (expectedGeneration != Volatile.Read(ref _operationGeneration))
        {
            return;
        }

        if (sequence != long.MaxValue)
        {
            if (sequence <= _lastAppliedProgressSequence)
            {
                return;
            }

            _lastAppliedProgressSequence = sequence;
        }

        ApplyTransferProgress(snap);
    }

    private void ApplyTransferProgress(TransferProgressSnapshot snap)
    {
        CurrentFileName = string.IsNullOrWhiteSpace(snap.CurrentFileName)
            ? UiStrings.ValueUnprocessed
            : snap.CurrentFileName;
        CurrentRelativePath = string.IsNullOrWhiteSpace(snap.CurrentRelativePath)
            ? UiStrings.ValueUnprocessed
            : snap.CurrentRelativePath;
        DownloadProgressPercent = snap.DownloadPercent;
        UploadProgressPercent = snap.UploadPercent;
        VerifyProgressPercent = snap.VerifyPercent;
        OverallProgressPercent = snap.OverallPercent;

        ProcessedCountText = UiStrings.Format(UiStrings.CountPairFormat, snap.ProcessedCount, snap.TotalCount);
        VerifiedCountText = snap.VerifiedCount.ToString(CultureInfo.CurrentUICulture);
        FailedCountText = snap.FailedCount.ToString(CultureInfo.CurrentUICulture);
        OnHoldCountText = snap.OnHoldCount.ToString(CultureInfo.CurrentUICulture);

        DownloadSpeedText = FormatSpeedOrMeasuring(snap.DownloadBytesPerSecond);
        UploadSpeedText = FormatSpeedOrMeasuring(snap.UploadBytesPerSecond);
        VerifySpeedText = FormatSpeedOrMeasuring(snap.VerifyBytesPerSecond);
        EffectiveSpeedText = FormatSpeedOrMeasuring(snap.EffectiveBytesPerSecond);
        SpeedText = FormatSpeedOrMeasuring(snap.EffectiveBytesPerSecond ?? snap.BytesPerSecond);
        ElapsedText = ByteSizeFormatter.FormatDuration(snap.Elapsed);

        EtaText = snap.EstimatedRemaining.HasValue
            ? ByteSizeFormatter.FormatDuration(snap.EstimatedRemaining.Value)
            : (IsBusy ? UiStrings.ValueMeasuring : UiStrings.ValueUnmeasured);

        ByteProgressPercent = snap.ByteProgressPercent;
        ByteProgressText = UiStrings.Format(
            UiStrings.ByteProgressFormat,
            ByteSizeFormatter.FormatDecimal(snap.CopiedVerifiedBytes),
            ByteSizeFormatter.FormatDecimal(snap.TotalTargetBytes),
            snap.ByteProgressPercent);

        ItemProgressText = UiStrings.Format(
            UiStrings.ItemProgressFormat,
            snap.ProcessedCount,
            snap.TotalCount,
            snap.ItemProgressPercent);

        ActiveWaitingText = UiStrings.Format(
            UiStrings.ActiveWaitingFormat,
            snap.ActiveTransferCount,
            snap.WaitingFileCount);

        DownloadStageActivityText = FormatStageActivity(
            snap.DownloadActiveCount,
            snap.DownloadWaitingCount,
            snap.ConfiguredDownloadParallelism,
            snap.EffectiveDownloadParallelism);
        UploadStageActivityText = FormatStageActivity(
            snap.UploadActiveCount,
            snap.UploadWaitingCount,
            snap.ConfiguredUploadParallelism,
            snap.EffectiveUploadParallelism);
        VerifyStageActivityText = FormatStageActivity(
            snap.VerifyActiveCount,
            snap.VerifyWaitingCount,
            snap.ConfiguredVerifyParallelism,
            snap.EffectiveVerifyParallelism);

        IsApiThrottlingVisible = snap.IsRateLimitThrottling;
        ApiThrottlingStatusText = snap.IsRateLimitThrottling
            ? UiStrings.Format(
                UiStrings.ApiThrottlingBannerFormat,
                snap.EffectiveDownloadParallelism,
                snap.EffectiveUploadParallelism,
                snap.EffectiveVerifyParallelism,
                snap.ThrottleEventCount,
                snap.ApiRetryCount)
            : string.Empty;

        SyncActiveTransfers(snap.ActiveTransfers);
        ApplyQuotaSnapshot(snap.QuotaSnapshot);
        UpdateDynamicLongTransferWarning(snap.EstimatedRemaining);
    }

    private void SyncActiveTransfers(IReadOnlyList<ActiveTransferStatus>? latest)
    {
        if (latest is null || latest.Count == 0)
        {
            if (ActiveTransfers.Count > 0)
            {
                ActiveTransfers.Clear();
            }

            return;
        }

        var latestIds = new HashSet<string>(latest.Select(x => x.SourceId), StringComparer.Ordinal);
        for (var i = ActiveTransfers.Count - 1; i >= 0; i--)
        {
            if (!latestIds.Contains(ActiveTransfers[i].SourceId))
            {
                ActiveTransfers.RemoveAt(i);
            }
        }

        foreach (var item in latest)
        {
            var stageLabel = FormatStageLabel(item.Stage);
            if (item.IsRetryingOrThrottled)
            {
                stageLabel += UiStrings.ActiveStageRetryingSuffix;
            }

            var progressLabel = UiStrings.Format(UiStrings.PercentFormat, item.ProgressPercent);
            var speedLabel = item.BytesPerSecond.HasValue
                ? UiStrings.Format(UiStrings.SpeedFormat, ByteSizeFormatter.FormatDecimal((long)item.BytesPerSecond.Value))
                : UiStrings.ValueMeasuring;

            var existing = ActiveTransfers.FirstOrDefault(a => string.Equals(a.SourceId, item.SourceId, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.StageDisplay = stageLabel;
                existing.ProgressDisplay = progressLabel;
                existing.SpeedDisplay = speedLabel;
            }
            else
            {
                ActiveTransfers.Add(new ActiveTransferViewItem
                {
                    SourceId = item.SourceId,
                    FileName = item.FileName,
                    RelativePath = item.RelativePath,
                    StageDisplay = stageLabel,
                    ProgressDisplay = progressLabel,
                    SpeedDisplay = speedLabel
                });
            }
        }
    }

    private string FormatSpeedOrMeasuring(double? bps) =>
        bps.HasValue
            ? UiStrings.Format(UiStrings.SpeedFormat, ByteSizeFormatter.FormatDecimal((long)bps.Value))
            : (IsBusy ? UiStrings.ValueMeasuring : UiStrings.ValueUnmeasured);

    private void NormalizeIdleMeasuringLabels()
    {
        if (DownloadSpeedText == UiStrings.ValueMeasuring) DownloadSpeedText = UiStrings.ValueUnmeasured;
        if (UploadSpeedText == UiStrings.ValueMeasuring) UploadSpeedText = UiStrings.ValueUnmeasured;
        if (VerifySpeedText == UiStrings.ValueMeasuring) VerifySpeedText = UiStrings.ValueUnmeasured;
        if (EffectiveSpeedText == UiStrings.ValueMeasuring) EffectiveSpeedText = UiStrings.ValueUnmeasured;
        if (SpeedText == UiStrings.ValueMeasuring) SpeedText = UiStrings.ValueUnmeasured;
        if (EtaText == UiStrings.ValueMeasuring) EtaText = UiStrings.ValueUnmeasured;
    }

    private static string FormatStageLabel(TransferStage stage) => stage switch
    {
        TransferStage.WaitingQuota => UiStrings.StageWaitingQuota,
        TransferStage.Downloading => UiStrings.StageDownloading,
        TransferStage.VerifyingDownload => UiStrings.StageVerifyingDownload,
        TransferStage.Uploading => UiStrings.StageUploading,
        TransferStage.VerifyingDestination => UiStrings.StageVerifyingDestination,
        TransferStage.Completed => UiStrings.StageCompleted,
        _ => stage.ToString()
    };

    private void RefreshQuotaMetrics()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(TempFolderPath))
            {
                return;
            }

            if (!double.TryParse(MaxQuotaGbText, NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) || gb <= 0)
            {
                return;
            }

            var quotaBytes = TempQuotaManager.GigabytesToBytes(gb);
            var qm = new TempQuotaManager(TempFolderPath, quotaBytes, _diskSpaceProvider);
            ApplyQuotaSnapshot(qm.GetSnapshot());
        }
        catch
        {
            // Keep prior metrics if folder/value invalid
        }
    }

    private void ApplyQuotaSnapshot(TempQuotaSnapshot snap)
    {
        DiskFreeText = ByteSizeFormatter.FormatDecimal(snap.RealDiskFreeBytes);
        TempUsedText = ByteSizeFormatter.FormatDecimal(snap.UsedBytes);
        TempReservedText = ByteSizeFormatter.FormatDecimal(snap.ReservedUnusedBytes);
        TempRemainingText = ByteSizeFormatter.FormatDecimal(snap.RemainingAllowanceBytes);
    }

    private bool TryParseTransferSettings(
        out long maxQuotaBytes,
        out double quotaGb,
        out int dlParallelism,
        out int ulParallelism,
        out int verParallelism)
    {
        maxQuotaBytes = 0;
        dlParallelism = TransferOptions.DefaultStageParallelism;
        ulParallelism = TransferOptions.DefaultStageParallelism;
        verParallelism = TransferOptions.DefaultStageParallelism;

        if (!double.TryParse(MaxQuotaGbText, NumberStyles.Float, CultureInfo.InvariantCulture, out quotaGb) ||
            quotaGb <= 0 || double.IsNaN(quotaGb) || double.IsInfinity(quotaGb))
        {
            _dialogService.ShowError(UiStrings.ErrorInvalidQuotaGb);
            return false;
        }

        if (!TryParseSingleParallelism(DownloadParallelismText, out dlParallelism) ||
            !TryParseSingleParallelism(UploadParallelismText, out ulParallelism) ||
            !TryParseSingleParallelism(VerifyParallelismText, out verParallelism))
        {
            _dialogService.ShowError(UiStrings.ErrorInvalidParallelismRange);
            return false;
        }

        maxQuotaBytes = TempQuotaManager.GigabytesToBytes(quotaGb);
        return true;
    }

    private static bool TryParseSingleParallelism(string? text, out int value)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        return value >= TransferOptions.MinParallelism && value <= TransferOptions.MaxAllowedStageParallelism;
    }

    private (int Dl, int Ul, int Ver) GetEffectiveStageParallelismsOrDefault()
    {
        var dl = TryParseSingleParallelism(DownloadParallelismText, out var d) ? d : TransferOptions.DefaultStageParallelism;
        var ul = TryParseSingleParallelism(UploadParallelismText, out var u) ? u : TransferOptions.DefaultStageParallelism;
        var ver = TryParseSingleParallelism(VerifyParallelismText, out var v) ? v : TransferOptions.DefaultStageParallelism;
        return (dl, ul, ver);
    }

    private void OnStageParallelismChanged()
    {
        if (IsBusy)
        {
            return;
        }

        if (TryParseSingleParallelism(DownloadParallelismText, out var dl) &&
            TryParseSingleParallelism(UploadParallelismText, out var ul) &&
            TryParseSingleParallelism(VerifyParallelismText, out var ver))
        {
            SaveParallelismSettings(dl, ul, ver);
            ResetStageActivityLabels(dl, ul, ver);
            if (_lastScanSummary is not null)
            {
                UpdatePreTransferEstimate(_lastScanSummary, dl, ul, ver);
            }
        }
    }

    private void SaveParallelismSettings(int dl, int ul, int ver)
    {
        try
        {
            var current = _settingsService.Load();
            _settingsService.Save(current with
            {
                DownloadParallelism = dl,
                UploadParallelism = ul,
                VerifyParallelism = ver
            });
        }
        catch
        {
            // Keep UI responsive if settings save fails
        }
    }

    private void ResetStageActivityLabels(int dl, int ul, int ver)
    {
        DownloadStageActivityText = FormatStageActivity(0, 0, dl, dl);
        UploadStageActivityText = FormatStageActivity(0, 0, ul, ul);
        VerifyStageActivityText = FormatStageActivity(0, 0, ver, ver);
    }

    private static string FormatStageActivity(int active, int waiting, int configured, int effective) =>
        effective < configured
            ? UiStrings.Format(UiStrings.StageActivityThrottledFormat, active, effective, configured, waiting)
            : UiStrings.Format(UiStrings.StageActivityFormat, active, configured, waiting);

    private async Task CleanupCompletedOrCancelledJobTempsSafeAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(TempFolderPath))
            {
                return;
            }

            if (!double.TryParse(MaxQuotaGbText, NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) || gb <= 0)
            {
                gb = 20;
            }

            var completedOrCancelledIds = await _repository.GetCompletedOrCancelledJobIdsAsync().ConfigureAwait(true);
            if (completedOrCancelledIds.Count == 0)
            {
                return;
            }

            var qm = new TempQuotaManager(TempFolderPath, TempQuotaManager.GigabytesToBytes(gb), _diskSpaceProvider);
            qm.CleanupTempFilesForJobIds(completedOrCancelledIds);
        }
        catch
        {
            // Best-effort orphan cleanup for terminal jobs only
        }
    }

    private async Task TryRefreshAboutAsync(AccountRole role)
    {
        try
        {
            var client = CreateDriveClient(role);
            var about = await client.GetAboutAsync().ConfigureAwait(true);
            SetAccountAbout(role, about);
        }
        catch
        {
            SetAccountAbout(role, null);
        }
    }

    private void SetAccountAbout(AccountRole role, DriveAboutInfo? about)
    {
        if (role == AccountRole.Source)
        {
            _sourceAbout = about;
            OnPropertyChanged(nameof(IsSourceAuthenticated));
            OnPropertyChanged(nameof(SourceAccountDisplay));
        }
        else
        {
            _destAbout = about;
            OnPropertyChanged(nameof(IsDestAuthenticated));
            OnPropertyChanged(nameof(DestAccountDisplay));
        }

        OnPropertyChanged(nameof(AccountWarningText));
        RaiseAllCommandCanExecute();
    }

    private void ApplyResolvedFolder(AccountRole role, ResolvedFolderInfo resolved, bool invalidateScanIfChanged = true)
    {
        var changed = false;
        if (role == AccountRole.Source)
        {
            changed = !string.Equals(_resolvedSourceFolder?.Id, resolved.Id, StringComparison.Ordinal);
            _resolvedSourceFolder = resolved;
            _sourceFolderInput = resolved.Id;
            OnPropertyChanged(nameof(SourceFolderInput));
            OnPropertyChanged(nameof(SourceFolderResolvedName));
            OnPropertyChanged(nameof(SourceFolderResolvedPath));
            if (!_suppressSettingsSave)
            {
                if (IsLocalFolderMode)
                {
                    SaveUpdatedSettings(s => s with
                    {
                        LastLocalSourceFolderPath = resolved.Id,
                        LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                }
                else
                {
                    SaveUpdatedSettings(s => s with
                    {
                        LastSourceFolderId = resolved.Id,
                        LastSourceFolderName = resolved.Name,
                        LastSourceFolderPath = resolved.FullPath,
                        LastSourceAccountEmail = _sourceAbout?.EmailAddress,
                        LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                }
            }
        }
        else
        {
            changed = !string.Equals(_resolvedDestFolder?.Id, resolved.Id, StringComparison.Ordinal);
            _resolvedDestFolder = resolved;
            _destFolderInput = resolved.Id;
            OnPropertyChanged(nameof(DestFolderInput));
            OnPropertyChanged(nameof(DestFolderResolvedName));
            OnPropertyChanged(nameof(DestFolderResolvedPath));
            if (!_suppressSettingsSave)
            {
                if (IsLocalFolderMode)
                {
                    SaveUpdatedSettings(s => s with
                    {
                        LastLocalDestFolderPath = resolved.Id,
                        LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                }
                else
                {
                    SaveUpdatedSettings(s => s with
                    {
                        LastDestFolderId = resolved.Id,
                        LastDestFolderName = resolved.Name,
                        LastDestFolderPath = resolved.FullPath,
                        LastDestAccountEmail = _destAbout?.EmailAddress,
                        LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                }
            }
        }

        if (changed && invalidateScanIfChanged)
        {
            InvalidateScanSummary();
        }

        RaiseAllCommandCanExecute();
    }

    private void RestoreLastConfiguredFoldersFromSettings()
    {
        var s = _settingsService.Load();

        if (!string.IsNullOrWhiteSpace(s.LastTempFolderPath) &&
            (_latestPersistedJob is null ||
             (s.LastTempFolderUpdatedAtUtc.HasValue && s.LastTempFolderUpdatedAtUtc.Value > _latestPersistedJob.UpdatedAtUtc)))
        {
            TempFolderPath = s.LastTempFolderPath;
        }

        var preferSavedFolders = _latestPersistedJob is null ||
            (s.LastFolderUpdatedAtUtc.HasValue && s.LastFolderUpdatedAtUtc.Value > _latestPersistedJob.UpdatedAtUtc);

        if (!preferSavedFolders)
        {
            return;
        }

        var prevJobSourceId = _latestPersistedJob?.SourceFolderId;
        var prevJobDestId = _latestPersistedJob?.DestParentId;
        var restoredDiffersFromJob = false;

        if (IsLocalFolderMode)
        {
            if (!string.IsNullOrWhiteSpace(s.LastLocalSourceFolderPath) &&
                Directory.Exists(s.LastLocalSourceFolderPath) &&
                EffectiveSourceMount is not null &&
                IsLocalSubOrEqual(s.LastLocalSourceFolderPath, EffectiveSourceMount.MyDriveRootPath))
            {
                var (srcName, srcFullPath) = BuildLocalDisplayNameAndPath(s.LastLocalSourceFolderPath, EffectiveSourceMount);
                _resolvedSourceFolder = new ResolvedFolderInfo(
                    s.LastLocalSourceFolderPath,
                    srcName,
                    srcFullPath,
                    new DriveFileMetadata { Id = s.LastLocalSourceFolderPath, Name = srcName, MimeType = DriveFileMetadata.FolderMimeType });
                _sourceFolderInput = s.LastLocalSourceFolderPath;
                OnPropertyChanged(nameof(SourceFolderInput));
                OnPropertyChanged(nameof(SourceFolderResolvedName));
                OnPropertyChanged(nameof(SourceFolderResolvedPath));

                if (_latestPersistedJob is not null && !string.Equals(prevJobSourceId, s.LastLocalSourceFolderPath, StringComparison.OrdinalIgnoreCase))
                {
                    restoredDiffersFromJob = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(s.LastLocalDestFolderPath) &&
                Directory.Exists(s.LastLocalDestFolderPath) &&
                EffectiveDestMount is not null &&
                IsLocalSubOrEqual(s.LastLocalDestFolderPath, EffectiveDestMount.MyDriveRootPath))
            {
                var (dstName, dstFullPath) = BuildLocalDisplayNameAndPath(s.LastLocalDestFolderPath, EffectiveDestMount);
                _resolvedDestFolder = new ResolvedFolderInfo(
                    s.LastLocalDestFolderPath,
                    dstName,
                    dstFullPath,
                    new DriveFileMetadata { Id = s.LastLocalDestFolderPath, Name = dstName, MimeType = DriveFileMetadata.FolderMimeType });
                _destFolderInput = s.LastLocalDestFolderPath;
                OnPropertyChanged(nameof(DestFolderInput));
                OnPropertyChanged(nameof(DestFolderResolvedName));
                OnPropertyChanged(nameof(DestFolderResolvedPath));

                if (_latestPersistedJob is not null && !string.Equals(prevJobDestId, s.LastLocalDestFolderPath, StringComparison.OrdinalIgnoreCase))
                {
                    restoredDiffersFromJob = true;
                }
            }
        }
        else
        {
            if (IsSourceAuthenticated &&
                !string.IsNullOrWhiteSpace(s.LastSourceFolderId) &&
                (string.IsNullOrWhiteSpace(s.LastSourceAccountEmail) ||
                 string.Equals(_sourceAbout?.EmailAddress, s.LastSourceAccountEmail, StringComparison.OrdinalIgnoreCase)))
            {
                var restoredName = !string.IsNullOrWhiteSpace(s.LastSourceFolderName) ? s.LastSourceFolderName : s.LastSourceFolderId;
                var restoredPath = !string.IsNullOrWhiteSpace(s.LastSourceFolderPath) ? s.LastSourceFolderPath : restoredName;
                _resolvedSourceFolder = new ResolvedFolderInfo(
                    s.LastSourceFolderId,
                    restoredName,
                    restoredPath,
                    new DriveFileMetadata { Id = s.LastSourceFolderId, Name = restoredName, MimeType = DriveFileMetadata.FolderMimeType });
                _sourceFolderInput = s.LastSourceFolderId;
                OnPropertyChanged(nameof(SourceFolderInput));
                OnPropertyChanged(nameof(SourceFolderResolvedName));
                OnPropertyChanged(nameof(SourceFolderResolvedPath));

                if (_latestPersistedJob is not null && !string.Equals(prevJobSourceId, s.LastSourceFolderId, StringComparison.Ordinal))
                {
                    restoredDiffersFromJob = true;
                }
            }

            if (IsDestAuthenticated &&
                !string.IsNullOrWhiteSpace(s.LastDestFolderId) &&
                (string.IsNullOrWhiteSpace(s.LastDestAccountEmail) ||
                 string.Equals(_destAbout?.EmailAddress, s.LastDestAccountEmail, StringComparison.OrdinalIgnoreCase)))
            {
                var restoredName = !string.IsNullOrWhiteSpace(s.LastDestFolderName) ? s.LastDestFolderName : s.LastDestFolderId;
                var restoredPath = !string.IsNullOrWhiteSpace(s.LastDestFolderPath) ? s.LastDestFolderPath : restoredName;
                _resolvedDestFolder = new ResolvedFolderInfo(
                    s.LastDestFolderId,
                    restoredName,
                    restoredPath,
                    new DriveFileMetadata { Id = s.LastDestFolderId, Name = restoredName, MimeType = DriveFileMetadata.FolderMimeType });
                _destFolderInput = s.LastDestFolderId;
                OnPropertyChanged(nameof(DestFolderInput));
                OnPropertyChanged(nameof(DestFolderResolvedName));
                OnPropertyChanged(nameof(DestFolderResolvedPath));

                if (_latestPersistedJob is not null && !string.Equals(prevJobDestId, s.LastDestFolderId, StringComparison.Ordinal))
                {
                    restoredDiffersFromJob = true;
                }
            }
        }

        if (_latestPersistedJob is not null && restoredDiffersFromJob)
        {
            _lastScanSummary = null;
            _lastTransferResult = null;
            _latestPersistedJob = null;
            ResetProgressCounters(0, 0, 0, 0);
            ClearLongTransferWarning();
            ScanTargetFolderName = UiStrings.ScanNotAvailable;
            ScanFolderCountText = UiStrings.ScanNotAvailable;
            ScanBinaryFileCountText = UiStrings.ScanNotAvailable;
            ScanTotalItemCountText = UiStrings.ScanNotAvailable;
            ScanTotalBytesText = UiStrings.ScanNotAvailable;
            ScanHoldCountText = UiStrings.ScanNotAvailable;
            HasSpecialScanBreakdown = false;
            SpecialScanBreakdownText = string.Empty;
            ScanStatusText = UiStrings.ScanStatusNotScanned;
            ScanStatusKind = ScanStatusKind.NotScanned;
            SetProcessState(ProcessStateVisualKind.Normal, UiStrings.ProcessStateWaitingScan);
        }
    }

    private void TryRestoreSavedFolderForRoleIfUnresolved(AccountRole role)
    {
        var s = _settingsService.Load();
        var previousSuppress = _suppressSettingsSave;
        _suppressSettingsSave = true;
        try
        {
            if (role == AccountRole.Source &&
                _resolvedSourceFolder is null &&
                IsSourceAuthenticated &&
                !string.IsNullOrWhiteSpace(s.LastSourceFolderId) &&
                (string.IsNullOrWhiteSpace(s.LastSourceAccountEmail) ||
                 string.Equals(_sourceAbout?.EmailAddress, s.LastSourceAccountEmail, StringComparison.OrdinalIgnoreCase)))
            {
                var name = !string.IsNullOrWhiteSpace(s.LastSourceFolderName) ? s.LastSourceFolderName : s.LastSourceFolderId;
                var path = !string.IsNullOrWhiteSpace(s.LastSourceFolderPath) ? s.LastSourceFolderPath : name;
                _resolvedSourceFolder = new ResolvedFolderInfo(
                    s.LastSourceFolderId,
                    name,
                    path,
                    new DriveFileMetadata { Id = s.LastSourceFolderId, Name = name, MimeType = DriveFileMetadata.FolderMimeType });
                _sourceFolderInput = s.LastSourceFolderId;
                OnPropertyChanged(nameof(SourceFolderInput));
                OnPropertyChanged(nameof(SourceFolderResolvedName));
                OnPropertyChanged(nameof(SourceFolderResolvedPath));
            }
            else if (role == AccountRole.Destination &&
                     _resolvedDestFolder is null &&
                     IsDestAuthenticated &&
                     !string.IsNullOrWhiteSpace(s.LastDestFolderId) &&
                     (string.IsNullOrWhiteSpace(s.LastDestAccountEmail) ||
                      string.Equals(_destAbout?.EmailAddress, s.LastDestAccountEmail, StringComparison.OrdinalIgnoreCase)))
            {
                var name = !string.IsNullOrWhiteSpace(s.LastDestFolderName) ? s.LastDestFolderName : s.LastDestFolderId;
                var path = !string.IsNullOrWhiteSpace(s.LastDestFolderPath) ? s.LastDestFolderPath : name;
                _resolvedDestFolder = new ResolvedFolderInfo(
                    s.LastDestFolderId,
                    name,
                    path,
                    new DriveFileMetadata { Id = s.LastDestFolderId, Name = name, MimeType = DriveFileMetadata.FolderMimeType });
                _destFolderInput = s.LastDestFolderId;
                OnPropertyChanged(nameof(DestFolderInput));
                OnPropertyChanged(nameof(DestFolderResolvedName));
                OnPropertyChanged(nameof(DestFolderResolvedPath));
            }
        }
        finally
        {
            _suppressSettingsSave = previousSuppress;
        }

        RaiseAllCommandCanExecute();
    }

    private void SaveUpdatedSettings(Func<AppUiSettings, AppUiSettings> updater)
    {
        try
        {
            var current = _settingsService.Load();
            _settingsService.Save(updater(current));
        }
        catch
        {
            // Best-effort UI settings persistence
        }
    }

    private void ResetTransferProgressForNewScan()
    {
        Interlocked.Increment(ref _operationGeneration);
        _lastScanSummary = null;
        _lastTransferResult = null;
        _latestPersistedJob = null;

        ResetProgressCounters(0, 0, 0, 0);
        ClearLongTransferWarning();
        ScanTargetFolderName = _resolvedSourceFolder?.Name ?? UiStrings.ScanNotAvailable;
        ScanFolderCountText = UiStrings.ScanNotAvailable;
        ScanBinaryFileCountText = UiStrings.ScanNotAvailable;
        ScanTotalItemCountText = UiStrings.ScanNotAvailable;
        ScanTotalBytesText = UiStrings.ScanNotAvailable;
        ScanHoldCountText = UiStrings.ScanNotAvailable;
        HasSpecialScanBreakdown = false;
        SpecialScanBreakdownText = string.Empty;
        ScanStatusText = UiStrings.ScanStatusScanning;
        ScanStatusKind = ScanStatusKind.Scanning;
        RaiseAllCommandCanExecute();
    }

    private void ApplyScanSummarySuccess(ScanSummary summary)
    {
        var totalItems = summary.Items.Count;
        var totalBytes = summary.TotalBinaryBytes;
        var waitingFiles = summary.TotalBinaryFileCount;
        var breakdown = summary.EffectiveBreakdown;

        ApplyScanPanelValues(
            summary.SourceRoot.Name,
            summary.TotalFolderCount,
            summary.TotalBinaryFileCount,
            totalItems,
            totalBytes,
            summary.TotalHoldCount,
            UiStrings.ScanStatusCompleted,
            ScanStatusKind.Completed,
            breakdown);

        ResetProgressCounters(totalItems, totalBytes, summary.TotalHoldCount, waitingFiles);
    }

    private void ApplyScanFailureState()
    {
        ScanTargetFolderName = _resolvedSourceFolder?.Name ?? UiStrings.ScanNotAvailable;
        ScanFolderCountText = UiStrings.ScanNotAvailable;
        ScanBinaryFileCountText = UiStrings.ScanNotAvailable;
        ScanTotalItemCountText = UiStrings.ScanNotAvailable;
        ScanTotalBytesText = UiStrings.ScanNotAvailable;
        ScanHoldCountText = UiStrings.ScanNotAvailable;
        HasSpecialScanBreakdown = false;
        SpecialScanBreakdownText = string.Empty;
        ScanStatusText = UiStrings.ScanStatusFailed;
        ScanStatusKind = ScanStatusKind.Failed;
        CurrentFileName = UiStrings.ValueUnprocessed;
        CurrentRelativePath = UiStrings.ValueUnprocessed;
    }

    private void ApplyScanCancelledState()
    {
        ScanTargetFolderName = _resolvedSourceFolder?.Name ?? UiStrings.ScanNotAvailable;
        ScanFolderCountText = UiStrings.ScanNotAvailable;
        ScanBinaryFileCountText = UiStrings.ScanNotAvailable;
        ScanTotalItemCountText = UiStrings.ScanNotAvailable;
        ScanTotalBytesText = UiStrings.ScanNotAvailable;
        ScanHoldCountText = UiStrings.ScanNotAvailable;
        HasSpecialScanBreakdown = false;
        SpecialScanBreakdownText = string.Empty;
        ScanStatusText = UiStrings.ScanStatusCancelled;
        ScanStatusKind = ScanStatusKind.NotScanned;
        CurrentFileName = UiStrings.ValueUnprocessed;
        CurrentRelativePath = UiStrings.ValueUnprocessed;
        SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateWaitingScan, UiStrings.StatusScanCancelled);
    }

    private void InvalidateScanSummary()
    {
        var hadScanOrJob = _lastScanSummary is not null || _lastTransferResult is not null || ScanStatusKind == ScanStatusKind.Completed;
        _lastScanSummary = null;
        if (!hadScanOrJob)
        {
            return;
        }

        _lastTransferResult = null;
        _latestPersistedJob = null;
        ResetProgressCounters(0, 0, 0, 0);
        ClearLongTransferWarning();
        ScanStatusText = UiStrings.ScanStatusRescanRequired;
        ScanStatusKind = ScanStatusKind.RescanRequired;
        SetProcessState(ProcessStateVisualKind.Warning, UiStrings.ProcessStateRescanRequired);
    }

    internal Func<CancellationToken, Task<HistoricalTransferStats?>>? HistoricalStatsOverrideForTests { get; set; }

    internal void SetProcessState(ProcessStateVisualKind kind, string processStateText, string? detailText = null)
    {
        ProcessStateKind = kind;
        CurrentProcessStateText = processStateText;

        var trimmedDetail = string.IsNullOrWhiteSpace(detailText) ? string.Empty : detailText.Trim();
        if (string.Equals(trimmedDetail, processStateText, StringComparison.Ordinal))
        {
            trimmedDetail = string.Empty;
        }

        StatusDetailText = trimmedDetail;
        StatusMessage = string.IsNullOrEmpty(trimmedDetail) ? processStateText : trimmedDetail;
    }

    private async Task<HistoricalTransferStats?> LoadHistoricalTransferStatsSafeAsync()
    {
        try
        {
            if (HistoricalStatsOverrideForTests is not null)
            {
                return await HistoricalStatsOverrideForTests(CancellationToken.None).ConfigureAwait(true);
            }

            return await _repository.GetHistoricalTransferStatsAsync().ConfigureAwait(true);
        }
        catch
        {
            return null;
        }
    }

    private void UpdatePreTransferEstimate(ScanSummary summary, int dlParallelism, int ulParallelism, int verParallelism)
    {
        var estimate = TransferDurationEstimator.EstimatePreTransfer(summary, _cachedHistoricalStats, dlParallelism, ulParallelism, verParallelism);
        _lastPreTransferEstimate = estimate;
        ApplyPreStartWarningLatch(estimate);
    }

    private void ApplyPreStartWarningLatch(DurationEstimateResult estimate)
    {
        if (estimate.IsLongTransfer && estimate.EstimatedDuration.HasValue)
        {
            _isLongTransferWarningLatched = true;
            IsLongTransferWarningVisible = true;
            EstimatedDurationHintText = UiStrings.Format(
                UiStrings.MainEstimatedDurationFormat,
                ByteSizeFormatter.FormatDuration(estimate.EstimatedDuration.Value));
        }
        else
        {
            _isLongTransferWarningLatched = false;
            IsLongTransferWarningVisible = false;
            EstimatedDurationHintText = string.Empty;
        }
    }

    private void UpdateDynamicLongTransferWarning(TimeSpan? remaining)
    {
        if (TransferDurationEstimator.EvaluateRemainingTime(remaining))
        {
            _consecutiveLongTransferHits++;
            if (_consecutiveLongTransferHits >= 2)
            {
                _isLongTransferWarningLatched = true;
                IsLongTransferWarningVisible = true;
            }

            if (IsLongTransferWarningVisible && remaining.HasValue)
            {
                EstimatedDurationHintText = UiStrings.Format(
                    UiStrings.MainEstimatedDurationFormat,
                    ByteSizeFormatter.FormatDuration(remaining.Value));
            }
        }
        else
        {
            _consecutiveLongTransferHits = 0;
            if (_isLongTransferWarningLatched && remaining.HasValue)
            {
                EstimatedDurationHintText = UiStrings.Format(
                    UiStrings.MainEstimatedDurationFormat,
                    ByteSizeFormatter.FormatDuration(remaining.Value));
            }
        }
    }

    private void ClearLongTransferWarning()
    {
        _consecutiveLongTransferHits = 0;
        _isLongTransferWarningLatched = false;
        IsLongTransferWarningVisible = false;
        EstimatedDurationHintText = string.Empty;
    }

    private void ApplyScanPanelValues(
        string targetFolderName,
        int folderCount,
        int binaryFileCount,
        int totalItemCount,
        long totalBytes,
        int holdCount,
        string statusText,
        ScanStatusKind statusKind,
        ScanCategoryBreakdown? breakdown = null)
    {
        var subfolderCount = breakdown?.SubfolderCount ?? Math.Max(0, folderCount - 1);
        ScanTargetFolderName = string.IsNullOrWhiteSpace(targetFolderName) ? UiStrings.ScanNotAvailable : targetFolderName;
        ScanFolderCountText = UiStrings.Format(UiStrings.ScanFolderWithSubCountFormat, folderCount, subfolderCount);
        ScanBinaryFileCountText = UiStrings.Format(UiStrings.ScanCountFormat, binaryFileCount);
        ScanTotalItemCountText = UiStrings.Format(UiStrings.ScanTotalCountFormat, totalItemCount);
        ScanTotalBytesText = ByteSizeFormatter.FormatDecimal(totalBytes);
        ScanHoldCountText = UiStrings.Format(UiStrings.ScanCountFormat, holdCount);
        ScanStatusText = statusText;
        ScanStatusKind = statusKind;

        if (breakdown is not null)
        {
            var otherRestricted = breakdown.DownloadRestrictedCount + breakdown.UnknownSizeCount + breakdown.OtherSpecialCount;
            if (breakdown.GoogleWorkspaceCount > 0 || breakdown.ShortcutCount > 0 || otherRestricted > 0 || breakdown.ScanFailedCount > 0)
            {
                HasSpecialScanBreakdown = true;
                SpecialScanBreakdownText = UiStrings.Format(
                    UiStrings.ScanSpecialBreakdownFormat,
                    breakdown.GoogleWorkspaceCount,
                    breakdown.ShortcutCount,
                    otherRestricted,
                    breakdown.ScanFailedCount);
                return;
            }
        }

        HasSpecialScanBreakdown = false;
        SpecialScanBreakdownText = string.Empty;
    }

    private void ResetProgressCounters(int totalItems, long totalBytes, int holdCount, int waitingFiles)
    {
        DownloadProgressPercent = 0;
        UploadProgressPercent = 0;
        VerifyProgressPercent = 0;
        OverallProgressPercent = 0;
        ByteProgressPercent = 0;

        ProcessedCountText = UiStrings.Format(UiStrings.CountPairFormat, 0, totalItems);
        ItemProgressText = UiStrings.Format(UiStrings.ItemProgressFormat, 0, totalItems, 0.0);
        ByteProgressText = UiStrings.Format(
            UiStrings.ByteProgressFormat,
            ByteSizeFormatter.FormatDecimal(0),
            ByteSizeFormatter.FormatDecimal(totalBytes),
            0.0);

        VerifiedCountText = "0";
        FailedCountText = "0";
        OnHoldCountText = holdCount.ToString(CultureInfo.CurrentUICulture);

        DownloadSpeedText = UiStrings.ValueUnmeasured;
        UploadSpeedText = UiStrings.ValueUnmeasured;
        VerifySpeedText = UiStrings.ValueUnmeasured;
        EffectiveSpeedText = UiStrings.ValueUnmeasured;
        SpeedText = UiStrings.ValueUnmeasured;
        ElapsedText = ByteSizeFormatter.FormatDuration(TimeSpan.Zero);
        EtaText = UiStrings.ValueUnmeasured;
        ActiveWaitingText = UiStrings.Format(UiStrings.ActiveWaitingFormat, 0, waitingFiles);
        ActiveTransfers.Clear();
        CurrentFileName = UiStrings.ValueUnprocessed;
        CurrentRelativePath = UiStrings.ValueUnprocessed;
    }

    private IGoogleDriveClient CreateDriveClient(AccountRole role)
    {
        if (IsLocalFolderMode)
        {
            var mount = role == AccountRole.Source ? EffectiveSourceMount : EffectiveDestMount;
            return new LocalFileSystemDriveClient(
                cacheReadHashes: role == AccountRole.Source,
                rootDirectoryPath: mount?.MyDriveRootPath);
        }

        return new GoogleDriveApiClient(role, _oauthService, _driveHttpClient, _driveEndpoints, _clientConfig);
    }

    private void SwitchBackendMode(TransferBackendMode targetMode)
    {
        if (IsBusy || _backendMode == targetMode)
        {
            return;
        }

        _backendMode = targetMode;
        SaveUpdatedSettings(s => s with
        {
            BackendMode = targetMode,
            HasExplicitBackendModePreference = true
        });

        var prevSuppress = _suppressSettingsSave;
        _suppressSettingsSave = true;
        try
        {
            _resolvedSourceFolder = null;
            _resolvedDestFolder = null;
            _sourceFolderInput = string.Empty;
            _destFolderInput = string.Empty;
            OnPropertyChanged(nameof(SourceFolderInput));
            OnPropertyChanged(nameof(SourceFolderResolvedName));
            OnPropertyChanged(nameof(SourceFolderResolvedPath));
            OnPropertyChanged(nameof(DestFolderInput));
            OnPropertyChanged(nameof(DestFolderResolvedName));
            OnPropertyChanged(nameof(DestFolderResolvedPath));

            InvalidateScanSummary();
            if (targetMode == TransferBackendMode.LocalFolder)
            {
                RefreshMountedDrives(preserveCurrentSelectionOnly: true);
            }

            RestoreLastConfiguredFoldersFromSettings();
        }
        finally
        {
            _suppressSettingsSave = prevSuppress;
        }

        OnPropertyChanged(nameof(BackendMode));
        OnPropertyChanged(nameof(IsLocalFolderMode));
        OnPropertyChanged(nameof(IsOAuthModeEnabled));
        OnPropertyChanged(nameof(AppSubtitleText));
        OnPropertyChanged(nameof(SectionFoldersHeaderText));
        OnPropertyChanged(nameof(SourceFolderLabelText));
        OnPropertyChanged(nameof(DestFolderLabelText));
        OnPropertyChanged(nameof(BrowseFolderButtonText));
        OnPropertyChanged(nameof(DesktopMountWarningText));
        RaiseAllCommandCanExecute();

        if (targetMode == TransferBackendMode.GoogleDriveOAuth)
        {
            _ = RefreshOAuthStateSafeAsync();
        }
    }

    private void RefreshMountedDrives(bool preserveCurrentSelectionOnly)
    {
        _isDesktopDriveInstalled = _desktopDetector.IsGoogleDriveDesktopInstalled(out _);
        var detected = _desktopDetector.DetectMountedGoogleDrives();
        _detectedMountCount = detected.Count;

        var settings = _settingsService.Load();
        var prevSourcePath = EffectiveSourceMount?.MyDriveRootPath;
        var prevDestPath = EffectiveDestMount?.MyDriveRootPath;

        _suppressMountSideEffects = true;
        try
        {
            RebuildMountOptions(SourceMountOptions, detected);
            RebuildMountOptions(DestMountOptions, detected);

            MountedGoogleDriveInfo? nextSource = null;
            if (!string.IsNullOrWhiteSpace(prevSourcePath))
            {
                nextSource = SourceMountOptions.FirstOrDefault(m =>
                    !m.IsUnselected && AreSameLocalPaths(m.MyDriveRootPath, prevSourcePath));
            }
            if (nextSource is null &&
                !preserveCurrentSelectionOnly &&
                !string.IsNullOrWhiteSpace(settings.LastLocalSourceMountPath))
            {
                nextSource = SourceMountOptions.FirstOrDefault(m =>
                    !m.IsUnselected && AreSameLocalPaths(m.MyDriveRootPath, settings.LastLocalSourceMountPath));
            }
            nextSource ??= SourceMountOptions[0];

            MountedGoogleDriveInfo? nextDest = null;
            if (!string.IsNullOrWhiteSpace(prevDestPath))
            {
                nextDest = DestMountOptions.FirstOrDefault(m =>
                    !m.IsUnselected && AreSameLocalPaths(m.MyDriveRootPath, prevDestPath));
            }
            if (nextDest is null &&
                !preserveCurrentSelectionOnly &&
                !string.IsNullOrWhiteSpace(settings.LastLocalDestMountPath))
            {
                nextDest = DestMountOptions.FirstOrDefault(m =>
                    !m.IsUnselected && AreSameLocalPaths(m.MyDriveRootPath, settings.LastLocalDestMountPath));
            }
            nextDest ??= DestMountOptions[0];

            SelectedSourceMount = nextSource;
            SelectedDestMount = nextDest;

            if (_resolvedSourceFolder is not null &&
                (EffectiveSourceMount is null || !IsLocalSubOrEqual(_resolvedSourceFolder.Id, EffectiveSourceMount.MyDriveRootPath)))
            {
                _resolvedSourceFolder = null;
                _sourceFolderInput = string.Empty;
                OnPropertyChanged(nameof(SourceFolderInput));
                OnPropertyChanged(nameof(SourceFolderResolvedName));
                OnPropertyChanged(nameof(SourceFolderResolvedPath));
                InvalidateScanSummary();
            }

            if (_resolvedDestFolder is not null &&
                (EffectiveDestMount is null || !IsLocalSubOrEqual(_resolvedDestFolder.Id, EffectiveDestMount.MyDriveRootPath)))
            {
                _resolvedDestFolder = null;
                _destFolderInput = string.Empty;
                OnPropertyChanged(nameof(DestFolderInput));
                OnPropertyChanged(nameof(DestFolderResolvedName));
                OnPropertyChanged(nameof(DestFolderResolvedPath));
                InvalidateScanSummary();
            }
        }
        finally
        {
            _suppressMountSideEffects = false;
        }

        if (_detectedMountCount >= 2)
        {
            DesktopConnectionStatusText = UiStrings.Format(UiStrings.DesktopStatusTwoOrMoreFormat, _detectedMountCount);
        }
        else if (_detectedMountCount == 1)
        {
            DesktopConnectionStatusText = UiStrings.DesktopStatusSingleDrive;
        }
        else if (_isDesktopDriveInstalled)
        {
            DesktopConnectionStatusText = UiStrings.DesktopStatusInstalledNoDrives;
        }
        else
        {
            DesktopConnectionStatusText = UiStrings.DesktopStatusNotInstalledFallback;
        }

        OnPropertyChanged(nameof(IsDesktopDriveAvailable));
        OnPropertyChanged(nameof(DesktopMountWarningText));
        RaiseAllCommandCanExecute();
    }

    private static void RebuildMountOptions(
        ObservableCollection<MountedGoogleDriveInfo> target,
        IReadOnlyList<MountedGoogleDriveInfo> detected)
    {
        target.Clear();
        target.Add(MountedGoogleDriveInfo.CreateUnselected(UiStrings.AccountNotSelected));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in detected)
        {
            if (item.IsUnselected || string.IsNullOrWhiteSpace(item.MyDriveRootPath))
            {
                continue;
            }

            if (seen.Add(TrimTrailingSeparatorExceptRoot(item.MyDriveRootPath)))
            {
                target.Add(item);
            }
        }
    }

    private void SwapMounts()
    {
        if (!IsIdle)
        {
            return;
        }

        var oldSource = EffectiveSourceMount;
        var oldDest = EffectiveDestMount;
        if (oldSource is null && oldDest is null)
        {
            return;
        }

        var newSource = oldDest is null
            ? SourceMountOptions.FirstOrDefault(m => m.IsUnselected)
            : SourceMountOptions.FirstOrDefault(m => !m.IsUnselected && AreSameLocalPaths(m.MyDriveRootPath, oldDest.MyDriveRootPath))
              ?? SourceMountOptions.FirstOrDefault(m => m.IsUnselected);

        var newDest = oldSource is null
            ? DestMountOptions.FirstOrDefault(m => m.IsUnselected)
            : DestMountOptions.FirstOrDefault(m => !m.IsUnselected && AreSameLocalPaths(m.MyDriveRootPath, oldSource.MyDriveRootPath))
              ?? DestMountOptions.FirstOrDefault(m => m.IsUnselected);

        SelectedSourceMount = newSource;
        SelectedDestMount = newDest;
    }

    private void AddGoogleDriveAccount()
    {
        if (!_desktopDetector.TryLaunchGoogleDriveDesktop())
        {
            _dialogService.ShowError(UiStrings.DesktopErrorNotInstalled);
            return;
        }

        RefreshMountedDrives(preserveCurrentSelectionOnly: true);
    }

    private void SelectCustomMount(AccountRole role)
    {
        var currentMount = role == AccountRole.Source ? EffectiveSourceMount : EffectiveDestMount;
        var title = role == AccountRole.Source
            ? UiStrings.DialogSelectCustomMountSourceTitle
            : UiStrings.DialogSelectCustomMountDestTitle;
        var selectedPath = _dialogService.SelectLocalFolder(currentMount?.MyDriveRootPath, title);
        if (string.IsNullOrWhiteSpace(selectedPath) || !Directory.Exists(selectedPath))
        {
            return;
        }

        var customMount = GoogleDriveDesktopDetector.CreateCustomFolderMount(selectedPath);
        var options = role == AccountRole.Source ? SourceMountOptions : DestMountOptions;
        var existing = options.FirstOrDefault(m => AreSameLocalPaths(m.MyDriveRootPath, customMount.MyDriveRootPath));
        if (existing is null)
        {
            options.Add(customMount);
            existing = customMount;
        }

        if (role == AccountRole.Source)
        {
            SelectedSourceMount = existing;
        }
        else
        {
            SelectedDestMount = existing;
        }
    }

    private static (string Name, string FullPath) BuildLocalDisplayNameAndPath(string folderPath, MountedGoogleDriveInfo? mount)
    {
        if (mount is not null && !mount.IsCustomFolder && IsLocalSubOrEqual(folderPath, mount.MyDriveRootPath))
        {
            if (AreSameLocalPaths(folderPath, mount.MyDriveRootPath))
            {
                return (CoreStrings.MyDriveRootName, CoreStrings.MyDriveRootName);
            }

            var relSegments = Path.GetRelativePath(mount.MyDriveRootPath, folderPath)
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var name = relSegments.Length > 0 ? relSegments[^1] : GetLocalDisplayName(folderPath);
            var fullPath = string.Join(" / ", new[] { CoreStrings.MyDriveRootName }.Concat(relSegments));
            return (name, fullPath);
        }

        var fallbackName = GetLocalDisplayName(folderPath);
        return (fallbackName, folderPath);
    }

    private static bool IsLocalSubOrEqual(string candidatePath, string rootPath) =>
        AreSameLocalPaths(candidatePath, rootPath) || IsLocalSubPathOf(candidatePath, rootPath);

    private async Task RefreshOAuthStateSafeAsync()
    {
        try
        {
            await RefreshOAuthStateAsync().ConfigureAwait(true);
            var prevSuppress = _suppressSettingsSave;
            _suppressSettingsSave = true;
            try
            {
                TryRestoreSavedFolderForRoleIfUnresolved(AccountRole.Source);
                TryRestoreSavedFolderForRoleIfUnresolved(AccountRole.Destination);
            }
            finally
            {
                _suppressSettingsSave = prevSuppress;
            }

            RaiseAllCommandCanExecute();
        }
        catch
        {
            // Keep UI stable if OAuth store is empty or offline
        }
    }

    private bool ValidateLocalFolderSelfContainment(string sourcePath, string destPath, string tempPath)
    {
        var normalizer = new LocalFileSystemDriveClient();
        string normSrc;
        string normDst;
        try
        {
            normSrc = normalizer.NormalizeFolderPath(sourcePath);
            normDst = normalizer.NormalizeFolderPath(destPath);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(SecretRedactor.RedactException(ex));
            return false;
        }

        if (AreSameLocalPaths(normSrc, normDst))
        {
            _dialogService.ShowError(UiStrings.ErrorLocalSameSourceAndDest);
            return false;
        }

        if (IsLocalSubPathOf(normDst, normSrc))
        {
            _dialogService.ShowError(UiStrings.ErrorLocalDestInsideSource);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(tempPath) && Path.IsPathRooted(tempPath))
        {
            try
            {
                var normTemp = normalizer.NormalizeFolderPath(tempPath);
                if (AreSameLocalPaths(normTemp, normSrc) || IsLocalSubPathOf(normTemp, normSrc))
                {
                    _dialogService.ShowError(UiStrings.ErrorLocalTempInsideSource);
                    return false;
                }
            }
            catch
            {
                // Non-existent or invalid temp path will be caught by TempQuotaManager
            }
        }

        return true;
    }

    private static bool AreSameLocalPaths(string pathA, string pathB)
    {
        var a = TrimTrailingSeparatorExceptRoot(pathA);
        var b = TrimTrailingSeparatorExceptRoot(pathB);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLocalSubPathOf(string candidatePath, string parentPath)
    {
        var candidate = TrimTrailingSeparatorExceptRoot(candidatePath);
        var parent = TrimTrailingSeparatorExceptRoot(parentPath);
        var parentWithSep = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(parentWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimTrailingSeparatorExceptRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        return fullPath.Length > root.Length
            ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : fullPath;
    }

    private static string GetLocalDisplayName(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fileName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(fileName) ? trimmed : fileName;
    }

    private void OpenUserManual()
    {
        var vm = new UserManualViewModel();
        _dialogService.ShowUserManualDialog(vm);
    }

    private void OpenAbout()
    {
        var vm = new AboutViewModel(_appInfoProvider);
        _dialogService.ShowAboutDialog(vm);
    }

    private void RaiseThemeProperties()
    {
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
    }

    private void RaiseAllCommandCanExecute()
    {
        ((AsyncRelayCommand)ConfigureOAuthCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)AuthenticateSourceCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ReauthSourceCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)DisconnectSourceCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)AuthenticateDestCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ReauthDestCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)DisconnectDestCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ResolveSourceFolderCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)BrowseSourceFolderCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ResolveDestFolderCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)BrowseDestFolderCommand).RaiseCanExecuteChanged();
        ((RelayCommand)BrowseTempFolderCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ScanCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)StartCommand).RaiseCanExecuteChanged();
        ((RelayCommand)PauseCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ResumeCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CancelCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)RetryFailedCommand).RaiseCanExecuteChanged();
        ((RelayCommand)OpenLogsCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ExportCsvCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)CompareStructureCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)CompareDrivesCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SetLocalFolderModeCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SetOAuthModeCommand).RaiseCanExecuteChanged();
        ((RelayCommand)AddGoogleDriveAccountCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SwapMountsCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RefreshMountedDrivesCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SelectCustomSourceMountCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SelectCustomDestMountCommand).RaiseCanExecuteChanged();
    }
}
