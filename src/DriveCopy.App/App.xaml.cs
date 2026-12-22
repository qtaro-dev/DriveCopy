using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.App.Views;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Security;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;

namespace DriveCopy.App;

public partial class App : Application
{
    private ThemeService? _themeService;
    private CrashLogService? _crashLogService;
    private MainViewModel? _mainViewModel;
    private bool _isSmokeTest;
    private int _fatalHandled;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _isSmokeTest = e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase);

        string? dataDir = ParseArgValue(e.Args, "--data-dir=");
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = Path.GetFullPath(dataDir);
            Directory.CreateDirectory(dataDir);
        }

        string? logsDir = dataDir is not null ? Path.Combine(dataDir, "logs") : null;
        _crashLogService = new CrashLogService(logsDir, typeof(App).Assembly);
        AsyncRelayCommand.DefaultCrashLogger = _crashLogService;

        RegisterGlobalExceptionHandlers();

        IAppSettingsService settingsService = dataDir is not null
            ? new AppSettingsService(Path.Combine(dataDir, "ui-settings.json"))
            : new AppSettingsService();
        _themeService = new ThemeService(settingsService, new WindowsSystemThemeDetector());

        _themeService.Initialize();

        var smokeThemeArg = e.Args.FirstOrDefault(a => a.StartsWith("--smoke-theme=", StringComparison.OrdinalIgnoreCase));
        if (smokeThemeArg is not null)
        {
            var modeText = smokeThemeArg["--smoke-theme=".Length..];
            if (Enum.TryParse<AppThemeMode>(modeText, ignoreCase: true, out var overrideMode))
            {
                _themeService.ApplyTransientOverride(overrideMode);
            }
        }

        ISecretStore? secretStore = dataDir is not null
            ? new DpapiSecretStore(Path.Combine(dataDir, "secrets"))
            : null;

        var excludeSystemFiles = ResolveExcludeSystemFilesArg(e.Args);
        var mediaFilesOnly = e.Args.Contains("--media-only", StringComparer.OrdinalIgnoreCase);
        var verifySha256 = !e.Args.Contains("--no-sha256", StringComparer.OrdinalIgnoreCase);
        var backendModeOverride = ParseBackendModeArg(e.Args);

        if (e.Args.Contains("--compare", StringComparer.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var sourceArg = ParseArgValue(e.Args, "--source=");
            var destArg = ParseArgValue(e.Args, "--dest=");
            var csvArg = ParseArgValue(e.Args, "--csv=");
            var effectiveMode = backendModeOverride ?? TransferBackendMode.GoogleDriveOAuth;

            _ = ExecuteCliCompareAndShutdownAsync(
                sourceArg,
                destArg,
                csvArg,
                new AccountDriveComparisonOptions(excludeSystemFiles, mediaFilesOnly, VerifySha256: verifySha256),
                secretStore ?? new DpapiSecretStore(),
                _crashLogService,
                effectiveMode);
            return;
        }

        SqliteJobRepository? repository = dataDir is not null
            ? new SqliteJobRepository(Path.Combine(dataDir, "drivecopy.db"))
            : null;
        string? defaultTempDir = dataDir is not null
            ? Path.Combine(dataDir, "temp")
            : null;

        var vm = new MainViewModel(
            _themeService,
            new AppInfoProvider(),
            secretStore: secretStore,
            repository: repository,
            crashLogger: _crashLogService,
            defaultTempFolderPath: defaultTempDir,
            settingsService: settingsService,
            backendModeOverride: backendModeOverride)
        {
            DefaultExcludeSystemFiles = excludeSystemFiles,
            DefaultMediaFilesOnly = mediaFilesOnly
        };

        _mainViewModel = vm;
        _crashLogService.SetContextProvider(() => _mainViewModel?.GetCrashExecutionContext());

        var mainWindow = new MainWindow(vm, autoInitialize: !_isSmokeTest, crashLogger: _crashLogService);
        MainWindow = mainWindow;

        if (_isSmokeTest)
        {
            mainWindow.ShowActivated = false;
            mainWindow.Show();
            mainWindow.UpdateLayout();
            mainWindow.Close();
            Shutdown(0);
            return;
        }

        mainWindow.Show();
    }

    private async Task ExecuteCliCompareAndShutdownAsync(
        string? sourceIdOrUrl,
        string? destIdOrUrl,
        string? csvPath,
        AccountDriveComparisonOptions options,
        ISecretStore secretStore,
        CrashLogService? crashLogger,
        TransferBackendMode? backendMode = null)
    {
        var exitCode = 1;
        try
        {
            exitCode = await RunHeadlessCompareAsync(
                sourceIdOrUrl,
                destIdOrUrl,
                csvPath,
                options,
                secretStore,
                OAuthEndpoints.GoogleDefaults,
                DriveEndpoints.GoogleDefaults,
                GoogleDriveApiClient.CreateDefaultHttpClient(),
                Console.Out,
                Console.Error,
                crashLogger,
                CancellationToken.None,
                backendMode).ConfigureAwait(true);
        }
        finally
        {
            Shutdown(exitCode);
        }
    }

    internal static async Task<int> RunHeadlessCompareAsync(
        string? sourceIdOrUrl,
        string? destIdOrUrl,
        string? csvPath,
        AccountDriveComparisonOptions options,
        ISecretStore secretStore,
        OAuthEndpoints oauthEndpoints,
        DriveEndpoints driveEndpoints,
        HttpClient httpClient,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CrashLogService? crashLogger = null,
        CancellationToken cancellationToken = default,
        TransferBackendMode? backendMode = null)
    {
        var useLocal = backendMode == TransferBackendMode.LocalFolder ||
            (backendMode is null &&
             !string.IsNullOrWhiteSpace(sourceIdOrUrl) &&
             !string.IsNullOrWhiteSpace(destIdOrUrl) &&
             Path.IsPathRooted(sourceIdOrUrl.Trim().Trim('"')) &&
             Path.IsPathRooted(destIdOrUrl.Trim().Trim('"')));

        if (string.IsNullOrWhiteSpace(sourceIdOrUrl) || string.IsNullOrWhiteSpace(destIdOrUrl))
        {
            SafeWriteLine(stderr, useLocal ? UiStrings.CliCompareLocalMissingArgs : UiStrings.CliCompareMissingArgs);
            return 1;
        }

        try
        {
            IGoogleDriveClient sourceClient;
            IGoogleDriveClient destClient;

            if (useLocal)
            {
                sourceClient = new LocalFileSystemDriveClient(cacheReadHashes: true);
                destClient = new LocalFileSystemDriveClient(cacheReadHashes: false);
            }
            else
            {
                var oauth = new GoogleOAuthService(secretStore, httpClient, endpoints: oauthEndpoints);
                var clientConfig = await oauth.LoadClientConfigAsync(cancellationToken).ConfigureAwait(false);
                var hasSrc = await oauth.HasSessionAsync(AccountRole.Source, cancellationToken).ConfigureAwait(false);
                var hasDst = await oauth.HasSessionAsync(AccountRole.Destination, cancellationToken).ConfigureAwait(false);

                if (!hasSrc || !hasDst)
                {
                    SafeWriteLine(stderr, UiStrings.CliCompareNotAuthenticated);
                    return 1;
                }

                sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, httpClient, driveEndpoints, clientConfig);
                destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, httpClient, driveEndpoints, clientConfig);
            }

            var report = await AccountDriveComparisonService.CompareAsync(
                sourceClient,
                sourceIdOrUrl,
                destClient,
                destIdOrUrl,
                options,
                progress: null,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(csvPath))
            {
                await AccountDriveComparisonCsvExporter.ExportAsync(csvPath, report, cancellationToken).ConfigureAwait(false);
            }

            SafeWriteLine(
                stdout,
                UiStrings.Format(
                    UiStrings.CliCompareSummaryOutputFormat,
                    report.IsSafeToDeleteSource,
                    report.IsBinaryComplete,
                    report.SourceFileCount,
                    report.DestFileCount,
                    report.MatchedCount,
                    report.MissingCount,
                    report.MismatchCount,
                    report.GoogleNativeSourceOnlyCount,
                    report.ExcludedSystemFileTotalCount,
                    report.ScanErrorCount));

            return report.IsBinaryComplete ? 0 : 2;
        }
        catch (Exception ex)
        {
            crashLogger?.WriteCrashLog("App.RunHeadlessCompareAsync", ex, isTerminating: false);
            SafeWriteLine(stderr, SecretRedactor.RedactException(ex));
            return 1;
        }
    }

    internal static bool ResolveExcludeSystemFilesArg(string[] args)
    {
        if (args.Contains("--include-system-files", StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var explicitVal = ParseArgValue(args, "--exclude-system-files=");
        if (explicitVal is not null && bool.TryParse(explicitVal, out var parsed))
        {
            return parsed;
        }

        return true;
    }

    private static void SafeWriteLine(TextWriter? writer, string text)
    {
        if (writer is null)
        {
            return;
        }

        try
        {
            writer.WriteLine(text);
        }
        catch
        {
            // Ignore detached console handle in WinExe
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UnregisterGlobalExceptionHandlers();
        AsyncRelayCommand.DefaultCrashLogger = null;
        _crashLogService?.SetContextProvider(null);
        _themeService?.Dispose();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void UnregisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string? logPath = null;
        try
        {
            logPath = _crashLogService?.WriteCrashLog(
                "Application.DispatcherUnhandledException",
                e.Exception,
                isTerminating: true,
                faultingThread: Thread.CurrentThread,
                isUiThread: Dispatcher.CheckAccess());
        }
        catch
        {
            // Ignore secondary logging failure during fatal shutdown
        }

        try
        {
            _mainViewModel?.CancelActiveEngineForFatalShutdown();
        }
        catch
        {
            // Best-effort cancellation during fatal shutdown
        }

        if (!_isSmokeTest && Interlocked.Exchange(ref _fatalHandled, 1) == 0)
        {
            try
            {
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    var locationText = !string.IsNullOrWhiteSpace(logPath)
                        ? logPath
                        : _crashLogService?.LogsDirectory ?? string.Empty;
                    var message = string.Format(UiStrings.FatalErrorDialogBodyFormat, locationText);
                    var dialogWin = new MessageDialogWindow(
                        new MessageDialogViewModel(UiStrings.FatalErrorDialogTitle, message, MessageDialogSeverity.Error));
                    if (MainWindow is { IsVisible: true } owner)
                    {
                        dialogWin.Owner = owner;
                    }
                    else
                    {
                        dialogWin.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    }

                    dialogWin.ShowDialog();
                }
            }
            catch
            {
                // Ignore dialog failure during fatal shutdown
            }
        }

        e.Handled = true;
        try
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                Shutdown(1);
            }
        }
        catch
        {
            // Ignore shutdown re-entrancy
        }
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            var ex = e.ExceptionObject as Exception
                ?? new InvalidOperationException(e.ExceptionObject?.ToString() ?? "Unknown unhandled exception");
            _crashLogService?.WriteCrashLog(
                "AppDomain.CurrentDomain.UnhandledException",
                ex,
                isTerminating: e.IsTerminating,
                faultingThread: Thread.CurrentThread,
                isUiThread: Dispatcher.CheckAccess());
        }
        catch
        {
            // Ignore secondary logging failure
        }

        try
        {
            _mainViewModel?.CancelActiveEngineForFatalShutdown();
        }
        catch
        {
            // Best-effort cancellation
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            _crashLogService?.WriteCrashLog(
                "TaskScheduler.UnobservedTaskException",
                e.Exception,
                isTerminating: false,
                faultingThread: Thread.CurrentThread,
                isUiThread: Dispatcher.CheckAccess());
        }
        catch
        {
            // Ignore secondary logging failure
        }

        e.SetObserved();
    }

    internal static TransferBackendMode? ParseBackendModeArg(string[] args)
    {
        var raw = ParseArgValue(args, "--mode=");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (string.Equals(raw, "local", StringComparison.OrdinalIgnoreCase))
        {
            return TransferBackendMode.LocalFolder;
        }

        if (string.Equals(raw, "oauth", StringComparison.OrdinalIgnoreCase))
        {
            return TransferBackendMode.GoogleDriveOAuth;
        }

        return null;
    }

    private static string? ParseArgValue(string[] args, string prefix)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return arg[prefix.Length..].Trim().Trim('"');
            }
        }

        return null;
    }
}
