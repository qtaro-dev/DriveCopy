using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.App.Views;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class FolderPickerAndSubfolderTests : IAsyncLifetime
{
    private static readonly object s_staInitLock = new();
    private static Dispatcher? s_sharedStaDispatcher;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyFolderPickerTests", Guid.NewGuid().ToString("N"));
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
    public async Task MultiLevelNavigation_DuplicateNames_AndGoUpToOpaqueRoot_PreservesMyDriveAndDisablesGoUp()
    {
        var fake = new FakeFolderDriveClient("0AI-OPAQUE-ROOT");
        fake.AddFolder("f-photo", "PhotoData", "0AI-OPAQUE-ROOT");
        fake.AddFolder("f-dup-b", "重複フォルダ", "f-photo");
        fake.AddFolder("f-dup-a", "重複フォルダ", "f-photo");
        fake.AddFolder("f-a", "あ行", "f-photo");
        fake.AddFolder("f-a-sub", "2026", "f-a");
        // Duplicate folder name at another level with distinct ID
        fake.AddFolder("f-a-dup", "重複フォルダ", "f-a-sub");

        var vm = new FolderPickerViewModel(fake, AccountRole.Source);
        await vm.InitializeAsync();

        Assert.True(vm.IsAtRoot);
        Assert.Equal(CoreStrings.MyDriveRootName, vm.CurrentPathDisplay);
        Assert.False(vm.GoUpCommand.CanExecute(null));
        Assert.False(vm.SelectCurrentCommand.CanExecute(null));

        var photo = Assert.Single(vm.ChildFolders, f => f.Id == "f-photo");
        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(photo);

        Assert.False(vm.IsAtRoot);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", vm.CurrentPathDisplay);
        Assert.True(vm.GoUpCommand.CanExecute(null));
        Assert.True(vm.SelectCurrentCommand.CanExecute(null));

        // Duplicate-named siblings sorted by Name then Id
        var dupes = vm.ChildFolders.Where(f => f.Name == "重複フォルダ").ToList();
        Assert.Equal(["f-dup-a", "f-dup-b"], dupes.Select(d => d.Id).ToArray());

        var aRow = Assert.Single(vm.ChildFolders, f => f.Id == "f-a");
        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(aRow);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", vm.CurrentPathDisplay);

        var y2026 = Assert.Single(vm.ChildFolders, f => f.Id == "f-a-sub");
        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(y2026);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行 / 2026", vm.CurrentPathDisplay);

        // Navigate back up step by step to opaque root ID
        await ((AsyncRelayCommand)vm.GoUpCommand).ExecuteAsync();
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", vm.CurrentPathDisplay);
        await ((AsyncRelayCommand)vm.GoUpCommand).ExecuteAsync();
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", vm.CurrentPathDisplay);
        await ((AsyncRelayCommand)vm.GoUpCommand).ExecuteAsync();

        Assert.True(vm.IsAtRoot);
        Assert.Equal(CoreStrings.MyDriveRootName, vm.CurrentPathDisplay);
        Assert.False(vm.GoUpCommand.CanExecute(null));
    }

    [Fact]
    public async Task PaginationOver250Subfolders_ExcludesTrashed_AndRequestsPageSize1000()
    {
        var fake = new FakeFolderDriveClient("0AI-ROOT") { MaxItemsPerPage = 100 };
        fake.AddFolder("parent-260", "ManyFolders", "0AI-ROOT");

        for (var i = 1; i <= 260; i++)
        {
            fake.AddFolder($"sub-{i:D3}", $"Folder_{i:D3}", "parent-260");
        }

        for (var t = 1; t <= 5; t++)
        {
            fake.AddFolder($"trashed-{t}", $"Trashed_{t}", "parent-260", trashed: true);
        }

        var vm = new FolderPickerViewModel(fake, AccountRole.Source);
        await vm.InitializeAsync();

        var parent = Assert.Single(vm.ChildFolders, f => f.Id == "parent-260");
        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(parent);

        Assert.Equal(260, vm.ChildFolders.Count);
        Assert.DoesNotContain(vm.ChildFolders, f => f.Name.StartsWith("Trashed_", StringComparison.Ordinal));
        Assert.All(fake.RequestedPageSizes, ps => Assert.Equal(DriveTreeScanner.MaxDrivePageSize, ps));
        Assert.True(fake.RequestedPageSizes.Count >= 3);
    }

    [Fact]
    public void FolderPickerWindow_LightAndDark_DoubleClickEnterLeafAndSelectCurrentParent()
    {
        RunOnSta(() =>
        {
            foreach (var isDark in new[] { false, true })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);

                var fake = new FakeFolderDriveClient("0AI-ROOT");
                fake.AddFolder("f-photo", "PhotoData", "0AI-ROOT");
                fake.AddFolder("f-a", "あ行", "f-photo");
                fake.AddFolder("f-b", "か行", "f-photo");

                var vm = new FolderPickerViewModel(fake, AccountRole.Source, uiDispatcher: Dispatcher.CurrentDispatcher);
                var win = new FolderPickerWindow(vm)
                {
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000
                };

                try
                {
                    win.Show();
                    PumpUntil(() => !vm.IsLoading && vm.ChildFolders.Count == 1);

                    // Verify double-click on empty area does NOT navigate
                    var listBox = Assert.IsType<ListBox>(win.FindName("FoldersListBox"));
                    listBox.ApplyTemplate();
                    listBox.UpdateLayout();

                    RaiseMouseDoubleClick(listBox, listBox);
                    PumpDispatcher();
                    Assert.True(vm.IsAtRoot);
                    Assert.Equal(CoreStrings.MyDriveRootName, vm.CurrentPathDisplay);

                    // Double-click on actual ListBoxItem (inside TextBlock/Run) navigates into PhotoData
                    var photoItem = Assert.IsType<ListBoxItem>(listBox.ItemContainerGenerator.ContainerFromIndex(0));
                    var textBlock = FindVisualDescendant<TextBlock>(photoItem)!;
                    DependencyObject clickSource = textBlock.Inlines.FirstInline is Run run ? run : textBlock;
                    RaiseMouseDoubleClick(listBox, clickSource);
                    PumpUntil(() => !vm.IsLoading && vm.CurrentPathDisplay.EndsWith("PhotoData", StringComparison.Ordinal));
                    Assert.Equal(2, vm.ChildFolders.Count);

                    // Highlight child "あ行" without opening it, then click "このフォルダを選択" -> confirms PhotoData, NOT child!
                    vm.SelectedChildFolder = vm.ChildFolders.First(f => f.Id == "f-a");
                    PumpDispatcher();

                    var selectedWhileChildHighlighted = new FolderPickerViewModel(fake, AccountRole.Source, uiDispatcher: Dispatcher.CurrentDispatcher);
                    // Test directly on the live window VM by invoking SelectCurrentCommand
                    ((AsyncRelayCommand)vm.SelectCurrentCommand).Execute(null);
                    PumpUntil(() => vm.SelectedResolvedFolder is not null);
                    Assert.Equal("f-photo", vm.SelectedResolvedFolder!.Id);
                    Assert.Equal("PhotoData", vm.SelectedResolvedFolder.Name);
                    Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", vm.SelectedResolvedFolder.FullPath);
                }
                finally
                {
                    if (win.IsVisible)
                    {
                        win.Close();
                    }
                    PumpDispatcher();
                }

                // Second window instance: test Enter key navigation into leaf folder (0 subfolders) + selection
                var vm2 = new FolderPickerViewModel(fake, AccountRole.Source, uiDispatcher: Dispatcher.CurrentDispatcher);
                var win2 = new FolderPickerWindow(vm2)
                {
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000
                };

                try
                {
                    win2.Show();
                    PumpUntil(() => !vm2.IsLoading && vm2.ChildFolders.Count == 1);

                    var listBox2 = Assert.IsType<ListBox>(win2.FindName("FoldersListBox"));
                    vm2.SelectedChildFolder = vm2.ChildFolders[0]; // PhotoData
                    PumpDispatcher();

                    RaiseEnterKey(listBox2);
                    PumpUntil(() => !vm2.IsLoading && vm2.CurrentPathDisplay.EndsWith("PhotoData", StringComparison.Ordinal));

                    vm2.SelectedChildFolder = vm2.ChildFolders.First(f => f.Id == "f-a");
                    PumpDispatcher();

                    RaiseEnterKey(listBox2);
                    PumpUntil(() => !vm2.IsLoading && vm2.CurrentPathDisplay.EndsWith("あ行", StringComparison.Ordinal));

                    Assert.Empty(vm2.ChildFolders);
                    Assert.Equal(UiStrings.FolderPickerEmptyLeafHint, vm2.StatusText);
                    Assert.True(vm2.SelectCurrentCommand.CanExecute(null));

                    ((AsyncRelayCommand)vm2.SelectCurrentCommand).Execute(null);
                    PumpUntil(() => vm2.SelectedResolvedFolder is not null);
                    Assert.Equal("f-a", vm2.SelectedResolvedFolder!.Id);
                    Assert.Equal("あ行", vm2.SelectedResolvedFolder.Name);
                    Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", vm2.SelectedResolvedFolder.FullPath);
                }
                finally
                {
                    if (win2.IsVisible)
                    {
                        win2.Close();
                    }
                    PumpDispatcher();
                }
            }
        });
    }

    [Fact]
    public async Task SourceCannotSelectRoot_InPickerAndMainViewModel_DestinationAllowsRoot()
    {
        var fake = new FakeFolderDriveClient("0AI-ROOT");
        fake.AddFolder("f-sub", "SubFolder", "0AI-ROOT");

        // Picker: Source rejects root
        var sourcePicker = new FolderPickerViewModel(fake, AccountRole.Source);
        await sourcePicker.InitializeAsync();
        Assert.False(sourcePicker.IsDestinationMode);
        Assert.False(sourcePicker.SelectCurrentCommand.CanExecute(null));
        Assert.Equal(UiStrings.FolderPickerSourceRootHint, sourcePicker.StatusText);

        await ((AsyncRelayCommand)sourcePicker.SelectCurrentCommand).ExecuteAsync();
        Assert.Null(sourcePicker.SelectedResolvedFolder);

        // Picker: Destination allows root
        var destPicker = new FolderPickerViewModel(fake, AccountRole.Destination);
        await destPicker.InitializeAsync();
        Assert.True(destPicker.IsDestinationMode);
        Assert.True(destPicker.SelectCurrentCommand.CanExecute(null));
        Assert.Equal(UiStrings.FolderPickerDestRootHint, destPicker.StatusText);

        await ((AsyncRelayCommand)destPicker.SelectCurrentCommand).ExecuteAsync();
        Assert.NotNull(destPicker.SelectedResolvedFolder);
        Assert.Equal("0AI-ROOT", destPicker.SelectedResolvedFolder!.Id);
        Assert.Equal(CoreStrings.MyDriveRootName, destPicker.SelectedResolvedFolder.FullPath);

        // MainViewModel.ResolveFolderAsync rejects "root" and opaque root ID for Source, allows for Destination
        _server.AddFolder("real-sub", "RealSub", "root");
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets-root-guard"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var dialog = new RecordingDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret")
        };
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "root-guard.db"));
        var mainVm = new MainViewModel(store, oauth, dialog, new TestDiskSpaceProvider(50_000_000_000L), _server.DriveEndpoints, new HttpClient(), repo);

        await ((AsyncRelayCommand)mainVm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "src@example.com";
        await ((AsyncRelayCommand)mainVm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "dst@example.com";
        await ((AsyncRelayCommand)mainVm.AuthenticateDestCommand).ExecuteAsync();

        mainVm.SourceFolderInput = "root";
        await ((AsyncRelayCommand)mainVm.ResolveSourceFolderCommand).ExecuteAsync();
        Assert.Equal(UiStrings.ErrorSourceCannotSelectRoot, dialog.LastErrorMessage);
        Assert.Equal(string.Empty, mainVm.SourceFolderResolvedName);

        // Destination root works
        mainVm.DestFolderInput = "root";
        await ((AsyncRelayCommand)mainVm.ResolveDestFolderCommand).ExecuteAsync();
        Assert.Equal(CoreStrings.MyDriveRootName, mainVm.DestFolderResolvedName);

        // Source subfolder URL works
        mainVm.SourceFolderInput = "https://drive.google.com/drive/folders/real-sub";
        await ((AsyncRelayCommand)mainVm.ResolveSourceFolderCommand).ExecuteAsync();
        Assert.Equal("RealSub", mainVm.SourceFolderResolvedName);
    }

    [Fact]
    public async Task NewFolderCreation_DestinationOnly_AndDuplicatePrevention_WorksInRootAndSubfolders()
    {
        var fake = new FakeFolderDriveClient("0AI-ROOT");
        fake.AddFolder("f-existing", "ExistingDest", "0AI-ROOT");
        fake.AddFolder("f-sub", "SubTarget", "0AI-ROOT");

        // Source blocks CreateFolderCommand
        var sourceVm = new FolderPickerViewModel(fake, AccountRole.Source);
        await sourceVm.InitializeAsync();
        Assert.False(sourceVm.IsDestinationMode);
        Assert.False(sourceVm.CreateFolderCommand.CanExecute(null));
        sourceVm.NewFolderName = "ShouldNotCreate";
        await ((AsyncRelayCommand)sourceVm.CreateFolderCommand).ExecuteAsync();
        Assert.Equal(0, fake.CreateFolderCallCount);

        // STA UI verification of New Folder panel visibility (Collapsed on Source, Visible on Destination)
        RunOnSta(() =>
        {
            using var themeSvc = CreateThemeService(isDark: false);
            EnsureApplicationWithTheme(themeSvc);

            var srcWin = new FolderPickerWindow(new FolderPickerViewModel(fake, AccountRole.Source))
            {
                ShowActivated = false,
                Left = -20000,
                Top = -20000
            };
            var dstWin = new FolderPickerWindow(new FolderPickerViewModel(fake, AccountRole.Destination))
            {
                ShowActivated = false,
                Left = -20000,
                Top = -20000
            };

            try
            {
                srcWin.Show();
                dstWin.Show();
                PumpDispatcher();

                var srcTextBox = FindVisualDescendant<TextBox>(srcWin);
                var dstTextBox = FindVisualDescendant<TextBox>(dstWin);
                Assert.NotNull(srcTextBox);
                Assert.NotNull(dstTextBox);
                Assert.False(srcTextBox!.IsVisible);
                Assert.True(dstTextBox!.IsVisible);
            }
            finally
            {
                srcWin.Close();
                dstWin.Close();
                PumpDispatcher();
            }
        });

        var dialog = new RecordingDialogService();
        var destVm = new FolderPickerViewModel(fake, AccountRole.Destination, dialogService: dialog);
        await destVm.InitializeAsync();
        Assert.True(destVm.IsDestinationMode);

        // Empty name validation
        destVm.NewFolderName = "   ";
        await ((AsyncRelayCommand)destVm.CreateFolderCommand).ExecuteAsync();
        Assert.True(destVm.HasError);
        Assert.Equal(UiStrings.ErrorNewFolderNameEmpty, destVm.StatusText);
        Assert.Equal(0, fake.CreateFolderCallCount);

        // Duplicate detected in current ChildFolders (case-insensitive)
        destVm.NewFolderName = "existingdest";
        await ((AsyncRelayCommand)destVm.CreateFolderCommand).ExecuteAsync();
        Assert.Equal(0, fake.CreateFolderCallCount);
        Assert.Equal(UiStrings.Format(UiStrings.WarningDuplicateFolderExistsFormat, "existingdest"), dialog.LastWarningMessage);
        Assert.Equal("f-existing", destVm.SelectedChildFolder?.Id);

        // Create new folder in root -> refreshes and selects created folder
        destVm.NewFolderName = " 新規コピー先 ";
        await ((AsyncRelayCommand)destVm.CreateFolderCommand).ExecuteAsync();
        Assert.Equal(1, fake.CreateFolderCallCount);
        Assert.Equal(string.Empty, destVm.NewFolderName);
        Assert.False(destVm.HasError);
        Assert.NotNull(destVm.SelectedChildFolder);
        Assert.Equal("新規コピー先", destVm.SelectedChildFolder!.Name);
        Assert.Equal(UiStrings.Format(UiStrings.FolderPickerCreatedSuccessFormat, "新規コピー先"), destVm.StatusText);

        // Navigate into SubTarget and test out-of-band server duplicate detection
        var sub = Assert.Single(destVm.ChildFolders, f => f.Id == "f-sub");
        await ((AsyncRelayCommand)destVm.OpenChildCommand).ExecuteAsync(sub);
        fake.AddFolder("f-remote-dup", "RemoteCreated", "f-sub");

        destVm.NewFolderName = "RemoteCreated";
        await ((AsyncRelayCommand)destVm.CreateFolderCommand).ExecuteAsync();
        Assert.Equal(1, fake.CreateFolderCallCount); // Still 1!
        Assert.Equal("f-remote-dup", destVm.SelectedChildFolder?.Id);
        Assert.Equal(UiStrings.Format(UiStrings.WarningDuplicateFolderExistsFormat, "RemoteCreated"), dialog.LastWarningMessage);

        // Create valid folder inside subfolder
        destVm.NewFolderName = "あ行専用";
        await ((AsyncRelayCommand)destVm.CreateFolderCommand).ExecuteAsync();
        Assert.Equal(2, fake.CreateFolderCallCount);
        Assert.Equal("あ行専用", destVm.SelectedChildFolder?.Name);
        Assert.False(destVm.HasError);
    }

    [Fact]
    public async Task ApiErrorRecovery_PreservesState_AndNotifyDialogClosed_SuppressesPostCloseMutations()
    {
        var fake = new FakeFolderDriveClient("0AI-ROOT");
        fake.AddFolder("f-photo", "PhotoData", "0AI-ROOT");
        fake.AddFolder("f-a", "あ行", "f-photo");

        var vm = new FolderPickerViewModel(fake, AccountRole.Source);
        await vm.InitializeAsync();
        var photo = Assert.Single(vm.ChildFolders, f => f.Id == "f-photo");
        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(photo);

        var childA = Assert.Single(vm.ChildFolders, f => f.Id == "f-a");
        fake.FailOnFolderId = "f-a";

        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(childA);

        // State at PhotoData must remain completely intact!
        Assert.True(vm.HasError);
        Assert.Contains(UiStrings.Format(UiStrings.FolderPickerLoadErrorFormat, string.Empty), vm.StatusText, StringComparison.Ordinal);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", vm.CurrentPathDisplay);
        Assert.Single(vm.ChildFolders, f => f.Id == "f-a");

        // Retry RefreshCommand after clearing failure succeeds
        fake.FailOnFolderId = null;
        await ((AsyncRelayCommand)vm.RefreshCommand).ExecuteAsync();
        Assert.False(vm.HasError);
        Assert.Single(vm.ChildFolders, f => f.Id == "f-a");

        // Unwalkable ancestor fallback preserves full navigation path
        fake.ThrowOnParentWalkId = "0AI-ROOT";
        await ((AsyncRelayCommand)vm.OpenChildCommand).ExecuteAsync(childA);
        await ((AsyncRelayCommand)vm.SelectCurrentCommand).ExecuteAsync();
        Assert.NotNull(vm.SelectedResolvedFolder);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", vm.SelectedResolvedFolder!.FullPath);

        // Close-during-load suppresses mutations
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedClient = new FakeFolderDriveClient("0AI-ROOT") { ListDelayGate = gate.Task };
        gatedClient.AddFolder("f-1", "DelayedFolder", "0AI-ROOT");

        var closedVm = new FolderPickerViewModel(gatedClient, AccountRole.Destination);
        var initTask = closedVm.InitializeAsync();
        closedVm.NotifyDialogClosed();
        gate.TrySetResult();
        await initTask;

        Assert.Empty(closedVm.ChildFolders);
        Assert.Null(closedVm.SelectedResolvedFolder);
    }

    [Fact]
    public async Task EndToEndSegmentedMigration_PhotoDataSubfolder_VerifiesSha256AndStructureMatch()
    {
        // Setup source: root / PhotoData / {あ行 (2 files), か行 (1 file), さ行 (1 file)}
        // Setup dest:   root / PhotoData (pre-existing target parent)
        _server.AddFolder("src-photodata", "PhotoData", "root");
        _server.AddFolder("src-a", "あ行", "src-photodata");
        _server.AddFolder("src-ka", "か行", "src-photodata");
        _server.AddFolder("src-sa", "さ行", "src-photodata");
        _server.AddFile("src-file-1", "a01.jpg", Encoding.UTF8.GetBytes("photo-a01-payload"), "src-a", "image/jpeg");
        _server.AddFile("src-file-2", "a02.jpg", Encoding.UTF8.GetBytes("photo-a02-payload"), "src-a", "image/jpeg");
        _server.AddFile("src-file-ka", "ka01.jpg", Encoding.UTF8.GetBytes("photo-ka01-payload"), "src-ka", "image/jpeg");
        _server.AddFile("src-file-sa", "sa01.jpg", Encoding.UTF8.GetBytes("photo-sa01-payload"), "src-sa", "image/jpeg");

        _server.AddFolder("dst-photodata", "PhotoData", "root");

        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets-e2e"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var clientConfig = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

        _server.NextAuthUserEmail = "src@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, clientConfig);
        _server.NextAuthUserEmail = "dst@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, clientConfig);

        var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, new HttpClient(), _server.DriveEndpoints);
        var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, new HttpClient(), _server.DriveEndpoints);

        // Pick source subfolder: マイドライブ -> PhotoData -> あ行
        var sourcePicker = new FolderPickerViewModel(sourceClient, AccountRole.Source);
        await sourcePicker.InitializeAsync();
        await ((AsyncRelayCommand)sourcePicker.OpenChildCommand).ExecuteAsync(
            sourcePicker.ChildFolders.First(f => f.Id == "src-photodata"));
        await ((AsyncRelayCommand)sourcePicker.OpenChildCommand).ExecuteAsync(
            sourcePicker.ChildFolders.First(f => f.Id == "src-a"));
        await ((AsyncRelayCommand)sourcePicker.SelectCurrentCommand).ExecuteAsync();
        var pickedSource = sourcePicker.SelectedResolvedFolder!;
        Assert.Equal("src-a", pickedSource.Id);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", pickedSource.FullPath);

        // Pick dest parent: マイドライブ -> PhotoData
        var destPicker = new FolderPickerViewModel(destClient, AccountRole.Destination);
        await destPicker.InitializeAsync();
        await ((AsyncRelayCommand)destPicker.OpenChildCommand).ExecuteAsync(
            destPicker.ChildFolders.First(f => f.Id == "dst-photodata"));
        await ((AsyncRelayCommand)destPicker.SelectCurrentCommand).ExecuteAsync();
        var pickedDest = destPicker.SelectedResolvedFolder!;
        Assert.Equal("dst-photodata", pickedDest.Id);

        // Scan and transfer
        var scanner = new DriveTreeScanner();
        var scanSummary = await scanner.ScanAsync(sourceClient, pickedSource.Id);
        Assert.Equal(1, scanSummary.TotalFolderCount);
        Assert.Equal(2, scanSummary.TotalBinaryFileCount);

        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "segmented.db"));
        var quota = new TempQuotaManager(Path.Combine(_tempDir, "temp-e2e"), 1_000_000_000L, new TestDiskSpaceProvider(50_000_000_000L));
        var engine = new TransferEngine(sourceClient, destClient, quota, secretStore: store, repository: repo);

        var result = await engine.ExecuteAndPersistAsync(scanSummary, pickedDest, new TransferOptions
        {
            JobId = Guid.NewGuid().ToString("N"),
            DownloadParallelism = 2,
            UploadParallelism = 2,
            VerifyParallelism = 2
        });

        Assert.True(result.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, result.AuditResult!.Outcome);

        // Verify destination has ONLY PhotoData / あ行 / {a01.jpg, a02.jpg}, never か行/さ行
        var destChildren = await destClient.ListFilesPageAsync("'dst-photodata' in parents and trashed = false", null, 100);
        var copiedARow = Assert.Single(destChildren.Files, f => f.IsFolder && f.Name == "あ行");
        Assert.DoesNotContain(destChildren.Files, f => f.Name is "か行" or "さ行");

        var copiedFiles = await destClient.ListFilesPageAsync($"'{copiedARow.Id}' in parents and trashed = false", null, 100);
        Assert.Equal(["a01.jpg", "a02.jpg"], copiedFiles.Files.Select(f => f.Name).OrderBy(n => n).ToArray());

        // Structure comparison confirms full match
        var comp = await JobStructureComparisonService.CompareAsync(result.JobId, result.Records, pickedDest.Id, destClient);
        Assert.True(comp.IsStructureFullyMatched);
        Assert.Equal(0, comp.MissingCount);
        Assert.Equal(0, comp.MismatchCount);
    }

    [Fact]
    public async Task FolderPathPersistence_RestoresSourceDestAndTempFolder_OnRestart()
    {
        _server.AddFolder("src-pd", "PhotoData", "root");
        _server.AddFolder("src-agyo", "あ行", "src-pd");
        _server.AddFolder("dst-pd", "PhotoData", "root");

        var secretsDir = Path.Combine(_tempDir, "secrets-persist");
        var dbPath = Path.Combine(_tempDir, "persist-folders.db");
        var settingsPath = Path.Combine(_tempDir, "ui-settings-persist.json");
        var customTempDir = Path.Combine(_tempDir, "custom-temp-workspace");

        var store1 = new DpapiSecretStore(secretsDir);
        var oauth1 = new GoogleOAuthService(store1, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var settings1 = new AppSettingsService(settingsPath);
        var dialog1 = new RecordingDialogService
        {
            ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret")
        };

        var vm1 = new MainViewModel(
            store1,
            oauth1,
            dialog1,
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            new SqliteJobRepository(dbPath),
            settingsService: settings1);

        await ((AsyncRelayCommand)vm1.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "src@example.com";
        await ((AsyncRelayCommand)vm1.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "dst@example.com";
        await ((AsyncRelayCommand)vm1.AuthenticateDestCommand).ExecuteAsync();

        vm1.SourceFolderInput = "src-agyo";
        await ((AsyncRelayCommand)vm1.ResolveSourceFolderCommand).ExecuteAsync();
        vm1.DestFolderInput = "dst-pd";
        await ((AsyncRelayCommand)vm1.ResolveDestFolderCommand).ExecuteAsync();
        vm1.TempFolderPath = customTempDir;

        var saved = settings1.Load();
        Assert.Equal("src-agyo", saved.LastSourceFolderId);
        Assert.Equal("あ行", saved.LastSourceFolderName);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", saved.LastSourceFolderPath);
        Assert.Equal("src@example.com", saved.LastSourceAccountEmail);
        Assert.Equal("dst-pd", saved.LastDestFolderId);
        Assert.Equal("PhotoData", saved.LastDestFolderName);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", saved.LastDestFolderPath);
        Assert.Equal("dst@example.com", saved.LastDestAccountEmail);
        Assert.Equal(customTempDir, saved.LastTempFolderPath);

        // Fresh MainViewModel simulates app restart (with defaultTempFolderPath: null so TempFolderPath restores from settings!)
        var store2 = new DpapiSecretStore(secretsDir);
        var oauth2 = new GoogleOAuthService(store2, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var vm2 = new MainViewModel(
            store2,
            oauth2,
            new RecordingDialogService(),
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            new SqliteJobRepository(dbPath),
            defaultTempFolderPath: null,
            settingsService: new AppSettingsService(settingsPath));

        await vm2.InitializeAsync();

        Assert.Equal("src-agyo", vm2.SourceFolderInput);
        Assert.Equal("あ行", vm2.SourceFolderResolvedName);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", vm2.SourceFolderResolvedPath);
        Assert.Equal("dst-pd", vm2.DestFolderInput);
        Assert.Equal("PhotoData", vm2.DestFolderResolvedName);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", vm2.DestFolderResolvedPath);
        Assert.Equal(customTempDir, vm2.TempFolderPath);
        Assert.True(vm2.ScanCommand.CanExecute(null));
        Assert.True(vm2.CompareDrivesCommand.CanExecute(null));
    }

    [Fact]
    public async Task NewerSavedFolders_OverrideOlderSqliteJob_AndResetStaleScanWhileKeepingLogs()
    {
        _server.AddFolder("old-src", "OldSource", "root");
        _server.AddFolder("old-dst", "OldDest", "root");
        _server.AddFolder("new-src", "PhotoData", "root");
        _server.AddFolder("new-dst", "PhotoData", "root");

        var secretsDir = Path.Combine(_tempDir, "secrets-override");
        var dbPath = Path.Combine(_tempDir, "override.db");
        var settingsPath = Path.Combine(_tempDir, "ui-override.json");

        var store = new DpapiSecretStore(secretsDir);
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");
        await oauth.SaveClientConfigAsync(cfg);
        _server.NextAuthUserEmail = "src@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);
        _server.NextAuthUserEmail = "dst@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var repo = new SqliteJobRepository(dbPath);
        await repo.InitializeAsync();
        var oldTime = DateTimeOffset.UtcNow.AddHours(-2);
        var oldJob = new PersistedJobRecord(
            "old-job-1",
            "old-src", "OldSource", "マイドライブ / OldSource",
            "old-dst", "OldDest", "マイドライブ / OldDest",
            Path.Combine(_tempDir, "old-temp"),
            1_000_000_000L,
            5,
            OversizeFilePolicy.Hold,
            DestinationConflictPolicy.CreateDistinctName,
            JobStatus.CompletedVerified,
            oldTime,
            oldTime);
        await repo.CreateJobWithItemsAsync(oldJob, [
            new PersistedJobItemRecord(
                "old-job-1", "old-src", "root", "OldSource", "OldSource",
                DriveFileMetadata.FolderMimeType, ItemTransferKind.Folder, 0, null, null, null, null,
                "dest-old-src", "OldSource", TransferItemState.Verified, null, null, null, null, null, null,
                0, null, null, oldTime)
        ]);

        // User opens app and resolves new folders (newer than oldJob.UpdatedAtUtc) without running a transfer
        var settings1 = new AppSettingsService(settingsPath);
        var vm1 = new MainViewModel(
            store,
            oauth,
            new RecordingDialogService(),
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            repo,
            settingsService: settings1);
        await vm1.InitializeAsync();

        vm1.SourceFolderInput = "new-src";
        await ((AsyncRelayCommand)vm1.ResolveSourceFolderCommand).ExecuteAsync();
        vm1.DestFolderInput = "new-dst";
        await ((AsyncRelayCommand)vm1.ResolveDestFolderCommand).ExecuteAsync();

        // Restart: new folders win over old SQLite job; stale scan/progress cleared; logs remain openable
        var vm2 = new MainViewModel(
            store,
            oauth,
            new RecordingDialogService(),
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            new SqliteJobRepository(dbPath),
            settingsService: new AppSettingsService(settingsPath));
        await vm2.InitializeAsync();

        Assert.Equal("new-src", vm2.SourceFolderInput);
        Assert.Equal("PhotoData", vm2.SourceFolderResolvedName);
        Assert.Equal("new-dst", vm2.DestFolderInput);
        Assert.Equal("PhotoData", vm2.DestFolderResolvedName);
        Assert.Equal(UiStrings.ScanStatusNotScanned, vm2.ScanStatusText);
        Assert.Equal(ScanStatusKind.NotScanned, vm2.ScanStatusKind);
        Assert.Equal(UiStrings.ProcessStateWaitingScan, vm2.CurrentProcessStateText);
        Assert.Equal(0.0, vm2.OverallProgressPercent);
        Assert.True(vm2.OpenLogsCommand.CanExecute(null));
        Assert.True(vm2.ExportCsvCommand.CanExecute(null));
    }

    [Fact]
    public async Task DisconnectingOrDifferentEmail_DoesNotRestorePreviousAccountSavedFolder()
    {
        _server.AddFolder("src-folder", "MyPhotos", "root");
        _server.AddFolder("dst-folder", "DestPhotos", "root");

        var secretsDir = Path.Combine(_tempDir, "secrets-email-guard");
        var dbPath = Path.Combine(_tempDir, "email-guard.db");
        var settingsPath = Path.Combine(_tempDir, "ui-email-guard.json");

        var store = new DpapiSecretStore(secretsDir);
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var settings = new AppSettingsService(settingsPath);
        var vm = new MainViewModel(
            store,
            oauth,
            new RecordingDialogService
            {
                ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret")
            },
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            new SqliteJobRepository(dbPath),
            settingsService: settings);

        await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "alice@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "dest@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        vm.SourceFolderInput = "src-folder";
        await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
        vm.DestFolderInput = "dst-folder";
        await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

        // Disconnect source clears saved source folder
        await ((AsyncRelayCommand)vm.DisconnectSourceCommand).ExecuteAsync();
        var afterDisconnect = settings.Load();
        Assert.Null(afterDisconnect.LastSourceFolderId);
        Assert.Equal("dst-folder", afterDisconnect.LastDestFolderId);

        // Manually write a saved folder belonging to alice@example.com, then authenticate as bob@example.com
        settings.Save(afterDisconnect with
        {
            LastSourceFolderId = "src-folder",
            LastSourceFolderName = "MyPhotos",
            LastSourceFolderPath = "マイドライブ / MyPhotos",
            LastSourceAccountEmail = "alice@example.com",
            LastFolderUpdatedAtUtc = DateTimeOffset.UtcNow
        });

        _server.NextAuthUserEmail = "bob@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        Assert.Equal(string.Empty, vm.SourceFolderResolvedName);

        // Restart as bob@example.com also does NOT restore alice's folder
        var vm2 = new MainViewModel(
            store,
            oauth,
            new RecordingDialogService(),
            new TestDiskSpaceProvider(50_000_000_000L),
            _server.DriveEndpoints,
            new HttpClient(),
            new SqliteJobRepository(dbPath),
            settingsService: new AppSettingsService(settingsPath));
        await vm2.InitializeAsync();
        Assert.Equal(string.Empty, vm2.SourceFolderResolvedName);
        Assert.Equal("DestPhotos", vm2.DestFolderResolvedName);
    }

    [Fact]
    public async Task FolderPickerViewModel_WithInitialFolderId_OpensAtSubfolderAndWalksUp_AndInvalidIdFallsBackToRoot()
    {
        var fake = new FakeFolderDriveClient("0AI-ROOT");
        fake.AddFolder("pd-id", "PhotoData", "0AI-ROOT");
        fake.AddFolder("agyo-id", "あ行", "pd-id");
        fake.AddFolder("leaf-id", "2026", "agyo-id");

        var vm = new FolderPickerViewModel(fake, AccountRole.Source, initialFolderId: "agyo-id");
        await vm.InitializeAsync();

        Assert.False(vm.IsAtRoot);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData / あ行", vm.CurrentPathDisplay);
        Assert.Single(vm.ChildFolders, f => f.Id == "leaf-id");
        Assert.True(vm.GoUpCommand.CanExecute(null));
        Assert.True(vm.SelectCurrentCommand.CanExecute(null));

        // Walk up: あ行 -> PhotoData -> マイドライブ
        await ((AsyncRelayCommand)vm.GoUpCommand).ExecuteAsync();
        Assert.Equal($"{CoreStrings.MyDriveRootName} / PhotoData", vm.CurrentPathDisplay);

        await ((AsyncRelayCommand)vm.GoUpCommand).ExecuteAsync();
        Assert.True(vm.IsAtRoot);
        Assert.Equal(CoreStrings.MyDriveRootName, vm.CurrentPathDisplay);
        Assert.False(vm.GoUpCommand.CanExecute(null));

        // Invalid / deleted initialFolderId falls back cleanly to マイドライブ
        var invalidVm = new FolderPickerViewModel(fake, AccountRole.Destination, initialFolderId: "deleted-missing-id");
        await invalidVm.InitializeAsync();
        Assert.True(invalidVm.IsAtRoot);
        Assert.Equal(CoreStrings.MyDriveRootName, invalidVm.CurrentPathDisplay);
        Assert.Single(invalidVm.ChildFolders, f => f.Id == "pd-id");
    }

    [Fact]
    public void FolderPickerWindow_ListBoxWhileLoading_UsesThemeDisabledBrushesInDarkAndLightModes()
    {
        RunOnSta(() =>
        {
            foreach (var isDark in new[] { true, false })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);

                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var listEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var fake = new FakeFolderDriveClient("0AI-ROOT")
                {
                    ListDelayGate = gate.Task,
                    ListEnteredSignal = listEntered
                };
                fake.AddFolder("f-photo", "PhotoData", "0AI-ROOT");

                var vm = new FolderPickerViewModel(fake, AccountRole.Source, uiDispatcher: Dispatcher.CurrentDispatcher);
                var win = new FolderPickerWindow(vm)
                {
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000
                };

                try
                {
                    win.Show();
                    PumpUntil(() => listEntered.Task.IsCompleted && vm.IsLoading);
                    win.UpdateLayout();
                    PumpDispatcher();

                    var listBox = Assert.IsType<ListBox>(win.FindName("FoldersListBox"));
                    Assert.False(listBox.IsEnabled);
                    listBox.ApplyTemplate();
                    var listBorder = Assert.IsType<Border>(listBox.Template.FindName("ListBorder", listBox));

                    var expectedDisabledBg = isDark ? Color.FromRgb(0x23, 0x27, 0x2E) : Color.FromRgb(0xE2, 0xE8, 0xF0);
                    var expectedDisabledBorder = isDark ? Color.FromRgb(0x3B, 0x43, 0x4F) : Color.FromRgb(0x94, 0xA3, 0xB8);
                    var expectedEnabledBg = isDark ? Color.FromRgb(0x1C, 0x21, 0x28) : Color.FromRgb(0xFF, 0xFF, 0xFF);

                    Assert.Equal(expectedDisabledBg, Assert.IsType<SolidColorBrush>(listBorder.Background).Color);
                    Assert.Equal(expectedDisabledBorder, Assert.IsType<SolidColorBrush>(listBorder.BorderBrush).Color);

                    gate.TrySetResult();
                    PumpUntil(() => !vm.IsLoading && vm.ChildFolders.Count == 1);
                    win.UpdateLayout();
                    PumpDispatcher();

                    Assert.True(listBox.IsEnabled);
                    Assert.Equal(expectedEnabledBg, Assert.IsType<SolidColorBrush>(listBorder.Background).Color);
                }
                finally
                {
                    gate.TrySetResult();
                    if (win.IsVisible)
                    {
                        win.Close();
                    }
                    PumpDispatcher();
                }
            }
        });
    }

    private static void RaiseMouseDoubleClick(ListBox listBox, DependencyObject originalSource)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Control.MouseDoubleClickEvent,
            Source = originalSource
        };
        listBox.RaiseEvent(args);
    }

    private static void RaiseEnterKey(UIElement target)
    {
        var source = PresentationSource.FromVisual(target) ?? new HwndSourceStub();
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Enter)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
            Source = target
        };
        target.RaiseEvent(args);
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                return typed;
            }

            var nested = FindVisualDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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

    private static void PumpUntil(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not satisfied within timeout.");
            }

            PumpDispatcher();
            Thread.Sleep(10);
        }

        PumpDispatcher();
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private sealed class HwndSourceStub : PresentationSource
    {
        public override Visual RootVisual { get; set; } = new DrawingVisual();
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => throw new NotSupportedException();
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
        public string? LastErrorMessage { get; private set; }
        public string? LastWarningMessage { get; private set; }

        public void ShowError(string message) => LastErrorMessage = message;
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) => LastWarningMessage = message;
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => ConfigToReturn;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => true;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowUserManualDialog(UserManualViewModel viewModel) { }
        public void ShowAboutDialog(AboutViewModel viewModel) { }
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }

    private sealed class FakeFolderDriveClient : IGoogleDriveClient
    {
        private sealed record StoredFolder(string Id, string Name, string? ParentId, bool Trashed);

        private readonly string _rootId;
        private readonly Dictionary<string, StoredFolder> _folders = new(StringComparer.Ordinal);
        private int _createSeq;

        public FakeFolderDriveClient(string rootId)
        {
            _rootId = rootId;
            _folders[rootId] = new StoredFolder(rootId, "My Drive", null, false);
        }

        public int MaxItemsPerPage { get; init; } = 1000;
        public List<int> RequestedPageSizes { get; } = [];
        public int CreateFolderCallCount { get; private set; }
        public string? FailOnFolderId { get; set; }
        public string? ThrowOnParentWalkId { get; set; }
        public Task? ListDelayGate { get; set; }
        public TaskCompletionSource? ListEnteredSignal { get; set; }

        public void AddFolder(string id, string name, string parentId, bool trashed = false)
        {
            _folders[id] = new StoredFolder(id, name, parentId, trashed);
        }

        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAboutInfo("Fake User", "fake@example.com"));

        public Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var lookupId = string.Equals(fileId, "root", StringComparison.OrdinalIgnoreCase) ? _rootId : fileId;
            if (FailOnFolderId is not null && string.Equals(lookupId, FailOnFolderId, StringComparison.Ordinal))
            {
                throw new HttpRequestException($"Simulated network error for {lookupId}");
            }

            if (ThrowOnParentWalkId is not null && string.Equals(lookupId, ThrowOnParentWalkId, StringComparison.Ordinal))
            {
                throw new DriveApiException("Simulated forbidden ancestor", HttpStatusCode.Forbidden, "forbidden", isPermanent: true);
            }

            if (!_folders.TryGetValue(lookupId, out var folder))
            {
                throw new DriveApiException($"Not found: {lookupId}", HttpStatusCode.NotFound, "notFound", isPermanent: true);
            }

            return Task.FromResult(new DriveFileMetadata
            {
                Id = folder.Id,
                Name = folder.Name,
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = folder.ParentId is null ? [] : [folder.ParentId]
            });
        }

        public async Task<DriveFileListPage> ListFilesPageAsync(
            string query,
            string? pageToken = null,
            int pageSize = 100,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestedPageSizes.Add(pageSize);

            if (ListDelayGate is not null)
            {
                ListEnteredSignal?.TrySetResult();
                await ListDelayGate.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var parentMatch = System.Text.RegularExpressions.Regex.Match(query, @"'([^']+)'\s+in\s+parents");
            var parentId = parentMatch.Success ? parentMatch.Groups[1].Value.Replace("\\'", "'", StringComparison.Ordinal) : _rootId;
            if (string.Equals(parentId, "root", StringComparison.OrdinalIgnoreCase))
            {
                parentId = _rootId;
            }

            var excludeTrashed = query.Contains("trashed = false", StringComparison.OrdinalIgnoreCase);

            var matches = _folders.Values
                .Where(f => string.Equals(f.ParentId, parentId, StringComparison.Ordinal) && (!excludeTrashed || !f.Trashed))
                .OrderBy(f => f.Id, StringComparer.Ordinal)
                .Select(f => new DriveFileMetadata
                {
                    Id = f.Id,
                    Name = f.Name,
                    MimeType = DriveFileMetadata.FolderMimeType,
                    Parents = f.ParentId is null ? [] : [f.ParentId]
                })
                .ToList();

            var offset = int.TryParse(pageToken, out var parsed) ? parsed : 0;
            var take = Math.Min(pageSize, MaxItemsPerPage);
            var page = matches.Skip(offset).Take(take).ToList();
            var next = offset + page.Count < matches.Count ? (offset + page.Count).ToString() : null;
            return new DriveFileListPage(page, next);
        }

        public Task<DriveFileMetadata> CreateFolderAsync(
            string name,
            string parentId,
            IReadOnlyDictionary<string, string>? appProperties = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreateFolderCallCount++;
            var resolvedParent = string.Equals(parentId, "root", StringComparison.OrdinalIgnoreCase) ? _rootId : parentId;
            var id = $"created-{++_createSeq}";
            _folders[id] = new StoredFolder(id, name, resolvedParent, false);
            return Task.FromResult(new DriveFileMetadata
            {
                Id = id,
                Name = name,
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = [resolvedParent],
                AppProperties = appProperties
            });
        }

        public Task DownloadToStreamAsync(string fileId, Stream destination, long? rangeStart = null, long? rangeEndInclusive = null, IProgress<long>? bytesDownloadedProgress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Uri> InitiateResumableUploadAsync(string fileName, string parentId, string mimeType, long totalSize, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ResumableUploadStatus> UploadChunkAsync(Uri sessionUri, ReadOnlyMemory<byte> chunk, long offset, long totalSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ResumableUploadStatus> UploadChunkStreamAsync(Uri sessionUri, Func<Stream> openStreamFunc, long offset, int length, long totalSize, IProgress<long>? bytesSentProgress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri sessionUri, long totalSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
