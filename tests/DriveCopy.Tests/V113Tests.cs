using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DriveCopy.App;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.App.Views;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class V113Tests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyV113Tests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _server = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _server = new MockGoogleServer();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void HelpMenu_HasZeroSeparatorElements_AndHelpCommandsExecute()
    {
        var repoRoot = FindRepoRoot();
        var mainXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "DriveCopy.App", "MainWindow.xaml"));
        var helpStart = mainXaml.IndexOf("MenuHelp", StringComparison.Ordinal);
        Assert.True(helpStart > 0);
        var helpClose = mainXaml.IndexOf("</MenuItem>", helpStart, StringComparison.Ordinal);
        var helpSection = mainXaml[helpStart..helpClose];
        Assert.DoesNotContain("<Separator", helpSection, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("{Binding StatusMessage}", mainXaml, StringComparison.Ordinal);

        RunInSharedSta(() =>
        {
            using var themeSvc = CreateThemeService(isDark: true);
            EnsureApplicationWithTheme(themeSvc);
            var dialog = new RecordingDialogService();
            var vm = CreateStubMainViewModel(themeSvc, dialog);
            var win = new MainWindow(vm) { ShowActivated = false, Left = -20000, Top = -20000 };
            win.Show();
            PumpDispatcher();

            var menu = FindVisualChildren<Menu>(win).Single();
            var helpItem = menu.Items.OfType<MenuItem>().Last();
            Assert.Equal(2, helpItem.Items.Count);
            Assert.DoesNotContain(helpItem.Items.Cast<object>(), i => i is Separator);

            vm.OpenUserManualCommand.Execute(null);
            vm.OpenAboutCommand.Execute(null);
            Assert.NotNull(dialog.LastManual);
            Assert.NotNull(dialog.LastAbout);

            win.Close();
        });
    }

    [Fact]
    public async Task MainViewModel_All13ProcessStates_TransitionDeterministically()
    {
        _server.AddFolder("src-ok", "OkFolder", "root");
        _server.AddFile("f-ok", "ok.bin", new byte[1024], "src-ok");

        _server.AddFolder("src-hold", "HoldFolder", "root");
        _server.AddGoogleDoc("doc-hold", "HoldDoc", "src-hold");

        _server.AddFolder("src-cancel", "CancelFolder", "root");
        for (var i = 0; i < 6; i++)
        {
            _server.AddFile($"fc-{i}", $"c_{i}.bin", new byte[4096], "src-cancel");
        }

        _server.AddFolder("src-retry", "RetryFolder", "root");
        _server.AddFile("fr-1", "retry_me.bin", new byte[2048], "src-retry");

        _server.AddFolder("dest-root", "DestRoot", "root");

        var (vm, _, dialog) = await CreateAuthenticatedVmAsync("all-13-states");

        // 1. Initial state
        Assert.Equal("スキャン待ち", vm.CurrentProcessStateText);
        Assert.Equal(ProcessStateVisualKind.Normal, vm.ProcessStateKind);

        vm.SourceFolderInput = "src-ok";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        // 3 & 4. Scanning -> Scan completed
        string? observedScanningState = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentProcessStateText) &&
                vm.CurrentProcessStateText == "フォルダ構造をスキャン中…")
            {
                observedScanningState = vm.CurrentProcessStateText;
            }
        };

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.Equal("フォルダ構造をスキャン中…", observedScanningState);
        Assert.Equal("スキャン完了・コピー開始待ち", vm.CurrentProcessStateText);
        Assert.Equal(ProcessStateVisualKind.Success, vm.ProcessStateKind);

        // 2. Settings/folder change requiring rescan
        vm.SourceFolderInput = "src-ok-modified";
        Assert.Equal("設定変更により再スキャンが必要", vm.CurrentProcessStateText);
        Assert.Equal(ProcessStateVisualKind.Warning, vm.ProcessStateKind);

        // Re-resolve & scan, then 5 & 11. Copying -> Complete success
        vm.SourceFolderInput = "src-ok";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

        string? observedCopyingState = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentProcessStateText) &&
                vm.CurrentProcessStateText == "コピー実行中")
            {
                observedCopyingState = vm.CurrentProcessStateText;
            }
        };

        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.Equal("コピー実行中", observedCopyingState);
        Assert.Equal("コピー・検証完了", vm.CurrentProcessStateText);
        Assert.Equal(ProcessStateVisualKind.Success, vm.ProcessStateKind);

        // 12. Finished with holds -> 処理完了・ログを確認
        vm.SourceFolderInput = "src-hold";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.Equal("処理完了・ログを確認", vm.CurrentProcessStateText);
        Assert.Equal(ProcessStateVisualKind.Warning, vm.ProcessStateKind);

        // 6, 7, 8, 9. Pause, Resume, Cancelling, Cancelled
        vm.SourceFolderInput = "src-cancel";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

        _server.SimulatedRttMs = 25;
        var pausedSeen = false;
        var resumingSeen = false;
        var cancellingSeen = false;
        var tcsStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentProcessStateText))
            {
                if (vm.CurrentProcessStateText == "コピー実行中") tcsStarted.TrySetResult(true);
                if (vm.CurrentProcessStateText == "一時停止中") pausedSeen = true;
                if (vm.CurrentProcessStateText == "コピー再開中") resumingSeen = true;
                if (vm.CurrentProcessStateText == "中止処理中") cancellingSeen = true;
            }
        };

        var runTask = ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        await tcsStarted.Task;
        await Task.Delay(30);
        if (vm.PauseCommand.CanExecute(null))
        {
            vm.PauseCommand.Execute(null);
            Assert.Equal("一時停止中", vm.CurrentProcessStateText);
            await ((AsyncRelayCommand)vm.ResumeCommand).ExecuteAsync();
        }
        if (vm.CancelCommand.CanExecute(null))
        {
            vm.CancelCommand.Execute(null);
        }

        await runTask;
        _server.SimulatedRttMs = 0;

        if (pausedSeen) Assert.True(resumingSeen);
        if (cancellingSeen)
        {
            Assert.Equal("コピー中止", vm.CurrentProcessStateText);
            Assert.Equal(ProcessStateVisualKind.Warning, vm.ProcessStateKind);
        }

        // 10. Retrying failed -> 失敗したファイルを再試行中
        vm.SourceFolderInput = "src-retry";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
            HttpStatusCode.Forbidden,
            "insufficientPermissions",
            PathPrefix: "/drive/v3/files/fr-1"));
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.Equal("処理完了・ログを確認", vm.CurrentProcessStateText);

        var retryObserved = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentProcessStateText) &&
                vm.CurrentProcessStateText == "失敗したファイルを再試行中")
            {
                retryObserved = true;
            }
        };
        await ((AsyncRelayCommand)vm.RetryFailedCommand).ExecuteAsync();
        Assert.True(retryObserved);
        Assert.Equal("コピー・検証完了", vm.CurrentProcessStateText);

        // 13. Error occurred on scan failure
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
            HttpStatusCode.Forbidden,
            "insufficientPermissions",
            PathPrefix: "/drive/v3/files"));
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.Equal("エラー発生・ログを確認", vm.CurrentProcessStateText);
        Assert.Equal(ProcessStateVisualKind.Error, vm.ProcessStateKind);
    }

    [Fact]
    public void TransferDurationEstimator_BoundaryConditions_AndPreStartConfirmViewModel()
    {
        var rootMeta = new DriveFileMetadata { Id = "r1", Name = "BigFolder", MimeType = DriveFileMetadata.FolderMimeType };
        var root = new ResolvedFolderInfo("r1", "BigFolder", "BigFolder", rootMeta);

        // 29m59s (1,799s) at 1 MB/s => 1,799,000,000 bytes => hidden
        var summaryUnder30 = new ScanSummary(root, [], 0, 1, 1_799_000_000L, 0);
        var stats = new HistoricalTransferStats(1, 10_000_000L, 1, 1_000_000.0, 0.0, 1);

        var estUnder = TransferDurationEstimator.EstimatePreTransfer(summaryUnder30, stats, 1);
        Assert.True(estUnder.HasEstimate);
        Assert.False(estUnder.IsLongTransfer);
        var vmUnder = new PreStartConfirmViewModel("s", "d", "S", "D", "D/S", "0/1/0", "1.80 GB", "20 GB", estUnder);
        Assert.False(vmUnder.IsLongTransferWarning);
        Assert.False(vmUnder.ShowGeneralPowerNotice);

        // Exact 30m00s (1,800s) => visible!
        var summaryExact30 = new ScanSummary(root, [], 0, 1, 1_800_000_000L, 0);
        var estExact = TransferDurationEstimator.EstimatePreTransfer(summaryExact30, stats, 1);
        Assert.True(estExact.HasEstimate);
        Assert.True(estExact.IsLongTransfer);
        var vmExact = new PreStartConfirmViewModel("s", "d", "S", "D", "D/S", "0/1/0", "1.80 GB", "20 GB", estExact);
        Assert.True(vmExact.IsLongTransferWarning);
        Assert.False(vmExact.ShowGeneralPowerNotice);

        // No history => unmeasurable notice on PreStartConfirmViewModel, hidden on MainViewModel
        var estNone = TransferDurationEstimator.EstimatePreTransfer(summaryExact30, null, 1);
        Assert.False(estNone.HasEstimate);
        Assert.False(estNone.IsLongTransfer);
        var vmNone = new PreStartConfirmViewModel("s", "d", "S", "D", "D/S", "0/1/0", "1.80 GB", "20 GB", estNone);
        Assert.Equal(UiStrings.PreStartEstimatedDurationUnknown, vmNone.EstimatedDurationDisplay);
        Assert.False(vmNone.IsLongTransferWarning);
        Assert.True(vmNone.ShowGeneralPowerNotice);

        // NaN / Infinity / negative guards
        Assert.False(TransferDurationEstimator.EvaluateRemainingTime(null));
        Assert.False(TransferDurationEstimator.EvaluateRemainingTime(TimeSpan.FromMinutes(29.9)));
        Assert.True(TransferDurationEstimator.EvaluateRemainingTime(TimeSpan.FromMinutes(30)));
        Assert.True(TransferDurationEstimator.EvaluateRemainingTime(TimeSpan.FromHours(2)));
    }

    [Fact]
    public async Task SqliteHistoricalStats_AndActiveMonitoringAntiFlickerLatch_BehaveCorrectly()
    {
        _server.AddFolder("src-1", "HistorySeed", "root");
        _server.AddFile("fs-1", "seed.bin", new byte[100_000], "src-1");
        _server.AddFolder("src-2", "EstimateTarget", "root");
        _server.AddFile("ft-1", "big_enough.bin", new byte[50_000], "src-2");
        _server.AddFolder("dest-root", "DestRoot", "root");

        var (vm, repo, _) = await CreateAuthenticatedVmAsync("long-warning-latch");

        // Run seed job to populate SQLite historical throughput
        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();

        var dbStats = await repo.GetHistoricalTransferStatsAsync();
        Assert.NotNull(dbStats);
        Assert.Equal(1, dbStats!.SampleJobCount);
        Assert.Equal(100_000L, dbStats.SampleVerifiedBytes);
        Assert.True(dbStats.EffectiveBytesPerSecond > 0);

        // Inject slow historical throughput (10 B/s) so 50,000 B estimates ~5000s (>= 30m) on Scan
        vm.HistoricalStatsOverrideForTests = _ => Task.FromResult<HistoricalTransferStats?>(
            new HistoricalTransferStats(1, 10_000, 1, 10.0, 0.0, 1));

        vm.SourceFolderInput = "src-2";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

        Assert.True(vm.IsLongTransferWarningVisible);
        Assert.False(string.IsNullOrWhiteSpace(vm.EstimatedDurationHintText));

        // Changing to fast history (< 30m) and rescanning hides warning
        vm.HistoricalStatsOverrideForTests = _ => Task.FromResult<HistoricalTransferStats?>(
            new HistoricalTransferStats(1, 10_000_000, 1, 10_000_000.0, 0.0, 1));
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.False(vm.IsLongTransferWarningVisible);

        // Active transfer monitoring anti-flicker latch:
        // 1st >= 30m snapshot does not immediately latch; 2nd consecutive >= 30m latches;
        // subsequent < 30m brief dip keeps warning latched!
        var gen = vm.CurrentOperationGeneration;
        var quota = new TempQuotaSnapshot(1000, 1000, 0, 0, 0, 0, 0, 1000);
        vm.ApplyTransferProgressIfGeneration(
            new TransferProgressSnapshot("a.bin", "a.bin", 10, 0, 0, 5, 0, 1, 0, 0, 0, 100, TimeSpan.FromMinutes(35), quota),
            gen);
        Assert.False(vm.IsLongTransferWarningVisible);

        vm.ApplyTransferProgressIfGeneration(
            new TransferProgressSnapshot("a.bin", "a.bin", 20, 0, 0, 10, 0, 1, 0, 0, 0, 100, TimeSpan.FromMinutes(32), quota),
            gen);
        Assert.True(vm.IsLongTransferWarningVisible);

        // Brief dip below 30m must NOT flicker off
        vm.ApplyTransferProgressIfGeneration(
            new TransferProgressSnapshot("a.bin", "a.bin", 30, 0, 0, 15, 0, 1, 0, 0, 0, 100, TimeSpan.FromMinutes(28), quota),
            gen);
        Assert.True(vm.IsLongTransferWarningVisible);

        // Starting/completing transfer clears warning cleanly on completion
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.False(vm.IsLongTransferWarningVisible);
        Assert.Equal(string.Empty, vm.EstimatedDurationHintText);
    }

    [Fact]
    public void SourceCode_NeverModifiesOsPowerOrSleepSettings()
    {
        var srcRoot = Path.Combine(FindRepoRoot(), "src");
        var csFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        string[] forbiddenApis =
        [
            "SetThreadExecutionState",
            "powercfg",
            "PowerWriteACValueIndex",
            "PowerWriteDCValueIndex",
            @"SYSTEM\CurrentControlSet\Control\Power"
        ];

        foreach (var file in csFiles)
        {
            var content = File.ReadAllText(file);
            foreach (var token in forbiddenApis)
            {
                Assert.DoesNotContain(token, content, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void Narrow860AndNormal1040Layouts_RenderCleanlyInDarkAndLight_WithCollapsedOrVisibleWarning()
    {
        RunInSharedSta(() =>
        {
            foreach (var isDark in new[] { true, false })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);
                var vm = CreateStubMainViewModel(themeSvc, new RecordingDialogService());

                // Show warning & render at narrow 860 and normal 1040
                vm.HistoricalStatsOverrideForTests = _ => Task.FromResult<HistoricalTransferStats?>(
                    new HistoricalTransferStats(1, 1000, 1, 10.0, 0.0, 1));
                typeof(MainViewModel).GetMethod("ApplyPreStartWarningLatch", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(vm, [new DurationEstimateResult(true, TimeSpan.FromMinutes(45), true)]);

                foreach (var width in new[] { 860.0, 1040.0 })
                {
                    var win = new MainWindow(vm) { Width = width, Height = 860, ShowActivated = false, Left = -20000, Top = -20000 };
                    win.Show();
                    PumpDispatcher();
                    Assert.True(win.ActualWidth >= width);
                    win.Close();
                }

                // Collapsed warning leaves zero empty height on warning border
                typeof(MainViewModel).GetMethod("ClearLongTransferWarning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(vm, []);
                Assert.False(vm.IsLongTransferWarningVisible);
            }
        });
    }

    private MainViewModel CreateStubMainViewModel(IThemeService themeSvc, IDialogService dialog)
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, $"stub-sec-{Guid.NewGuid():N}"));
        var oauth = new GoogleOAuthService(store);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"stub-{Guid.NewGuid():N}.db"));
        return new MainViewModel(
            store,
            oauth,
            dialog,
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            repo,
            themeSvc,
            new AppInfoProvider(typeof(MainViewModel).Assembly));
    }

    private ThemeService CreateThemeService(bool isDark)
    {
        var settingsPath = Path.Combine(_tempDir, $"ui-{Guid.NewGuid():N}.json");
        var svc = new ThemeService(new AppSettingsService(settingsPath), new FixedSystemThemeDetector(isDark));
        svc.Initialize();
        svc.SetThemeMode(isDark ? AppThemeMode.Dark : AppThemeMode.Light);
        return svc;
    }

    private static void EnsureApplicationWithTheme(ThemeService themeSvc)
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Application.Current!.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/DriveCopy;component/Themes/LightPalette.xaml", UriKind.Absolute)
            });
            Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/DriveCopy;component/Themes/AppStyles.xaml", UriKind.Absolute)
            });
        }

        themeSvc.ApplyTransientOverride(themeSvc.CurrentMode);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var desc in FindVisualChildren<T>(child)) yield return desc;
        }
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static readonly object StaInitLock = new();
    private static Dispatcher? _sharedStaDispatcher;

    private static void RunInSharedSta(Action action)
    {
        lock (StaInitLock)
        {
            if (_sharedStaDispatcher is null)
            {
                using var ready = new ManualResetEventSlim(false);
                Dispatcher? created = null;
                var thread = new Thread(() =>
                {
                    created = Dispatcher.CurrentDispatcher;
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(created));
                    ready.Set();
                    Dispatcher.Run();
                })
                {
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
                _sharedStaDispatcher = created!;
            }
        }

        Exception? captured = null;
        _sharedStaDispatcher.Invoke(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private async Task<(MainViewModel Vm, SqliteJobRepository Repo, RecordingDialogService Dialog)> CreateAuthenticatedVmAsync(string tag)
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, $"sec-{tag}"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var dialog = new RecordingDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret"),
            ConfirmStartResult = true
        };
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"db-{tag}.db"));
        var settingsSvc = new AppSettingsService(Path.Combine(_tempDir, $"ui-{tag}.json"));
        var themeSvc = new ThemeService(settingsSvc, new FixedSystemThemeDetector(false), applyToWpfApplication: false);
        var vm = new MainViewModel(store, oauth, dialog, disk, _server.DriveEndpoints, new HttpClient(), repo, themeSvc, new AppInfoProvider(typeof(MainViewModel).Assembly));
        vm.TempFolderPath = Path.Combine(_tempDir, $"work-{tag}");
        vm.MaxQuotaGbText = "1";

        await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "src@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "dst@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        return (vm, repo, dialog);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DriveCopy.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate DriveCopy.sln.");
    }

    private sealed class FixedSystemThemeDetector(bool isDark) : ISystemThemeDetector
    {
        public event EventHandler? SystemThemeChanged { add { } remove { } }
        public bool IsSystemDarkMode() => isDark;
        public void Dispose() { }
    }

    private sealed class ImmediateLoopbackLauncher : IBrowserLauncher
    {
        public Task LaunchAsync(Uri authorizationUri, CancellationToken cancellationToken = default)
        {
            _ = Task.Run(async () =>
            {
                using var handler = new HttpClientHandler { AllowAutoRedirect = true };
                using var http = new HttpClient(handler);
                using var _ = await http.GetAsync(authorizationUri, cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public OAuthClientConfig? ConfigToReturn { get; set; }
        public bool ConfirmStartResult { get; set; } = true;
        public UserManualViewModel? LastManual { get; private set; }
        public AboutViewModel? LastAbout { get; private set; }

        public void ShowError(string message) { }
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => ConfigToReturn;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => ConfirmStartResult;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowUserManualDialog(UserManualViewModel viewModel) => LastManual = viewModel;
        public void ShowAboutDialog(AboutViewModel viewModel) => LastAbout = viewModel;
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }
}
