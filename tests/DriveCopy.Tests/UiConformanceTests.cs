using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Input;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed partial class UiConformanceTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyUiTests", Guid.NewGuid().ToString("N"));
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
    public void AllXamlAndViewModelFiles_HaveZeroHardcodedJapaneseStringsOrVersionLiterals()
    {
        var appRoot = FindDriveCopyAppDirectory();
        var filesToCheck = Directory.GetFiles(appRoot, "*.xaml", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(appRoot, "ViewModels"), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        foreach (var file in filesToCheck)
        {
            var content = File.ReadAllText(file);
            var match = JapaneseCharRegex().Match(content);
            Assert.False(match.Success, $"Hardcoded Japanese character found in {file}: '{match.Value}'");
            Assert.DoesNotContain("1.1.0", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.1", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.2", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.3", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.4", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.5", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.6", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.1.7", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.20", content, StringComparison.Ordinal);
            Assert.DoesNotContain("1.2.0", content, StringComparison.Ordinal);
            Assert.DoesNotContain("qtaro-dev", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AllResourceProperties_InCoreStringsAndUiStrings_AreNonEmpty()
    {
        foreach (var prop in typeof(CoreStrings).GetProperties(BindingFlags.Public | BindingFlags.Static))
        {
            var val = prop.GetValue(null) as string;
            Assert.False(string.IsNullOrWhiteSpace(val), $"CoreStrings.{prop.Name} is empty.");
        }

        foreach (var prop in typeof(UiStrings).GetProperties(BindingFlags.Public | BindingFlags.Static))
        {
            var val = prop.GetValue(null) as string;
            Assert.False(string.IsNullOrWhiteSpace(val), $"UiStrings.{prop.Name} is empty.");
        }
    }

    [Fact]
    public async Task MainViewModel_EndToEndCommands_ExecuteCleanlyWithMockGoogleServer()
    {
        _server.AddFolder("src-root", "MySourceFolder", "root");
        _server.AddFile("file-1", "hello.bin", [1, 2, 3, 4, 5], "src-root");
        _server.AddFolder("dest-root", "MyDestFolder", "root");

        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var dialog = new FakeDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret"),
            ConfirmStartResult = true,
            SaveFileToReturn = Path.Combine(_tempDir, "vm-export.csv")
        };
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "ui-test.db"));
        var vm = new MainViewModel(store, oauth, dialog, disk, _server.DriveEndpoints, new HttpClient(), repo);
        vm.TempFolderPath = Path.Combine(_tempDir, "vm-temp");
        vm.MaxQuotaGbText = "1";

        // Verify all required ICommands are exposed
        var commandProps = typeof(MainViewModel).GetProperties().Where(p => p.PropertyType == typeof(ICommand)).ToList();
        Assert.True(commandProps.Count >= 20);

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();

        _server.NextAuthUserEmail = "vm-src@example.com";
        _server.NextAuthDisplayName = "Source";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();

        _server.NextAuthUserEmail = "vm-dst@example.com";
        _server.NextAuthDisplayName = "Dest";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        Assert.True(vm.IsSourceAuthenticated);
        Assert.True(vm.IsDestAuthenticated);

        vm.SourceFolderInput = "https://drive.google.com/drive/folders/src-root";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        Assert.Equal("MySourceFolder", vm.SourceFolderResolvedName);

        vm.DestFolderInput = "dest-root";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();
        Assert.Equal("MyDestFolder", vm.DestFolderResolvedName);

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.NotNull(vm.LastScanSummary);

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.NotNull(vm.LastTransferResult);
        Assert.True(vm.LastTransferResult!.IsFullyVerified);
        Assert.Equal(vm.LastTransferResult.AuditResult!.SummaryMessage, vm.StatusMessage);
        Assert.Equal(100.0, vm.OverallProgressPercent);
        Assert.Equal(100.0, vm.ByteProgressPercent);
        Assert.Equal(ByteSizeFormatter.FormatDecimal(0), vm.TempUsedText);
        Assert.Equal(ByteSizeFormatter.FormatDecimal(0), vm.TempReservedText);
        Assert.Empty(vm.ActiveTransfers);
        Assert.NotEmpty(vm.ItemProgressText);
        Assert.NotEmpty(vm.ByteProgressText);
        Assert.NotEmpty(vm.ElapsedText);

        // Verify LogViewerViewModel loads per-stage timing columns from SQLite
        var logVm = new LogViewerViewModel(dialog, vm.LastTransferResult.Records, repo, vm.LastTransferResult.JobId);
        await logVm.RefreshAsync();
        var fileLogEntry = Assert.Single(logVm.FilteredEntries, e => e.FileName == "hello.bin");
        Assert.NotEqual("-", fileLogEntry.DownloadDurationDisplay);
        Assert.NotEqual("-", fileLogEntry.UploadDurationDisplay);
        Assert.NotEqual("-", fileLogEntry.VerifyDurationDisplay);
        Assert.NotEqual("-", fileLogEntry.TotalDurationDisplay);

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ExportCsvCommand).ExecuteAsync();
        Assert.True(File.Exists(dialog.SaveFileToReturn));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("11")]
    [InlineData("abc")]
    [InlineData("2.5")]
    public async Task MainViewModel_RejectsParallelismOutside1To10Range(string invalidParallelism)
    {
        _server.AddFolder("src-root", "RangeSource", "root");
        _server.AddFolder("dest-root", "RangeDest", "root");

        var store = new DpapiSecretStore(Path.Combine(_tempDir, $"secrets-range-{invalidParallelism}"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var dialog = new FakeDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret"),
            ConfirmStartResult = true
        };
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"ui-range-{invalidParallelism}.db"));
        var vm = new MainViewModel(store, oauth, dialog, disk, _server.DriveEndpoints, new HttpClient(), repo);
        vm.TempFolderPath = Path.Combine(_tempDir, $"vm-range-temp-{invalidParallelism}");
        vm.MaxQuotaGbText = "1";
        vm.MaxParallelismText = invalidParallelism;

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "vm-src@example.com";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "vm-dst@example.com";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        vm.SourceFolderInput = "src-root";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.StartCommand).ExecuteAsync();

        Assert.Equal(UiStrings.ErrorInvalidParallelismRange, dialog.LastErrorMessage);
        Assert.Null(vm.LastTransferResult);
    }

    [Fact]
    public async Task MainViewModel_WithOnHoldItem_DisplaysAuditHoldSummaryNotCompleteSuccess()
    {
        _server.AddFolder("src-root", "HoldSource", "root");
        _server.AddFile("file-1", "ok.bin", [1, 2, 3], "src-root");
        _server.AddGoogleDoc("doc-1", "DocOnHold", "src-root");
        _server.AddFolder("dest-root", "HoldDest", "root");

        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets-hold"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var dialog = new FakeDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret"),
            ConfirmStartResult = true
        };
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "ui-hold-test.db"));
        var vm = new MainViewModel(store, oauth, dialog, disk, _server.DriveEndpoints, new HttpClient(), repo);
        vm.TempFolderPath = Path.Combine(_tempDir, "vm-hold-temp");
        vm.MaxQuotaGbText = "1";

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "vm-src@example.com";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "vm-dst@example.com";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        vm.SourceFolderInput = "src-root";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dest-root";
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.StartCommand).ExecuteAsync();

        Assert.NotNull(vm.LastTransferResult);
        Assert.False(vm.LastTransferResult!.IsFullyVerified);
        Assert.Equal(DriveCopy.Core.Transfer.JobCompletionOutcome.CompletedWithHolds, vm.LastTransferResult.AuditResult!.Outcome);
        Assert.Equal(vm.LastTransferResult.AuditResult.SummaryMessage, vm.StatusMessage);
        Assert.DoesNotContain("完全成功:", vm.StatusMessage);
    }

    private static string FindDriveCopyAppDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "DriveCopy.App");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/DriveCopy.App.");
    }

    [GeneratedRegex(@"[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF]")]
    private static partial Regex JapaneseCharRegex();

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

    private sealed class FakeDialogService : IDialogService
    {
        public OAuthClientConfig? ConfigToReturn { get; set; }
        public bool ConfirmStartResult { get; set; }
        public string? SaveFileToReturn { get; set; }
        public string? LastErrorMessage { get; private set; }

        public void ShowError(string message) => LastErrorMessage = message;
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
        public string? SelectSaveFile(string filter, string defaultFileName) => SaveFileToReturn;
    }
}
