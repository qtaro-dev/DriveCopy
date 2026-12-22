using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
using DriveCopy.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class ThemeAndHelpTests : IDisposable
{
    private static readonly object s_staInitLock = new();
    private static Dispatcher? s_sharedStaDispatcher;
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyThemeTests", Guid.NewGuid().ToString("N"));

    public ThemeAndHelpTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void AppSettingsService_DefaultsToSystem_AndPersistsModesAcrossRestarts()
    {
        var path = Path.Combine(_tempDir, "ui-settings.json");
        var svc1 = new AppSettingsService(path);

        Assert.Equal(AppThemeMode.System, svc1.Load().ThemeMode);

        svc1.Save(new AppUiSettings(AppThemeMode.Dark));
        var svc2 = new AppSettingsService(path);
        Assert.Equal(AppThemeMode.Dark, svc2.Load().ThemeMode);

        svc2.Save(new AppUiSettings(AppThemeMode.Light));
        var svc3 = new AppSettingsService(path);
        Assert.Equal(AppThemeMode.Light, svc3.Load().ThemeMode);

        svc3.Save(new AppUiSettings(AppThemeMode.System));
        Assert.Equal(AppThemeMode.System, new AppSettingsService(path).Load().ThemeMode);
    }

    [Fact]
    public void ThemeService_FollowsSystemOnlyInSystemMode_AndRaisesThemeChanged()
    {
        var path = Path.Combine(_tempDir, "theme-svc.json");
        var settings = new AppSettingsService(path);
        var detector = new FakeSystemThemeDetector { IsDark = false };
        using var themeSvc = new ThemeService(settings, detector, applyToWpfApplication: false);

        var eventCount = 0;
        themeSvc.ThemeChanged += (_, _) => eventCount++;

        themeSvc.Initialize();
        Assert.Equal(AppThemeMode.System, themeSvc.CurrentMode);
        Assert.False(themeSvc.IsDarkMode);
        Assert.Equal(1, eventCount);

        detector.TriggerChange(isDark: true);
        Assert.True(themeSvc.IsDarkMode);
        Assert.Equal(2, eventCount);

        // Switching to Light stops following OS dark mode
        themeSvc.SetThemeMode(AppThemeMode.Light);
        Assert.False(themeSvc.IsDarkMode);
        detector.TriggerChange(isDark: true);
        Assert.False(themeSvc.IsDarkMode);

        // Switching to Dark sets dark mode immediately
        themeSvc.SetThemeMode(AppThemeMode.Dark);
        Assert.True(themeSvc.IsDarkMode);
        detector.TriggerChange(isDark: false);
        Assert.True(themeSvc.IsDarkMode);
    }

    [Fact]
    public void MainViewModel_ThemeAndHelpCommands_UpdateCheckmarksAndStayEnabledWhileBusy()
    {
        var path = Path.Combine(_tempDir, "vm-theme.json");
        var settings = new AppSettingsService(path);
        var detector = new FakeSystemThemeDetector { IsDark = false };
        using var themeSvc = new ThemeService(settings, detector, applyToWpfApplication: false);
        themeSvc.Initialize();

        var dialog = new RecordingDialogService();
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var oauth = new GoogleOAuthService(store);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "vm.db"));
        var appInfo = new AppInfoProvider(typeof(MainViewModel).Assembly);

        var vm = new MainViewModel(
            store,
            oauth,
            dialog,
            new TestDiskSpaceProvider(50_000_000_000L),
            DriveEndpoints.GoogleDefaults,
            new HttpClient(),
            repo,
            themeSvc,
            appInfo);

        Assert.True(vm.IsThemeSystem);
        Assert.False(vm.IsThemeLight);
        Assert.False(vm.IsThemeDark);

        // Simulate active transfer state (IsBusy = true) via private setter or reflection check,
        // verifying commands have no IsBusy restriction
        typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsBusy))!.SetValue(vm, true);
        Assert.True(vm.SetDarkThemeCommand.CanExecute(null));
        Assert.True(vm.SetLightThemeCommand.CanExecute(null));
        Assert.True(vm.SetSystemThemeCommand.CanExecute(null));
        Assert.True(vm.OpenUserManualCommand.CanExecute(null));
        Assert.True(vm.OpenAboutCommand.CanExecute(null));

        vm.SetDarkThemeCommand.Execute(null);
        Assert.True(vm.IsThemeDark);
        Assert.False(vm.IsThemeLight);
        Assert.False(vm.IsThemeSystem);
        Assert.True(themeSvc.IsDarkMode);

        vm.SetLightThemeCommand.Execute(null);
        Assert.True(vm.IsThemeLight);
        Assert.False(themeSvc.IsDarkMode);

        vm.OpenUserManualCommand.Execute(null);
        Assert.NotNull(dialog.OpenedManual);

        vm.OpenAboutCommand.Execute(null);
        Assert.NotNull(dialog.OpenedAbout);
    }

    [Fact]
    public void AppInfoProvider_ReadsDynamicAssemblyVersionAndRuntimeMetadata()
    {
        var appAsm = typeof(MainViewModel).Assembly;
        var provider = new AppInfoProvider(appAsm);
        var info = provider.GetAppInfo();

        var expectedVer = appAsm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var expectedCompany = appAsm.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company;
        var expectedCopyright = appAsm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
        Assert.Equal("DriveCopy", info.AppName);
        Assert.Equal(expectedVer, info.Version);
        Assert.Equal(string.IsNullOrWhiteSpace(expectedCompany) ? UiStrings.ValueNotDefined : expectedCompany, info.Developer);
        Assert.Equal(string.IsNullOrWhiteSpace(expectedCopyright) ? UiStrings.ValueNotDefined : expectedCopyright, info.Copyright);
        Assert.False(string.IsNullOrWhiteSpace(info.Summary));
        Assert.False(string.IsNullOrWhiteSpace(info.RuntimeDescription));
        Assert.True(info.Libraries.Count >= 4);

        // Assembly without Copyright falls back to ValueNotDefined
        var testAsmInfo = new AppInfoProvider(typeof(ThemeAndHelpTests).Assembly).GetAppInfo();
        Assert.Equal(UiStrings.ValueNotDefined, testAsmInfo.Copyright);

        var aboutVm = new AboutViewModel(provider);
        Assert.Equal($"v{expectedVer}", aboutVm.VersionDisplay);
        Assert.Equal(info.Libraries.Count, aboutVm.Libraries.Count);
    }

    [Fact]
    public void UserManualViewModel_LoadsEmbeddedManualOffline_WithAll18TopicsAndSearch()
    {
        var vm = new UserManualViewModel();
        Assert.True(vm.Sections.Count >= 18);

        var fullText = string.Join("\n", vm.Sections.Select(s => s.MarkdownContent));
        string[] requiredKeywords =
        [
            "概要",
            "Google ドライブ",
            "アカウント",
            "フォルダ選択",
            "最大使用容量",
            "並列転送数",
            "同名ファイル",
            "スキャン",
            "ダウンロード",
            "全体実効速度",
            "容量進捗",
            "一時停止",
            "CSV 出力",
            "3 点検証",
            "推奨設定",
            "429",
            "テーマの変更方法",
            "ドライブ比較"
        ];

        foreach (var kw in requiredKeywords)
        {
            Assert.Contains(kw, fullText, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("OAuth", fullText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("client_secret", fullText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("フォルダ直接指定", fullText, StringComparison.OrdinalIgnoreCase);

        vm.SearchText = "ダークモード";
        Assert.NotEmpty(vm.Sections);
        Assert.Contains(vm.Sections, s => s.Title.Contains("テーマ", StringComparison.Ordinal));

        vm.SearchText = "ZZZZ_NO_MATCH_9999";
        Assert.Empty(vm.Sections);
    }

    [Fact]
    public void UserManualWindow_EmbedsAndRendersAll7Illustrations_InLightAndDarkThemes()
    {
        var appAsm = typeof(MainViewModel).Assembly;
        string[] expectedImageNames =
        [
            "manual-01-workflow.png",
            "manual-02-drive-accounts.png",
            "manual-03-folder-picker.png",
            "manual-04-storage-parallel.png",
            "manual-05-scan-progress.png",
            "manual-06-drive-comparison.png",
            "manual-07-theme-and-help.png"
        ];

        foreach (var imgName in expectedImageNames)
        {
            using var stream = appAsm.GetManifestResourceStream($"DriveCopy.App.Resources.ManualImages.{imgName}");
            Assert.NotNull(stream);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            Assert.True(bmp.PixelWidth >= 700, $"{imgName} PixelWidth={bmp.PixelWidth} < 700");
            Assert.True(bmp.PixelHeight >= 220, $"{imgName} PixelHeight={bmp.PixelHeight} < 220");
        }

        RunOnSta(() =>
        {
            foreach (var isDark in new[] { false, true })
            {
                var settingsPath = Path.Combine(_tempDir, $"ui-manual-{isDark}-{Guid.NewGuid():N}.json");
                using var themeSvc = new ThemeService(new AppSettingsService(settingsPath), new FakeSystemThemeDetector { IsDark = isDark });
                themeSvc.Initialize();
                themeSvc.SetThemeMode(isDark ? AppThemeMode.Dark : AppThemeMode.Light);
                EnsureApplicationWithTheme(themeSvc);

                var manualVm = new UserManualViewModel();
                var renderedImages = manualVm.Document.Blocks
                    .OfType<BlockUIContainer>()
                    .SelectMany(c => FindVisualChildren<Image>(c.Child))
                    .ToList();

                Assert.Equal(7, renderedImages.Count);
                Assert.All(renderedImages, img => Assert.IsAssignableFrom<BitmapSource>(img.Source));

                var win = new UserManualWindow(manualVm)
                {
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000
                };

                try
                {
                    win.Show();
                    win.UpdateLayout();
                    PumpDispatcher();
                    Assert.True(win.ActualWidth >= 820);
                }
                finally
                {
                    if (win.IsVisible)
                    {
                        win.Close();
                    }
                    PumpDispatcher();
                }
            }
        });
    }

    [Fact]
    public void AboutWindow_SummaryText_BreaksAtPhraseBoundariesWithoutMidWordWrapping()
    {
        var aboutVm = new AboutViewModel(new AppInfoProvider(typeof(MainViewModel).Assembly));
        var lines = aboutVm.Summary.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        Assert.Equal(4, lines.Length);
        Assert.EndsWith("、", lines[0], StringComparison.Ordinal);
        Assert.Contains("3点SHA-256検証", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("、", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("新規コピーする", lines[2], StringComparison.Ordinal);
        Assert.Equal("Windows 11 向けアプリケーションです。", lines[3]);

        RunOnSta(() =>
        {
            var settingsPath = Path.Combine(_tempDir, $"ui-about-{Guid.NewGuid():N}.json");
            using var themeSvc = new ThemeService(new AppSettingsService(settingsPath), new FakeSystemThemeDetector());
            themeSvc.Initialize();
            EnsureApplicationWithTheme(themeSvc);

            var win = new AboutWindow(aboutVm)
            {
                ShowActivated = false,
                Left = -20000,
                Top = -20000
            };

            try
            {
                win.Show();
                win.UpdateLayout();
                PumpDispatcher();

                var summaryTb = FindVisualChildren<TextBlock>(win)
                    .First(tb => string.Equals(tb.Text, aboutVm.Summary, StringComparison.Ordinal));
                Assert.True(summaryTb.ActualWidth > 0, "Summary TextBlock ActualWidth must be > 0.");

                var dpi = VisualTreeHelper.GetDpi(summaryTb).PixelsPerDip;
                var typeface = new Typeface(
                    summaryTb.FontFamily,
                    summaryTb.FontStyle,
                    summaryTb.FontWeight,
                    summaryTb.FontStretch);

                for (var i = 0; i < lines.Length; i++)
                {
                    var formatted = new FormattedText(
                        lines[i],
                        CultureInfo.CurrentUICulture,
                        summaryTb.FlowDirection,
                        typeface,
                        summaryTb.FontSize,
                        summaryTb.Foreground,
                        dpi);

                    _output.WriteLine($"Line {i}: Width={formatted.Width:F2}px < ActualWidth={summaryTb.ActualWidth:F2}px | '{lines[i]}'");
                    Assert.True(
                        formatted.Width < summaryTb.ActualWidth,
                        $"Line {i} width ({formatted.Width:F2}px) exceeded Summary TextBlock ActualWidth ({summaryTb.ActualWidth:F2}px).");
                }
            }
            finally
            {
                if (win.IsVisible)
                {
                    win.Close();
                }
                PumpDispatcher();
            }
        });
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

    private static void RunOnSta(Action action)
    {
        var dispatcher = GetOrCreateSharedStaDispatcher();
        Exception? failure = null;
        dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                PumpDispatcher();
            }
        });

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static Dispatcher GetOrCreateSharedStaDispatcher()
    {
        lock (s_staInitLock)
        {
            if (Application.Current?.Dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false } appDispatcher)
            {
                s_sharedStaDispatcher = appDispatcher;
                return appDispatcher;
            }

            if (s_sharedStaDispatcher is { HasShutdownStarted: false, HasShutdownFinished: false })
            {
                return s_sharedStaDispatcher;
            }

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
            s_sharedStaDispatcher = created!;
            return s_sharedStaDispatcher;
        }
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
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

    private sealed class FakeSystemThemeDetector : ISystemThemeDetector
    {
        public bool IsDark { get; set; }
        public event EventHandler? SystemThemeChanged;
        public bool IsSystemDarkMode() => IsDark;
        public void TriggerChange(bool isDark)
        {
            IsDark = isDark;
            SystemThemeChanged?.Invoke(this, EventArgs.Empty);
        }
        public void Dispose() { }
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public UserManualViewModel? OpenedManual { get; private set; }
        public AboutViewModel? OpenedAbout { get; private set; }

        public void ShowError(string message) { }
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => null;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => false;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowUserManualDialog(UserManualViewModel viewModel) => OpenedManual = viewModel;
        public void ShowAboutDialog(AboutViewModel viewModel) => OpenedAbout = viewModel;
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }
}
