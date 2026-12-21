using System.Reflection;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class ThemeAndHelpTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyThemeTests", Guid.NewGuid().ToString("N"));

    public ThemeAndHelpTests()
    {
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
            "OAuth",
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
            "7 日間"
        ];

        foreach (var kw in requiredKeywords)
        {
            Assert.Contains(kw, fullText, StringComparison.Ordinal);
        }

        vm.SearchText = "ダークモード";
        Assert.NotEmpty(vm.Sections);
        Assert.Contains(vm.Sections, s => s.Title.Contains("テーマ", StringComparison.Ordinal));

        vm.SearchText = "ZZZZ_NO_MATCH_9999";
        Assert.Empty(vm.Sections);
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
