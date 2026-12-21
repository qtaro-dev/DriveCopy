using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
using DriveCopy.Core.Verification;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class AccountDriveComparisonTests : IAsyncLifetime
{
    private static readonly object s_staInitLock = new();
    private static Dispatcher? s_sharedStaDispatcher;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyAccountCompareTests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _sourceServer = null!;
    private MockGoogleServer _destServer = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _sourceServer = new MockGoogleServer();
        _destServer = new MockGoogleServer();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _sourceServer.DisposeAsync();
        await _destServer.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FullMatch_NestedTree_WithMd5AndSha256_MarksSafeToDeleteTrue()
    {
        _sourceServer.AddFolder("src-root", "PhotoData", "root");
        _sourceServer.AddFolder("src-sub", "2026", "src-root");
        _sourceServer.AddFile("sf-1", "a.jpg", Encoding.UTF8.GetBytes("jpeg-a"), "src-root", "image/jpeg");
        _sourceServer.AddFile("sf-2", "b.mp4", Encoding.UTF8.GetBytes("mp4-b"), "src-sub", "video/mp4");

        _destServer.AddFolder("dst-root", "PhotoData", "root");
        _destServer.AddFolder("dst-sub", "2026", "dst-root");
        _destServer.AddFile("df-1", "a.jpg", Encoding.UTF8.GetBytes("jpeg-a"), "dst-root", "image/jpeg");
        _destServer.AddFile("df-2", "b.mp4", Encoding.UTF8.GetBytes("mp4-b"), "dst-sub", "video/mp4");

        var (srcClient, dstClient) = await CreateAuthenticatedClientsAsync("fullmatch");
        var report = await AccountDriveComparisonService.CompareAsync(srcClient, "src-root", dstClient, "dst-root");

        Assert.True(report.IsBinaryComplete);
        Assert.True(report.IsSafeToDeleteSource);
        Assert.Equal(2, report.SourceFileCount);
        Assert.Equal(2, report.DestFileCount);
        Assert.Equal(2, report.MatchedCount);
        Assert.Equal(0, report.MissingCount);
        Assert.Equal(0, report.MismatchCount);
        Assert.Equal(0, report.ScanErrorCount);
        Assert.All(report.Entries, e => Assert.Equal("Size+SHA256", e.VerificationMethod));
    }

    [Fact]
    public async Task MissingFile_AndMismatches_ZeroByteSizeMd5Sha256_AreDetectedAndBlockDeletion()
    {
        _sourceServer.AddFolder("src-root", "Work", "root");
        _sourceServer.AddFile("sf-miss", "missing.jpg", Encoding.UTF8.GetBytes("missing-payload"), "src-root", "image/jpeg");
        _sourceServer.AddFile("sf-zero", "broken.jpg", Encoding.UTF8.GetBytes("non-empty-photo"), "src-root", "image/jpeg");
        _sourceServer.AddFile("sf-size", "size.jpg", Encoding.UTF8.GetBytes("12345678"), "src-root", "image/jpeg");
        _sourceServer.AddFile("sf-md5", "md5.jpg", Encoding.UTF8.GetBytes("ABCD"), "src-root", "image/jpeg", omitSha256: true);
        _sourceServer.AddFile("sf-sha", "sha.jpg", Encoding.UTF8.GetBytes("WXYZ"), "src-root", "image/jpeg", omitMd5: true);

        _destServer.AddFolder("dst-root", "Work", "root");
        _destServer.AddFile("df-zero", "broken.jpg", [], "dst-root", "image/jpeg");
        _destServer.AddFile("df-size", "size.jpg", Encoding.UTF8.GetBytes("1234"), "dst-root", "image/jpeg");
        _destServer.AddFile("df-md5", "md5.jpg", Encoding.UTF8.GetBytes("ABCE"), "dst-root", "image/jpeg", omitSha256: true);
        _destServer.AddFile("df-sha", "sha.jpg", Encoding.UTF8.GetBytes("WXY0"), "dst-root", "image/jpeg", omitMd5: true);

        var (srcClient, dstClient) = await CreateAuthenticatedClientsAsync("mismatches");
        var report = await AccountDriveComparisonService.CompareAsync(srcClient, "src-root", dstClient, "dst-root");

        Assert.False(report.IsBinaryComplete);
        Assert.False(report.IsSafeToDeleteSource);
        Assert.Equal(1, report.MissingCount);
        Assert.Equal(4, report.MismatchCount);

        var missing = Assert.Single(report.Entries, e => e.Outcome == AccountComparisonOutcome.MissingOnDestination);
        Assert.Equal("missing.jpg", missing.FileName);

        var zero = Assert.Single(report.Entries, e => e.FileName == "broken.jpg");
        Assert.Equal(AccountComparisonOutcome.SizeOrChecksumMismatch, zero.Outcome);
        Assert.Contains("0", zero.Reason, StringComparison.Ordinal);

        Assert.Contains(report.Entries, e => e.FileName == "size.jpg" && e.Outcome == AccountComparisonOutcome.SizeOrChecksumMismatch);
        Assert.Contains(report.Entries, e => e.FileName == "md5.jpg" && e.Outcome == AccountComparisonOutcome.SizeOrChecksumMismatch);
        Assert.Contains(report.Entries, e => e.FileName == "sha.jpg" && e.Outcome == AccountComparisonOutcome.SizeOrChecksumMismatch);
    }

    [Fact]
    public async Task SystemNoiseExclusion_AndMediaOnlyToggle_ReEvaluateInstantlyInMemory()
    {
        _sourceServer.AddFolder("src-root", "Album", "root");
        _sourceServer.AddFile("sf-jpg", "pic.JPG", Encoding.UTF8.GetBytes("pic"), "src-root", "image/jpeg");
        _sourceServer.AddFile("sf-txt", "notes.txt", Encoding.UTF8.GetBytes("note"), "src-root", "text/plain");
        _sourceServer.AddFile("sf-ini", "Desktop.INI", Encoding.UTF8.GetBytes("ini"), "src-root", "text/plain");
        _sourceServer.AddFile("sf-thumbs", "thumbs.db", Encoding.UTF8.GetBytes("th"), "src-root", "application/octet-stream");
        _sourceServer.AddFile("sf-ds", ".ds_store", Encoding.UTF8.GetBytes("ds"), "src-root", "application/octet-stream");

        _destServer.AddFolder("dst-root", "Album", "root");
        _destServer.AddFile("df-jpg", "pic.JPG", Encoding.UTF8.GetBytes("pic"), "dst-root", "image/jpeg");
        _destServer.AddFile("df-eh", "ehthumbs.db", Encoding.UTF8.GetBytes("eh"), "dst-root", "application/octet-stream");

        var (srcClient, dstClient) = await CreateAuthenticatedClientsAsync("filters");
        var session = await AccountDriveComparisonService.ScanTreesAsync(srcClient, "src-root", dstClient, "dst-root");

        // 1. Default: ExcludeSystemFiles=true, MediaFilesOnly=false -> notes.txt is Missing!
        var defaultReport = session.Evaluate(new AccountDriveComparisonOptions(ExcludeSystemFiles: true, MediaFilesOnly: false));
        Assert.Equal(3, defaultReport.ExcludedSourceSystemFileCount);
        Assert.Equal(1, defaultReport.ExcludedDestSystemFileCount);
        Assert.Equal(4, defaultReport.ExcludedSystemFileTotalCount);
        Assert.Equal(1, defaultReport.MissingCount);
        Assert.False(defaultReport.IsSafeToDeleteSource);

        // 2. Toggle MediaFilesOnly=true in-memory -> notes.txt excluded by extension filter -> pic.JPG matched -> SafeToDelete!
        var mediaReport = session.Evaluate(new AccountDriveComparisonOptions(ExcludeSystemFiles: true, MediaFilesOnly: true));
        Assert.Equal(1, mediaReport.ExcludedByFilterSourceCount);
        Assert.Equal(1, mediaReport.MatchedCount);
        Assert.Equal(0, mediaReport.MissingCount);
        Assert.True(mediaReport.IsSafeToDeleteSource);

        // 3. Toggle ExcludeSystemFiles=false -> Desktop.INI, thumbs.db, .ds_store become Missing!
        var includeSysReport = session.Evaluate(new AccountDriveComparisonOptions(ExcludeSystemFiles: false, MediaFilesOnly: false));
        Assert.Equal(0, includeSysReport.ExcludedSystemFileTotalCount);
        Assert.Equal(4, includeSysReport.MissingCount); // notes.txt + 3 system files
        Assert.Equal(1, includeSysReport.ExtraOnDestCount); // ehthumbs.db
    }

    [Fact]
    public async Task SameFolderDuplicateNames_AndDistinctNameAppProperties_AreHandledAccurately()
    {
        _sourceServer.AddFolder("src-root", "Dupes", "root");
        _sourceServer.AddFile("s-dup-1", "same.jpg", Encoding.UTF8.GetBytes("payload-1"), "src-root", "image/jpeg");
        _sourceServer.AddFile("s-dup-2", "same.jpg", Encoding.UTF8.GetBytes("payload-2"), "src-root", "image/jpeg");
        _sourceServer.AddFile("s-pair-1", "pair.jpg", Encoding.UTF8.GetBytes("p1"), "src-root", "image/jpeg");
        _sourceServer.AddFile("s-pair-2", "pair.jpg", Encoding.UTF8.GetBytes("p2"), "src-root", "image/jpeg");
        _sourceServer.AddFile("s-ren", "conflict.jpg", Encoding.UTF8.GetBytes("conflict-data"), "src-root", "image/jpeg");

        _destServer.AddFolder("dst-root", "Dupes", "root");
        _destServer.AddFile("d-dup-1", "same.jpg", Encoding.UTF8.GetBytes("payload-1"), "dst-root", "image/jpeg");
        _destServer.AddFile("d-dup-2", "same.jpg", Encoding.UTF8.GetBytes("payload-2"), "dst-root", "image/jpeg");
        // Only 1 of the 2 pair.jpg files made it to destination
        _destServer.AddFile("d-pair-1", "pair.jpg", Encoding.UTF8.GetBytes("p1"), "dst-root", "image/jpeg");
        // conflict.jpg was saved with CreateDistinctName suffix and dc_src appProperty
        var renamedDest = _destServer.AddFile("d-ren", "conflict (DriveCopy_s-ren).jpg", Encoding.UTF8.GetBytes("conflict-data"), "dst-root", "image/jpeg");
        renamedDest.AppProperties = new Dictionary<string, string> { [DriveAppPropertiesHelper.SourceIdKey] = "s-ren" };

        var (srcClient, dstClient) = await CreateAuthenticatedClientsAsync("dupes");
        var report = await AccountDriveComparisonService.CompareAsync(srcClient, "src-root", dstClient, "dst-root");

        Assert.Equal(4, report.MatchedCount); // 2x same.jpg + 1x pair.jpg + 1x conflict.jpg (distinct name)
        Assert.Equal(1, report.DistinctNameMatchedCount);
        Assert.Equal(1, report.MissingCount); // second pair.jpg
        Assert.Contains(report.Entries, e => e.Outcome == AccountComparisonOutcome.MatchedByDistinctName && e.FileName == "conflict.jpg");
    }

    [Fact]
    public async Task GoogleNativeSeparation_TrashedExclusion_AndRootAutoAlignment_WorkEndToEnd()
    {
        // Source: PhotoData / あ行 (1 jpg, 1 matched Google Doc, 1 source-only Google Sheet, 1 trashed jpg)
        _sourceServer.AddFolder("src-pd", "PhotoData", "root");
        _sourceServer.AddFolder("src-a", "あ行", "src-pd");
        _sourceServer.AddFile("sf-1", "a01.jpg", Encoding.UTF8.GetBytes("photo"), "src-a", "image/jpeg");
        _sourceServer.AddGoogleDoc("sf-doc", "Memo", "src-a");
        _sourceServer.AddFile("sf-sheet", "Budget", [], "src-a", "application/vnd.google-apps.spreadsheet");
        var trashed = _sourceServer.AddFile("sf-trash", "deleted.jpg", Encoding.UTF8.GetBytes("trash"), "src-a", "image/jpeg");
        trashed.Trashed = true;

        // Dest: User selected PhotoData, which contains subfolder "あ行" (with a01.jpg + Memo doc)
        _destServer.AddFolder("dst-pd", "PhotoData", "root");
        var alignedFolder = _destServer.AddFolder("dst-a", "あ行", "dst-pd");
        alignedFolder.AppProperties = new Dictionary<string, string> { [DriveAppPropertiesHelper.SourceIdKey] = "src-a" };
        _destServer.AddFile("df-1", "a01.jpg", Encoding.UTF8.GetBytes("photo"), "dst-a", "image/jpeg");
        _destServer.AddGoogleDoc("df-doc", "Memo", "dst-a");

        var (srcClient, dstClient) = await CreateAuthenticatedClientsAsync("aligned");
        var report = await AccountDriveComparisonService.CompareAsync(srcClient, "src-a", dstClient, "dst-pd");

        Assert.True(report.WasDestSubfolderAutoAligned);
        Assert.Equal("dst-a", report.EffectiveDestRootId);
        Assert.True(report.IsBinaryComplete); // binary complete!
        Assert.False(report.IsSafeToDeleteSource); // blocked by Budget Google Sheet on source!
        Assert.Equal(1, report.MatchedCount);
        Assert.Equal(1, report.GoogleNativeMatchedCount);
        Assert.Equal(1, report.GoogleNativeSourceOnlyCount);
        Assert.DoesNotContain(report.Entries, e => e.FileName == "deleted.jpg");

        // Direct comparison against renamed destination folder (PhotoData vs PhotoData_Backup)
        _destServer.AddFolder("dst-backup", "PhotoData_Backup", "root");
        _destServer.AddFile("df-b1", "a01.jpg", Encoding.UTF8.GetBytes("photo"), "dst-backup", "image/jpeg");
        var directReport = await AccountDriveComparisonService.CompareAsync(srcClient, "src-a", dstClient, "dst-backup");
        Assert.False(directReport.WasDestSubfolderAutoAligned);
        Assert.Equal("dst-backup", directReport.EffectiveDestRootId);
        Assert.Equal(1, directReport.MatchedCount);
    }

    [Fact]
    public async Task ScanFailedSubfolder_BlocksIsSafeToDeleteSource_AndExportsSafeCsv()
    {
        var srcFake = new FaultInjectingDriveClient("src-root", "PhotoData");
        srcFake.AddFolder("sub-fail", "BrokenSub", "src-root");
        srcFake.FailListFolderId = "sub-fail";

        var dstFake = new FaultInjectingDriveClient("dst-root", "PhotoData");

        var report = await AccountDriveComparisonService.CompareAsync(srcFake, "src-root", dstFake, "dst-root");

        Assert.Equal(1, report.ScanErrorCount);
        Assert.False(report.IsBinaryComplete);
        Assert.False(report.IsSafeToDeleteSource);
        Assert.Contains(report.Entries, e => e.Outcome == AccountComparisonOutcome.ScanError && e.FileName == "BrokenSub");

        // Verify CSV export with formula injection neutralization + UTF-8 BOM
        var formulaReport = report with
        {
            Entries =
            [
                new AccountDriveComparisonEntry(
                    AccountComparisonOutcome.MissingOnDestination,
                    "欠損（コピー元のみ）",
                    "通常ファイル",
                    "sub/=SUM(A1:A2).jpg",
                    "=SUM(A1:A2).jpg",
                    "image/jpeg",
                    1234,
                    null,
                    "-",
                    "abc",
                    null,
                    null,
                    null,
                    "id-1",
                    null,
                    null,
                    "=HYPERLINK(\"http://bad\")")
            ]
        };

        var csvPath = Path.Combine(_tempDir, "drivecopy-comparison-test.csv");
        await AccountDriveComparisonCsvExporter.ExportAsync(csvPath, formulaReport);

        var bytes = await File.ReadAllBytesAsync(csvPath);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // UTF-8 BOM

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("ComparisonOutcome,OutcomeLabel,ItemCategory,RelativePath,FileName", text, StringComparison.Ordinal);
        Assert.Contains("'=SUM(A1:A2).jpg", text, StringComparison.Ordinal);
        Assert.Contains("'=HYPERLINK(", text, StringComparison.Ordinal);
        Assert.Contains("欠損（コピー元のみ）", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AccountDriveComparisonWindow_LightAndDark_RendersAndReEvaluatesFiltersCleanly()
    {
        RunOnSta(() =>
        {
            var srcSessionItems = new List<ScannedItem>
            {
                new(new DriveFileMetadata { Id = "r", Name = "Album", MimeType = DriveFileMetadata.FolderMimeType }, "", "", "", 0, ItemTransferKind.Folder),
                new(new DriveFileMetadata { Id = "s1", Name = "a.jpg", MimeType = "image/jpeg", Size = 100, Md5Checksum = "aaa" }, "r", "a.jpg", "", 1, ItemTransferKind.BinaryFile),
                new(new DriveFileMetadata { Id = "s2", Name = "desktop.ini", MimeType = "text/plain", Size = 20, Md5Checksum = "bbb" }, "r", "desktop.ini", "", 1, ItemTransferKind.BinaryFile),
                new(new DriveFileMetadata { Id = "s3", Name = "readme.txt", MimeType = "text/plain", Size = 30, Md5Checksum = "ccc" }, "r", "readme.txt", "", 1, ItemTransferKind.BinaryFile)
            };
            var dstSessionItems = new List<ScannedItem>
            {
                new(new DriveFileMetadata { Id = "dr", Name = "Album", MimeType = DriveFileMetadata.FolderMimeType }, "", "", "", 0, ItemTransferKind.Folder),
                new(new DriveFileMetadata { Id = "d1", Name = "a.jpg", MimeType = "image/jpeg", Size = 100, Md5Checksum = "aaa" }, "dr", "a.jpg", "", 1, ItemTransferKind.BinaryFile)
            };

            var session = new AccountDriveComparisonSession(
                new ResolvedFolderInfo("r", "Album", "マイドライブ / Album", srcSessionItems[0].Metadata),
                new ResolvedFolderInfo("dr", "Album", "マイドライブ / Album", dstSessionItems[0].Metadata),
                wasDestSubfolderAutoAligned: false,
                srcSessionItems,
                dstSessionItems,
                DateTimeOffset.UtcNow);

            foreach (var isDark in new[] { false, true })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);
                var expectedBg = isDark ? Color.FromRgb(0x18, 0x1B, 0x20) : Color.FromRgb(0xF3, 0xF6, 0xFA);

                var dialog = new RecordingDialogService
                {
                    SaveFileToReturn = Path.Combine(_tempDir, $"ui-compare-{isDark}.csv")
                };
                var vm = new AccountDriveComparisonViewModel(dialog, session, new AccountDriveComparisonOptions(), Dispatcher.CurrentDispatcher);
                var win = new AccountDriveComparisonWindow(vm)
                {
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000
                };

                try
                {
                    win.Show();
                    PumpDispatcher();

                    Assert.Equal(expectedBg, ((SolidColorBrush)win.Background).Color);
                    // Initial report has 1 missing (readme.txt), so IssuesOnly is auto-selected
                    Assert.Equal(AccountComparisonVerdictKind.DangerMissingOrMismatch, vm.VerdictKind);
                    Assert.Equal(AccountComparisonFilterKind.IssuesOnly, vm.SelectedOutcomeFilter.Kind);
                    Assert.Single(vm.FilteredEntries);

                    // Toggle MediaFilesOnly -> readme.txt excluded -> SafeToDelete!
                    vm.MediaFilesOnly = true;
                    PumpDispatcher();
                    Assert.Equal(AccountComparisonVerdictKind.SafeToDelete, vm.VerdictKind);

                    // Switch filter to All and search
                    vm.SelectedOutcomeFilter = vm.OutcomeFilters.First(f => f.Kind == AccountComparisonFilterKind.All);
                    vm.SearchText = "desktop.ini";
                    PumpDispatcher();
                    Assert.Single(vm.FilteredEntries);
                    Assert.Equal(AccountComparisonOutcome.ExcludedSystemFile, vm.FilteredEntries[0].Entry.Outcome);

                    // Reset search & export full CSV
                    vm.SearchText = string.Empty;
                    ((AsyncRelayCommand)vm.ExportCsvCommand).Execute(null);
                    PumpDispatcher();
                    Assert.True(File.Exists(dialog.SaveFileToReturn));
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
    public async Task MainViewModel_CompareDrivesCommand_AndCliHeadlessCompare_AreStrictlyReadOnly()
    {
        _sourceServer.AddFolder("src-root", "Photos", "root");
        _sourceServer.AddFile("sf-1", "img.jpg", Encoding.UTF8.GetBytes("img-bytes"), "src-root", "image/jpeg");
        _destServer.AddFolder("dst-root", "Photos", "root");
        _destServer.AddFile("df-1", "img.jpg", Encoding.UTF8.GetBytes("img-bytes"), "dst-root", "image/jpeg");

        // Use single shared MockGoogleServer for MainViewModel (which uses a single DriveEndpoints instance)
        var sharedServer = new MockGoogleServer();
        try
        {
            sharedServer.AddFolder("src-root", "Photos", "root");
            sharedServer.AddFile("sf-1", "img.jpg", Encoding.UTF8.GetBytes("img-bytes"), "src-root", "image/jpeg");
            sharedServer.AddFolder("dst-root", "Photos", "root");
            sharedServer.AddFile("df-1", "img.jpg", Encoding.UTF8.GetBytes("img-bytes"), "dst-root", "image/jpeg");

            var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets-vm-cli"));
            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), sharedServer.OAuthEndpoints);
            var dialog = new RecordingDialogService
            {
                ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret")
            };
            var repo = new SqliteJobRepository(Path.Combine(_tempDir, "vm-cli.db"));
            var vm = new MainViewModel(store, oauth, dialog, new TestDiskSpaceProvider(50_000_000_000L), sharedServer.DriveEndpoints, new HttpClient(), repo);

            Assert.False(vm.CompareDrivesCommand.CanExecute(null));

            await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
            sharedServer.NextAuthUserEmail = "src@example.com";
            await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
            sharedServer.NextAuthUserEmail = "dst@example.com";
            await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

            vm.SourceFolderInput = "src-root";
            await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
            vm.DestFolderInput = "dst-root";
            await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

            Assert.True(vm.CompareDrivesCommand.CanExecute(null));

            await ((AsyncRelayCommand)vm.CompareDrivesCommand).ExecuteAsync();
            Assert.NotNull(dialog.OpenedAccountComparisonVm);

            await dialog.OpenedAccountComparisonVm!.InitializeAsync();
            Assert.NotNull(dialog.OpenedAccountComparisonVm.Report);
            Assert.True(dialog.OpenedAccountComparisonVm.Report!.IsSafeToDeleteSource);

            // Assert strictly GET-only Drive API calls (no POST/PUT/PATCH/DELETE on /drive/v3/files or /upload)
            var writeRequests = sharedServer.GetRequestLog()
                .Where(line => line.Contains("/drive/v3/", StringComparison.OrdinalIgnoreCase) &&
                               !line.StartsWith("GET ", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Empty(writeRequests);

            // Verify CLI headless mode exit code 0 + CSV export
            var cliCsvPath = Path.Combine(_tempDir, "cli-compare.csv");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit0 = await DriveCopy.App.App.RunHeadlessCompareAsync(
                "src-root",
                "dst-root",
                cliCsvPath,
                new AccountDriveComparisonOptions(),
                store,
                sharedServer.OAuthEndpoints,
                sharedServer.DriveEndpoints,
                new HttpClient(),
                stdout,
                stderr);

            Assert.Equal(0, exit0);
            Assert.True(File.Exists(cliCsvPath));
            Assert.Contains("SafeToDelete=True", stdout.ToString(), StringComparison.Ordinal);

            // Missing file -> CLI exit code 2
            sharedServer.AddFile("sf-missing", "missing.jpg", Encoding.UTF8.GetBytes("missing"), "src-root", "image/jpeg");
            var exit2 = await DriveCopy.App.App.RunHeadlessCompareAsync(
                "src-root",
                "dst-root",
                null,
                new AccountDriveComparisonOptions(),
                store,
                sharedServer.OAuthEndpoints,
                sharedServer.DriveEndpoints,
                new HttpClient(),
                stdout,
                stderr);
            Assert.Equal(2, exit2);

            // Missing --source/--dest -> CLI exit code 1
            var exit1 = await DriveCopy.App.App.RunHeadlessCompareAsync(
                null,
                "dst-root",
                null,
                new AccountDriveComparisonOptions(),
                store,
                sharedServer.OAuthEndpoints,
                sharedServer.DriveEndpoints,
                new HttpClient(),
                stdout,
                stderr);
            Assert.Equal(1, exit1);
        }
        finally
        {
            await sharedServer.DisposeAsync();
        }
    }

    [Fact]
    public void AccountDriveComparisonWindow_DataGridColumns_HaveResizeGrippersAndResizeOnDragDelta()
    {
        RunOnSta(() =>
        {
            var report = new AccountDriveComparisonReport(
                "Src", "マイドライブ / Src", "s1",
                "Dst", "マイドライブ / Dst", "d1",
                false, DateTimeOffset.UtcNow, new AccountDriveComparisonOptions(),
                1, 100, 1, 100, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                [
                    new AccountDriveComparisonEntry(
                        AccountComparisonOutcome.Matched, "完全一致", "通常ファイル",
                        "sub/photo.jpg", "photo.jpg", "image/jpeg", 100, 100, "Size+SHA256",
                        "md5", "md5", "sha", "sha", "s1", "d1", "sub/photo.jpg", null)
                ]);

            foreach (var isDark in new[] { false, true })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);

                var dialog = new RecordingDialogService();
                var vm = new AccountDriveComparisonViewModel(dialog, report, Dispatcher.CurrentDispatcher);
                var win = new AccountDriveComparisonWindow(vm)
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

                    var grid = FindVisualChildren<DataGrid>(win).Single();
                    Assert.True(grid.CanUserResizeColumns);
                    Assert.Equal(DataGridGridLinesVisibility.All, grid.GridLinesVisibility);

                    var headers = FindVisualChildren<DataGridColumnHeader>(grid).Where(h => h.Column is not null).ToList();
                    Assert.NotEmpty(headers);

                    var firstHeader = headers[0];
                    var leftThumb = firstHeader.Template.FindName("PART_LeftHeaderGripper", firstHeader) as Thumb;
                    var rightThumb = firstHeader.Template.FindName("PART_RightHeaderGripper", firstHeader) as Thumb;
                    Assert.NotNull(leftThumb);
                    Assert.NotNull(rightThumb);
                    Assert.Equal(Cursors.SizeWE, leftThumb!.Cursor);
                    Assert.Equal(Cursors.SizeWE, rightThumb!.Cursor);

                    var beforeWidth = firstHeader.Column!.ActualWidth;
                    rightThumb.RaiseEvent(new DragDeltaEventArgs(80, 0)
                    {
                        RoutedEvent = Thumb.DragDeltaEvent,
                        Source = rightThumb
                    });
                    grid.UpdateLayout();
                    PumpDispatcher();

                    Assert.True(
                        firstHeader.Column.ActualWidth >= beforeWidth + 70,
                        $"Expected column width to increase by ~80px (before={beforeWidth}, after={firstHeader.Column.ActualWidth}).");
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
    public void ScanCommand_TogglesToCancelWithRedBorder_AndStopsCleanlyWithoutError()
    {
        _sourceServer.AddFolder("src-root", "SlowScanFolder", "root");
        _sourceServer.AddFile("sf-1", "a.jpg", Encoding.UTF8.GetBytes("abc"), "src-root", "image/jpeg");
        _sourceServer.AddFolder("dst-root", "DestFolder", "root");

        RunOnSta(() =>
        {
            using var themeSvc = CreateThemeService(isDark: false);
            EnsureApplicationWithTheme(themeSvc);

            var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets-scan-cancel"));
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listRequestEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new GatedListHttpHandler(gate, listRequestEntered);
            var httpClient = new HttpClient(handler);

            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _sourceServer.OAuthEndpoints);
            var dialog = new RecordingDialogService
            {
                ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret")
            };
            var repo = new SqliteJobRepository(Path.Combine(_tempDir, "scan-cancel.db"));

            // Authenticate synchronously on background/STA pump
            var cfg = dialog.ConfigToReturn!;
            _sourceServer.NextAuthUserEmail = "src@example.com";
            var authSrcTask = oauth.AuthenticateAsync(AccountRole.Source, cfg);
            PumpUntil(() => authSrcTask.IsCompleted);
            authSrcTask.GetAwaiter().GetResult();

            _sourceServer.NextAuthUserEmail = "dst@example.com";
            var authDstTask = oauth.AuthenticateAsync(AccountRole.Destination, cfg);
            PumpUntil(() => authDstTask.IsCompleted);
            authDstTask.GetAwaiter().GetResult();

            var vm = new MainViewModel(
                store,
                oauth,
                dialog,
                new TestDiskSpaceProvider(50_000_000_000L),
                _sourceServer.DriveEndpoints,
                httpClient,
                repo,
                themeSvc,
                new AppInfoProvider(typeof(MainViewModel).Assembly),
                uiDispatcher: Dispatcher.CurrentDispatcher);

            var win = new MainWindow(vm, autoInitialize: false)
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

                var initTask = vm.InitializeAsync();
                PumpUntil(() => initTask.IsCompleted);
                initTask.GetAwaiter().GetResult();

                vm.SourceFolderInput = "src-root";
                var resSrc = ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
                PumpUntil(() => resSrc.IsCompleted);
                resSrc.GetAwaiter().GetResult();

                vm.DestFolderInput = "dst-root";
                var resDst = ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();
                PumpUntil(() => resDst.IsCompleted);
                resDst.GetAwaiter().GetResult();

                var scanBtn = Assert.IsType<Button>(win.FindName("ScanButton"));
                var dangerBrush = Application.Current!.Resources["DangerBrush"] as SolidColorBrush;
                Assert.NotNull(dangerBrush);

                // Start scan -> enters gated ListFilesPageAsync
                var firstScanTask = ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
                PumpUntil(() => listRequestEntered.Task.IsCompleted);
                PumpDispatcher();

                Assert.True(vm.IsScanning);
                Assert.True(vm.IsBusy);
                Assert.True(vm.ScanCommand.CanExecute(null));
                Assert.False(vm.StartCommand.CanExecute(null));
                Assert.False(vm.CompareDrivesCommand.CanExecute(null));
                Assert.Equal(dangerBrush!.Color, Assert.IsType<SolidColorBrush>(scanBtn.BorderBrush).Color);
                Assert.Equal(new Thickness(2), scanBtn.BorderThickness);

                // Toggle ScanCommand while scanning -> cancels scan cleanly!
                var secondToggleTask = ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
                PumpUntil(() => secondToggleTask.IsCompleted && firstScanTask.IsCompleted);
                secondToggleTask.GetAwaiter().GetResult();
                firstScanTask.GetAwaiter().GetResult();
                PumpDispatcher();

                Assert.False(vm.IsScanning);
                Assert.False(vm.IsBusy);
                Assert.Null(vm.LastScanSummary);
                Assert.Null(dialog.LastErrorMessage);
                Assert.Equal(UiStrings.ScanStatusCancelled, vm.ScanStatusText);
                Assert.Equal(UiStrings.StatusScanCancelled, vm.StatusDetailText);
                Assert.NotEqual(new Thickness(2), scanBtn.BorderThickness);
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
        });
    }

    [Fact]
    public void MainWindow_Section5_DisplaysCompareGuidanceText_WithReadableContrastInLightAndDark()
    {
        RunOnSta(() =>
        {
            foreach (var isDark in new[] { false, true })
            {
                using var themeSvc = CreateThemeService(isDark);
                EnsureApplicationWithTheme(themeSvc);

                var store = new DpapiSecretStore(Path.Combine(_tempDir, $"sec-hint-{isDark}"));
                var oauth = new GoogleOAuthService(store);
                var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"hint-{isDark}.db"));
                var vm = new MainViewModel(
                    store,
                    oauth,
                    new RecordingDialogService(),
                    new TestDiskSpaceProvider(50_000_000_000L),
                    _sourceServer.DriveEndpoints,
                    new HttpClient(),
                    repo,
                    themeSvc,
                    new AppInfoProvider(typeof(MainViewModel).Assembly),
                    uiDispatcher: Dispatcher.CurrentDispatcher);

                var win = new MainWindow(vm, autoInitialize: false)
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

                    var textBlocks = FindVisualChildren<TextBlock>(win).ToList();
                    var titleIdx = textBlocks.FindIndex(t => t.Text == UiStrings.SectionProgressTitle);
                    var hintIdx = textBlocks.FindIndex(t => t.Text == UiStrings.SectionProgressCompareHint);

                    Assert.True(titleIdx >= 0);
                    Assert.Equal(titleIdx + 1, hintIdx);

                    var fg = Assert.IsType<SolidColorBrush>(textBlocks[hintIdx].Foreground).Color;
                    var bg = Assert.IsType<SolidColorBrush>(Application.Current!.Resources["CardBackgroundBrush"]).Color;
                    Assert.True(ComputeContrastRatio(fg, bg) >= 4.5, $"Contrast ratio too low in {(isDark ? "Dark" : "Light")} mode.");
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

    private async Task<(IGoogleDriveClient Source, IGoogleDriveClient Dest)> CreateAuthenticatedClientsAsync(string tag)
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, $"sec-{tag}"));
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

        var srcOauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _sourceServer.OAuthEndpoints);
        _sourceServer.NextAuthUserEmail = "src@example.com";
        await srcOauth.AuthenticateAsync(AccountRole.Source, cfg);

        var dstOauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _destServer.OAuthEndpoints);
        _destServer.NextAuthUserEmail = "dst@example.com";
        await dstOauth.AuthenticateAsync(AccountRole.Destination, cfg);

        return (
            new GoogleDriveApiClient(AccountRole.Source, srcOauth, new HttpClient(), _sourceServer.DriveEndpoints),
            new GoogleDriveApiClient(AccountRole.Destination, dstOauth, new HttpClient(), _destServer.DriveEndpoints));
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

    private static double ComputeContrastRatio(Color a, Color b)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color c) =>
            0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);

        var l1 = Luminance(a);
        var l2 = Luminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private sealed class GatedListHttpHandler(
        TaskCompletionSource gate,
        TaskCompletionSource listRequestEntered) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get &&
                request.RequestUri is not null &&
                request.RequestUri.AbsolutePath.Equals("/drive/v3/files", StringComparison.OrdinalIgnoreCase))
            {
                listRequestEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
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
        public string? SaveFileToReturn { get; set; }
        public string? LastErrorMessage { get; private set; }
        public AccountDriveComparisonViewModel? OpenedAccountComparisonVm { get; private set; }

        public void ShowError(string message) => LastErrorMessage = message;
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => ConfigToReturn;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => true;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowAccountDriveComparisonDialog(AccountDriveComparisonViewModel viewModel) => OpenedAccountComparisonVm = viewModel;
        public void ShowUserManualDialog(UserManualViewModel viewModel) { }
        public void ShowAboutDialog(AboutViewModel viewModel) { }
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => SaveFileToReturn;
    }

    private sealed class FaultInjectingDriveClient : IGoogleDriveClient
    {
        private readonly string _rootId;
        private readonly Dictionary<string, DriveFileMetadata> _items = new(StringComparer.Ordinal);

        public FaultInjectingDriveClient(string rootId, string rootName)
        {
            _rootId = rootId;
            _items[rootId] = new DriveFileMetadata
            {
                Id = rootId,
                Name = rootName,
                MimeType = DriveFileMetadata.FolderMimeType
            };
        }

        public string? FailListFolderId { get; set; }

        public void AddFolder(string id, string name, string parentId)
        {
            _items[id] = new DriveFileMetadata
            {
                Id = id,
                Name = name,
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = [parentId]
            };
        }

        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAboutInfo("User", "user@example.com"));

        public Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items[fileId]);

        public Task<DriveFileListPage> ListFilesPageAsync(
            string query,
            string? pageToken = null,
            int pageSize = 100,
            CancellationToken cancellationToken = default)
        {
            var match = System.Text.RegularExpressions.Regex.Match(query, @"'([^']+)'\s+in\s+parents");
            var parentId = match.Success ? match.Groups[1].Value : _rootId;
            if (FailListFolderId is not null && string.Equals(parentId, FailListFolderId, StringComparison.Ordinal))
            {
                throw new DriveApiException("Forbidden", HttpStatusCode.Forbidden, "forbidden", isPermanent: true);
            }

            var children = _items.Values.Where(f => f.Parents.Contains(parentId, StringComparer.Ordinal)).ToList();
            return Task.FromResult(new DriveFileListPage(children, null));
        }

        public Task<DriveFileMetadata> CreateFolderAsync(string name, string parentId, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task DownloadToStreamAsync(string fileId, Stream destination, long? rangeStart = null, long? rangeEndInclusive = null, IProgress<long>? bytesDownloadedProgress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Uri> InitiateResumableUploadAsync(string name, string parentId, string mimeType, long totalSize, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResumableUploadStatus> UploadChunkAsync(Uri sessionUri, ReadOnlyMemory<byte> chunkData, long offset, long totalSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResumableUploadStatus> UploadChunkStreamAsync(Uri sessionUri, Func<Stream> openStreamFunc, long offset, int length, long totalSize, IProgress<long>? bytesSentProgress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri sessionUri, long totalSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
