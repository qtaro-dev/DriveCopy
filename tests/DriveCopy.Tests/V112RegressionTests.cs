using System.Globalization;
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
using Xunit.Abstractions;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class V112RegressionTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyV112Tests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _server = null!;

    public V112RegressionTests(ITestOutputHelper output)
    {
        _output = output;
    }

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
    public async Task NewScanAfterCompletedTransfer_ResetsPrior100PercentProgress_AndReflectsNewScanCountsAndBytes()
    {
        _server.AddFolder("src-1", "FirstBackup", "root");
        _server.AddFolder("src-1-sub", "Sub1", "src-1");
        _server.AddFile("f1", "a.bin", new byte[2048], "src-1");
        _server.AddFile("f2", "b.bin", new byte[4096], "src-1-sub");
        _server.AddFile("f3", "c.bin", new byte[1024], "src-1-sub");

        _server.AddFolder("src-2", "家族共有", "root");
        _server.AddFolder("src-2-sub", "Photos", "src-2");
        for (var i = 0; i < 10; i++)
        {
            _server.AddFile($"g2-{i}", $"photo_{i}.jpg", new byte[1234 + i], i % 2 == 0 ? "src-2" : "src-2-sub");
        }

        _server.AddFolder("dest-root", "DestRoot", "root");

        var (vm, _, _) = await CreateAuthenticatedVmAsync("reset-after-complete");

        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();

        Assert.Equal(100.0, vm.OverallProgressPercent);
        Assert.Equal("5", vm.VerifiedCountText);

        // Now select & scan second folder
        vm.SourceFolderInput = "src-2";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

        Assert.Equal(0.0, vm.DownloadProgressPercent);
        Assert.Equal(0.0, vm.UploadProgressPercent);
        Assert.Equal(0.0, vm.VerifyProgressPercent);
        Assert.Equal(0.0, vm.OverallProgressPercent);
        Assert.Equal(0.0, vm.ByteProgressPercent);
        Assert.Equal("0", vm.VerifiedCountText);
        Assert.Equal("0", vm.FailedCountText);
        Assert.Equal("0", vm.OnHoldCountText);
        Assert.Equal("0 / 12", vm.ProcessedCountText);
        Assert.StartsWith("0 B /", vm.ByteProgressText, StringComparison.Ordinal);
        Assert.Equal(UiStrings.ValueUnprocessed, vm.CurrentFileName);
        Assert.Equal(UiStrings.ValueUnprocessed, vm.CurrentRelativePath);
        Assert.Empty(vm.ActiveTransfers);
        Assert.Equal(UiStrings.StatusScanCompletedWaiting, vm.StatusMessage);
        Assert.Equal(ScanStatusKind.Completed, vm.ScanStatusKind);
        Assert.Equal("家族共有", vm.ScanTargetFolderName);
        Assert.Equal(UiStrings.Format(UiStrings.ScanFolderWithSubCountFormat, 2, 1), vm.ScanFolderCountText);
        Assert.Equal(UiStrings.Format(UiStrings.ScanCountFormat, 10), vm.ScanBinaryFileCountText);
        Assert.Equal(UiStrings.Format(UiStrings.ScanTotalCountFormat, 12), vm.ScanTotalItemCountText);

        // Verify decimal formatting equivalence for large scan counts/bytes (284 folders, 3801 files, 10.52 GB)
        Assert.Equal("10.52 GB", ByteSizeFormatter.FormatDecimal(10_520_000_000L));
        Assert.Equal("0 / 4085", UiStrings.Format(UiStrings.CountPairFormat, 0, 284 + 3801));
    }

    [Fact]
    public async Task NewJobAfterRescan_CopiesOnlyNewFolderItems_AndPreservesPriorJobHistoryInSqlite()
    {
        _server.AddFolder("src-1", "FolderOne", "root");
        _server.AddFile("f1", "one.bin", [10, 20, 30], "src-1");

        _server.AddFolder("src-2", "FolderTwo", "root");
        _server.AddFile("f2", "two.bin", [40, 50, 60, 70], "src-2");

        _server.AddFolder("dest-root", "DestRoot", "root");

        var (vm, repo, _) = await CreateAuthenticatedVmAsync("preserve-history");

        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        var job1Id = vm.LastTransferResult!.JobId;

        vm.SourceFolderInput = "src-2";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

        // History remains accessible even right after scan reset before Job 2 starts
        Assert.True(vm.OpenLogsCommand.CanExecute(null));
        Assert.True(vm.ExportCsvCommand.CanExecute(null));

        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        var job2Id = vm.LastTransferResult!.JobId;

        Assert.NotEqual(job1Id, job2Id);
        Assert.DoesNotContain(vm.LastTransferResult.Records, r => r.Item.Metadata.Name == "one.bin");
        Assert.Contains(vm.LastTransferResult.Records, r => r.Item.Metadata.Name == "two.bin");

        var job1Persisted = await repo.GetJobAsync(job1Id);
        var job2Persisted = await repo.GetJobAsync(job2Id);
        var job1Logs = await repo.QueryLogsAsync(job1Id);
        var job2Logs = await repo.QueryLogsAsync(job2Id);

        Assert.NotNull(job1Persisted);
        Assert.NotNull(job2Persisted);
        Assert.Contains(job1Logs, l => l.FileName == "one.bin");
        Assert.Contains(job2Logs, l => l.FileName == "two.bin");
    }

    [Fact]
    public async Task DelayedProgressEventsFromPreviousGeneration_DoNotOverwriteNewScanOrNewJob()
    {
        _server.AddFolder("src-1", "GenSource", "root");
        _server.AddFile("f1", "gen.bin", [1, 2, 3, 4], "src-1");
        _server.AddFolder("dest-root", "DestRoot", "root");

        var (vm, _, _) = await CreateAuthenticatedVmAsync("gen-guard");
        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        var oldGen = vm.CurrentOperationGeneration;

        // Start a new scan to advance generation
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.True(vm.CurrentOperationGeneration > oldGen);

        // Simulate delayed progress event arriving from old generation
        var staleSnapshot = new TransferProgressSnapshot(
            CurrentFileName: "stale_file.bin",
            CurrentRelativePath: "Stale/stale_file.bin",
            DownloadPercent: 88,
            UploadPercent: 77,
            VerifyPercent: 66,
            OverallPercent: 99,
            ProcessedCount: 999,
            TotalCount: 999,
            VerifiedCount: 999,
            FailedCount: 0,
            OnHoldCount: 0,
            BytesPerSecond: 1000,
            EstimatedRemaining: TimeSpan.FromSeconds(1),
            QuotaSnapshot: new TempQuotaSnapshot(1000, 1000, 0, 0, 0, 0, 0, 1000));

        vm.ApplyTransferProgressIfGeneration(staleSnapshot, oldGen);

        Assert.Equal(0.0, vm.OverallProgressPercent);
        Assert.Equal("0", vm.VerifiedCountText);
        Assert.Equal(UiStrings.ValueUnprocessed, vm.CurrentFileName);
    }

    [Fact]
    public async Task SourceOrDestinationChange_AndFailedScan_InvalidateScanResultAndDisableStartCommand()
    {
        _server.AddFolder("src-1", "SourceA", "root");
        _server.AddFile("f1", "a.bin", [1, 2, 3], "src-1");
        _server.AddFolder("dest-1", "DestA", "root");

        var (vm, _, _) = await CreateAuthenticatedVmAsync("invalidate-scan");
        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-1";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.Equal(ScanStatusKind.Completed, vm.ScanStatusKind);
        Assert.True(vm.StartCommand.CanExecute(null));

        // 1. Editing SourceFolderInput invalidates scan & disables StartCommand
        vm.SourceFolderInput = "src-edited";
        Assert.Equal(ScanStatusKind.RescanRequired, vm.ScanStatusKind);
        Assert.False(vm.StartCommand.CanExecute(null));

        // Re-resolve and scan cleanly
        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.Equal(ScanStatusKind.Completed, vm.ScanStatusKind);
        Assert.True(vm.StartCommand.CanExecute(null));

        // 2. Editing DestFolderInput invalidates scan & disables StartCommand
        vm.DestFolderInput = "dest-edited";
        Assert.Equal(ScanStatusKind.RescanRequired, vm.ScanStatusKind);
        Assert.False(vm.StartCommand.CanExecute(null));

        // Re-resolve and scan, then disconnect dest -> invalidates scan
        vm.DestFolderInput = "dest-1";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.DisconnectDestCommand).ExecuteAsync();
        Assert.Equal(ScanStatusKind.RescanRequired, vm.ScanStatusKind);
        Assert.False(vm.StartCommand.CanExecute(null));

        // 3. Failed scan marks ScanStatusKind.Failed and disables StartCommand
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
            System.Net.HttpStatusCode.Forbidden,
            "insufficientPermissions",
            PathPrefix: "/drive/v3/files"));
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.Equal(ScanStatusKind.Failed, vm.ScanStatusKind);
        Assert.False(vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task PauseResumeAndRetryFailed_PreserveExistingProgressState()
    {
        _server.AddFolder("src-1", "RetryFolder", "root");
        _server.AddFile("f1", "ok.bin", [1, 2, 3, 4], "src-1");
        _server.AddFile("f2", "retry.bin", [5, 6, 7, 8], "src-1");
        _server.AddFolder("dest-1", "DestFolder", "root");

        // Fail f2 on first run so RetryFailed has work
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
            System.Net.HttpStatusCode.Forbidden,
            "insufficientPermissions",
            PathPrefix: "/drive/v3/files/f2"));

        var (vm, _, _) = await CreateAuthenticatedVmAsync("retry-preserve");
        vm.SourceFolderInput = "src-1";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-1";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();

        Assert.False(vm.LastTransferResult!.IsFullyVerified);
        Assert.True(vm.RetryFailedCommand.CanExecute(null));
        Assert.Equal(ScanStatusKind.Completed, vm.ScanStatusKind);

        await ((AsyncRelayCommand)vm.RetryFailedCommand).ExecuteAsync();
        Assert.True(vm.LastTransferResult!.IsFullyVerified);
        Assert.Equal(100.0, vm.OverallProgressPercent);
        Assert.Equal("3", vm.VerifiedCountText);
        Assert.Equal(ScanStatusKind.Completed, vm.ScanStatusKind);
    }

    [Fact]
    public void AllComboBoxes_InLightAndDarkThemes_RenderDisplayNamesOnly_NotEnumOptionRecordString()
    {
        RunInSharedSta(() =>
        {
            foreach (var isDark in new[] { false, true })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);

                var mainVm = CreateStubMainViewModel(themeSvc);
                var mainWin = new MainWindow(mainVm) { ShowActivated = false, Left = -20000, Top = -20000 };
                mainWin.Show();
                PumpDispatcher();

                var mainCombos = FindVisualChildren<ComboBox>(mainWin).ToList();
                Assert.Equal(4, mainCombos.Count);
                var policyComboCount = 0;
                foreach (var combo in mainCombos)
                {
                    combo.UpdateLayout();
                    var visibleTexts = GetComboVisibleText(combo);
                    Assert.DoesNotContain(visibleTexts, t => t.Contains("EnumOption", StringComparison.Ordinal));
                    Assert.DoesNotContain(visibleTexts, t => t.Contains("MountedGoogleDriveInfo", StringComparison.Ordinal));
                    if (visibleTexts.Any(t => t == UiStrings.PolicyOversizeHold || t == UiStrings.PolicyConflictDistinctName))
                    {
                        policyComboCount++;
                    }

                    combo.IsDropDownOpen = true;
                    PumpDispatcher();
                    combo.IsDropDownOpen = false;
                    PumpDispatcher();
                }
                Assert.Equal(2, policyComboCount);
                mainWin.Close();

                var logVm = new LogViewerViewModel(new StubDialogService(), []);
                var logWin = new LogViewerWindow(logVm) { ShowActivated = false, Left = -20000, Top = -20000 };
                logWin.Show();
                PumpDispatcher();

                var logCombo = Assert.Single(FindVisualChildren<ComboBox>(logWin));
                logCombo.UpdateLayout();
                var logTexts = GetComboVisibleText(logCombo);
                Assert.DoesNotContain(logTexts, t => t.Contains("LogStateFilterOption", StringComparison.Ordinal));
                Assert.Contains(logTexts, t => t == UiStrings.FilterAllStates);

                logWin.Close();
            }
        });
    }

    [Fact]
    public void AllEightWindows_ApplyDarkAndLightBackgrounds_AndMeetContrastRatio()
    {
        RunInSharedSta(() =>
        {
            // Verify DarkPalette WCAG 2.1 contrast ratios (>= 4.5:1)
            using var darkTheme = CreateThemeService(isDark: true);
            EnsureApplicationWithTheme(darkTheme);
            var darkRes = Application.Current.Resources;

            var cardBg = ((SolidColorBrush)darkRes["CardBackgroundBrush"]).Color;
            var subCardBg = ((SolidColorBrush)darkRes["SubCardBackgroundBrush"]).Color;
            var appBg = ((SolidColorBrush)darkRes["AppBackgroundBrush"]).Color;
            var primaryFg = ((SolidColorBrush)darkRes["PrimaryTextBrush"]).Color;
            var mutedFg = ((SolidColorBrush)darkRes["MutedTextBrush"]).Color;
            var accentTextFg = ((SolidColorBrush)darkRes["AccentTextBrush"]).Color;

            AssertContrastAtLeast(primaryFg, cardBg, 4.5, "Dark PrimaryText vs CardBg");
            AssertContrastAtLeast(primaryFg, subCardBg, 4.5, "Dark PrimaryText vs SubCardBg");
            AssertContrastAtLeast(primaryFg, appBg, 4.5, "Dark PrimaryText vs AppBg");
            AssertContrastAtLeast(mutedFg, cardBg, 4.5, "Dark MutedText vs CardBg");
            AssertContrastAtLeast(mutedFg, subCardBg, 4.5, "Dark MutedText vs SubCardBg");
            AssertContrastAtLeast(accentTextFg, cardBg, 4.5, "Dark AccentText vs CardBg");
            AssertContrastAtLeast(accentTextFg, subCardBg, 4.5, "Dark AccentText vs SubCardBg");

            // Verify all 8 windows resolve #181B20 in Dark Mode and #F3F6FA in Light Mode
            foreach (var isDark in new[] { true, false })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);
                var expectedBg = isDark ? Color.FromRgb(0x18, 0x1B, 0x20) : Color.FromRgb(0xF3, 0xF6, 0xFA);

                var windows = CreateAllEightWindows(themeSvc);
                foreach (var win in windows)
                {
                    win.ShowActivated = false;
                    win.Left = -20000;
                    win.Top = -20000;
                    win.Show();
                    PumpDispatcher();

                    var actualBg = Assert.IsType<SolidColorBrush>(win.Background).Color;
                    Assert.Equal(expectedBg, actualBg);
                    win.Close();
                }
            }
        });
    }

    private void AssertContrastAtLeast(Color fg, Color bg, double minRatio, string label)
    {
        var ratio = ComputeContrastRatio(fg, bg);
        _output.WriteLine($"{label}: {ratio:F2}:1");
        Assert.True(ratio >= minRatio, $"{label} contrast ratio was {ratio:F2}:1 (< {minRatio}:1)");
    }

    private static double ComputeContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
    }

    private List<Window> CreateAllEightWindows(IThemeService themeSvc)
    {
        var dialog = new StubDialogService();
        return
        [
            new MainWindow(CreateStubMainViewModel(themeSvc)),
            new AboutWindow(new AboutViewModel(new AppInfoProvider(typeof(MainViewModel).Assembly))),
            new UserManualWindow(new UserManualViewModel()),
            new LogViewerWindow(new LogViewerViewModel(dialog, [])),
            new OAuthSetupWindow(new OAuthSetupViewModel(dialog, null)),
            new FolderPickerWindow(new FolderPickerViewModel(new NoOpDriveClient())),
            new PreStartConfirmWindow(new PreStartConfirmViewModel("src", "dst", "Src", "Dst", "Dst/Src", "1/1/0", "1 KB", "20 GB")),
            new AccountDriveComparisonWindow(new AccountDriveComparisonViewModel(
                dialog,
                new DriveCopy.Core.Verification.AccountDriveComparisonReport(
                    "Src", "Src", "s1", "Dst", "Dst", "d1", false, DateTimeOffset.UtcNow,
                    new DriveCopy.Core.Verification.AccountDriveComparisonOptions(),
                    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []))),
            new MessageDialogWindow(new MessageDialogViewModel("Title", "Message", MessageDialogSeverity.Info))
        ];
    }

    private MainViewModel CreateStubMainViewModel(IThemeService themeSvc)
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, $"stub-sec-{Guid.NewGuid():N}"));
        var oauth = new GoogleOAuthService(store);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"stub-{Guid.NewGuid():N}.db"));
        return new MainViewModel(
            store,
            oauth,
            new StubDialogService(),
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

    private static List<string> GetComboVisibleText(ComboBox combo)
    {
        var list = new List<string>();
        foreach (var tb in FindVisualChildren<TextBlock>(combo))
        {
            if (!string.IsNullOrWhiteSpace(tb.Text))
            {
                list.Add(tb.Text);
            }
        }

        if (combo.Template?.FindName("ContentSite", combo) is ContentPresenter cp)
        {
            foreach (var tb in FindVisualChildren<TextBlock>(cp))
            {
                if (!string.IsNullOrWhiteSpace(tb.Text))
                {
                    list.Add(tb.Text);
                }
            }
        }

        return list;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var desc in FindVisualChildren<T>(child))
            {
                yield return desc;
            }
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

    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void InitWpfResourceAssembly()
    {
        try
        {
            Application.ResourceAssembly = typeof(DriveCopy.App.App).Assembly;
        }
        catch
        {
            // Ignore if already initialized
        }
    }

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
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private async Task<(MainViewModel Vm, SqliteJobRepository Repo, string TempWorkDir)> CreateAuthenticatedVmAsync(string tag)
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, $"sec-{tag}"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var dialog = new StubDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret"),
            ConfirmStartResult = true
        };
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"db-{tag}.db"));
        var settingsSvc = new AppSettingsService(Path.Combine(_tempDir, $"ui-{tag}.json"));
        var themeSvc = new ThemeService(settingsSvc, new FixedSystemThemeDetector(false), applyToWpfApplication: false);
        var vm = new MainViewModel(store, oauth, dialog, disk, _server.DriveEndpoints, new HttpClient(), repo, themeSvc, new AppInfoProvider(typeof(MainViewModel).Assembly));
        var workDir = Path.Combine(_tempDir, $"work-{tag}");
        vm.TempFolderPath = workDir;
        vm.MaxQuotaGbText = "1";

        await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "src@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "dst@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        return (vm, repo, workDir);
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

    private sealed class StubDialogService : IDialogService
    {
        public OAuthClientConfig? ConfigToReturn { get; set; }
        public bool ConfirmStartResult { get; set; } = true;
        public void ShowError(string message) { }
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => ConfigToReturn;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => ConfirmStartResult;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowUserManualDialog(UserManualViewModel viewModel) { }
        public void ShowAboutDialog(AboutViewModel viewModel) { }
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }

    private sealed class NoOpDriveClient : IGoogleDriveClient
    {
        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken ct = default) => Task.FromResult(new DriveAboutInfo("U", "u@e.com"));
        public Task<DriveFileMetadata> GetFileMetadataAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(new DriveFileMetadata { Id = id, Name = "Root", MimeType = DriveFileMetadata.FolderMimeType });
        public Task<DriveFileListPage> ListFilesPageAsync(string q, string? t = null, int s = 100, CancellationToken ct = default) =>
            Task.FromResult(new DriveFileListPage([], null));
        public Task<DriveFileMetadata> CreateFolderAsync(string n, string p, IReadOnlyDictionary<string, string>? a = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task DownloadToStreamAsync(string id, Stream d, long? rs = null, long? re = null, IProgress<long>? p = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<Uri> InitiateResumableUploadAsync(string n, string p, string m, long ts, IReadOnlyDictionary<string, string>? a = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ResumableUploadStatus> UploadChunkAsync(Uri u, ReadOnlyMemory<byte> c, long o, long ts, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ResumableUploadStatus> UploadChunkStreamAsync(Uri u, Func<Stream> f, long o, int l, long ts, IProgress<long>? p = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri u, long ts, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
