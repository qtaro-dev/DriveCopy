using System.IO;
using System.Windows;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.App.Views;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Security;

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
            settingsService: settingsService);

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
