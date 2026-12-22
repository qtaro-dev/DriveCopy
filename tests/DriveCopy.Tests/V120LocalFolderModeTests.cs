using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;
using Xunit;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class V120LocalFolderModeTests : IDisposable
{
    private static readonly object s_staInitLock = new();
    private static Dispatcher? s_sharedStaDispatcher;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyV120Tests", Guid.NewGuid().ToString("N"));

    public V120LocalFolderModeTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LocalFolderEndToEndCopy_ThreePointSha256_EmptyFolders_DistinctNameNonOverwrite_ZeroTemp_AndCsvExport()
    {
        var srcRoot = Path.Combine(_tempDir, "SrcMount", "2026Travel");
        var srcSub = Path.Combine(srcRoot, "Day1");
        var srcEmpty = Path.Combine(srcRoot, "EmptyFolder");
        Directory.CreateDirectory(srcSub);
        Directory.CreateDirectory(srcEmpty);

        var srcExistingConflict = Path.Combine(srcRoot, "photo.jpg");
        var srcNestedFile = Path.Combine(srcSub, "video.bin");
        var srcZeroFile = Path.Combine(srcSub, "empty.dat");

        var conflictSourceBytes = "NEW-SOURCE-CONTENT-0123456789"u8.ToArray();
        var nestedBytes = RandomNumberGenerator.GetBytes(256 * 1024 + 123);
        await File.WriteAllBytesAsync(srcExistingConflict, conflictSourceBytes);
        await File.WriteAllBytesAsync(srcNestedFile, nestedBytes);
        await File.WriteAllBytesAsync(srcZeroFile, []);

        var destParent = Path.Combine(_tempDir, "DestRoot");
        var destExistingFolder = Path.Combine(destParent, "2026Travel");
        Directory.CreateDirectory(destExistingFolder);
        var destPreExistingFile = Path.Combine(destExistingFolder, "photo.jpg");
        var preExistingDestBytes = "ORIGINAL-DEST-DO-NOT-OVERWRITE"u8.ToArray();
        await File.WriteAllBytesAsync(destPreExistingFile, preExistingDestBytes);

        var tempWorkspace = Path.Combine(_tempDir, "TempWorkspace");
        var dbPath = Path.Combine(_tempDir, "v120-e2e.db");
        var repo = new SqliteJobRepository(dbPath);
        var quota = new TempQuotaManager(
            tempWorkspace,
            maxQuotaBytes: 100_000_000L,
            new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1),
            safetyMarginBytes: 0);

        var srcClient = new LocalFileSystemDriveClient(cacheReadHashes: true);
        var dstClient = new LocalFileSystemDriveClient(cacheReadHashes: false);
        var resolver = new DriveFolderResolver();
        var scanner = new DriveTreeScanner(resolver);

        var scanSummary = await scanner.ScanAsync(srcClient, srcRoot);
        var destResolved = await resolver.ResolveFolderAsync(dstClient, destParent);

        var engine = new TransferEngine(srcClient, dstClient, quota, repository: repo);
        var result = await engine.ExecuteAndPersistAsync(
            scanSummary,
            destResolved,
            new TransferOptions
            {
                ConflictPolicy = DestinationConflictPolicy.CreateDistinctName,
                OversizePolicy = OversizeFilePolicy.Hold
            });

        Assert.True(result.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, result.AuditResult!.Outcome);

        // Pre-existing destination file untouched
        Assert.Equal(preExistingDestBytes, await File.ReadAllBytesAsync(destPreExistingFile));

        // Distinctly named copied file exists with exact SHA-256
        var distinctRec = Assert.Single(result.Records, r => r.Item.Metadata.Name == "photo.jpg");
        Assert.NotNull(distinctRec.DestinationId);
        Assert.NotEqual(destPreExistingFile, distinctRec.DestinationId);
        Assert.True(File.Exists(distinctRec.DestinationId));
        Assert.Equal(conflictSourceBytes, await File.ReadAllBytesAsync(distinctRec.DestinationId!));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(conflictSourceBytes)), distinctRec.LocalSha256);

        // Nested file + zero-byte file + empty folder verified
        var copiedRootDir = result.FolderIdMap[srcRoot];
        var destFiles = Directory.GetFiles(copiedRootDir, "*", SearchOption.AllDirectories);
        Assert.Contains(destFiles, f => Path.GetFileName(f) == "video.bin" && File.ReadAllBytes(f).SequenceEqual(nestedBytes));
        Assert.Contains(destFiles, f => Path.GetFileName(f) == "empty.dat" && new FileInfo(f).Length == 0);
        Assert.True(Directory.Exists(Path.Combine(copiedRootDir, "EmptyFolder")));

        // Zero leftover temp files / quota
        var snap = quota.GetSnapshot();
        Assert.Equal(0, snap.UsedBytes);
        Assert.Equal(0, snap.ReservedUnusedBytes);

        // 40-column CSV export succeeds
        var logs = await repo.QueryLogsAsync(result.JobId);
        var csvPath = Path.Combine(_tempDir, "local-transfer.csv");
        await CsvLogExporter.ExportAsync(csvPath, logs);
        var csvLines = await File.ReadAllLinesAsync(csvPath, Encoding.UTF8);
        Assert.True(csvLines.Length >= 5);
        Assert.Equal(40, csvLines[0].Split(',').Length);
    }

    [Fact]
    public async Task LocalFolderLockedFile_ResilienceDuringScanCopyAndCompare_RetriesCleanlyAfterUnlock()
    {
        var srcRoot = Path.Combine(_tempDir, "LockSrc", "FolderA");
        Directory.CreateDirectory(srcRoot);
        var okPath = Path.Combine(srcRoot, "ok.bin");
        var lockedPath = Path.Combine(srcRoot, "locked.bin");
        var okBytes = "UNLOCKED-DATA"u8.ToArray();
        var lockedBytes = "LOCKED-DATA-XYZ"u8.ToArray();
        await File.WriteAllBytesAsync(okPath, okBytes);
        await File.WriteAllBytesAsync(lockedPath, lockedBytes);

        var destParent = Path.Combine(_tempDir, "LockDest");
        Directory.CreateDirectory(destParent);
        var tempWorkspace = Path.Combine(_tempDir, "LockTemp");
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "lock.db"));
        var quota = new TempQuotaManager(
            tempWorkspace,
            maxQuotaBytes: 50_000_000L,
            new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1),
            safetyMarginBytes: 0);

        var srcClient = new LocalFileSystemDriveClient(cacheReadHashes: true);
        var dstClient = new LocalFileSystemDriveClient(cacheReadHashes: false);
        var resolver = new DriveFolderResolver();
        var scanner = new DriveTreeScanner(resolver);
        var engine = new TransferEngine(srcClient, dstClient, quota, repository: repo);

        TransferExecutionResult partialResult;
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var scan = await scanner.ScanAsync(srcClient, srcRoot);
            var destResolved = await resolver.ResolveFolderAsync(dstClient, destParent);
            partialResult = await engine.ExecuteAndPersistAsync(scan, destResolved);

            Assert.False(partialResult.IsFullyVerified);
            Assert.NotEqual(JobCompletionOutcome.CompleteSuccess, partialResult.AuditResult!.Outcome);

            var okRec = Assert.Single(partialResult.Records, r => r.Item.Metadata.Name == "ok.bin");
            Assert.Equal(TransferItemState.Verified, okRec.State);

            var lockedRec = Assert.Single(partialResult.Records, r => r.Item.Metadata.Name == "locked.bin");
            Assert.Equal(TransferItemState.Failed, lockedRec.State);
            Assert.Contains("locked.bin", lockedRec.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ロック中", lockedRec.ErrorMessage, StringComparison.Ordinal);

            var logs = await repo.QueryLogsAsync(partialResult.JobId);
            var lockedLog = Assert.Single(logs, l => l.FileName == "locked.bin");
            Assert.Equal(CoreStrings.LogStatusSkipped, lockedLog.DownloadStatus);
            Assert.Equal(CoreStrings.LogStatusSkipped, lockedLog.UploadStatus);
            Assert.Equal(CoreStrings.LogStatusSkipped, lockedLog.VerifyStatus);
            Assert.Equal(TransferItemState.Failed, lockedLog.OutcomeState);

            // Also verify SHA-256 comparison doesn't crash when a same-size file exists on dest while source is locked
            var destFolderA = Path.Combine(destParent, "FolderA");
            await File.WriteAllBytesAsync(Path.Combine(destFolderA, "locked.bin"), lockedBytes);
            var cmpReport = await AccountDriveComparisonService.CompareAsync(
                srcClient,
                srcRoot,
                dstClient,
                destParent,
                new AccountDriveComparisonOptions(VerifySha256: true));
            Assert.False(cmpReport.IsBinaryComplete);
            Assert.Equal(1, cmpReport.MatchedCount);
            Assert.Equal(1, cmpReport.ScanErrorCount);
            var errEntry = Assert.Single(cmpReport.Entries, e => e.Outcome == AccountComparisonOutcome.ScanError);
            Assert.Contains("ロック中", errEntry.Reason, StringComparison.Ordinal);

            // Clean up placeholder dest locked.bin before retrying transfer
            File.Delete(Path.Combine(destFolderA, "locked.bin"));
        }

        // Release lock and retry failed -> succeeds cleanly without duplicating ok.bin
        var retryResult = await engine.RetryFailedAsync(partialResult, destParent);
        Assert.True(retryResult.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, retryResult.AuditResult!.Outcome);
        var copiedFiles = Directory.GetFiles(Path.Combine(destParent, "FolderA"));
        Assert.Equal(2, copiedFiles.Length);
        Assert.Equal(lockedBytes, await File.ReadAllBytesAsync(Path.Combine(destParent, "FolderA", "locked.bin")));
    }

    [Fact]
    public async Task LocalFolderGoogleStubFilesAndSelfContainmentGuards_WorkSafely()
    {
        var srcRoot = Path.Combine(_tempDir, "StubSrc", "Docs");
        Directory.CreateDirectory(srcRoot);
        await File.WriteAllTextAsync(Path.Combine(srcRoot, "plan.gdoc"), "{\"url\":\"https://docs.google.com\"}");
        await File.WriteAllTextAsync(Path.Combine(srcRoot, "sheet.gsheet"), "{\"url\":\"https://sheets.google.com\"}");
        await File.WriteAllBytesAsync(Path.Combine(srcRoot, "real.txt"), "hello"u8.ToArray());

        var destParent = Path.Combine(_tempDir, "StubDest");
        Directory.CreateDirectory(destParent);
        var tempWorkspace = Path.Combine(_tempDir, "StubTemp");

        var srcClient = new LocalFileSystemDriveClient(cacheReadHashes: true);
        var dstClient = new LocalFileSystemDriveClient(cacheReadHashes: false);
        var resolver = new DriveFolderResolver();
        var scanner = new DriveTreeScanner(resolver);
        var scan = await scanner.ScanAsync(srcClient, srcRoot);

        Assert.Equal(1, scan.TotalBinaryFileCount);
        Assert.Equal(2, scan.TotalHoldCount);

        var quota = new TempQuotaManager(tempWorkspace, 50_000_000L, new TestDiskSpaceProvider(50_000_000_000L, 1), 0);
        var engine = new TransferEngine(srcClient, dstClient, quota);
        var destResolved = await resolver.ResolveFolderAsync(dstClient, destParent);
        var result = await engine.ExecuteAndPersistAsync(scan, destResolved);

        Assert.Equal(JobCompletionOutcome.CompletedWithHolds, result.AuditResult!.Outcome);
        Assert.False(File.Exists(Path.Combine(destParent, "Docs", "plan.gdoc")));
        Assert.False(File.Exists(Path.Combine(destParent, "Docs", "sheet.gsheet")));
        Assert.True(File.Exists(Path.Combine(destParent, "Docs", "real.txt")));

        // Self-containment safety guards in MainViewModel
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "vm-secrets"));
        var dialog = new FakeLocalDialogService { ConfirmStartResult = true };
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "guard.db"));
        var fakeDetector = new FakeDesktopDetector
        {
            IsInstalled = true,
            Mounts =
            [
                GoogleDriveDesktopDetector.CreateCustomFolderMount(_tempDir)
            ]
        };
        var vm = new MainViewModel(
            store,
            new GoogleOAuthService(store),
            dialog,
            new TestDiskSpaceProvider(50_000_000_000L, 1),
            repository: repo,
            settingsService: new InMemoryAppSettingsService(new AppUiSettings(BackendMode: TransferBackendMode.LocalFolder, HasExplicitBackendModePreference: true)),
            backendMode: TransferBackendMode.LocalFolder,
            desktopDetector: fakeDetector);

        vm.SelectedSourceMount = vm.SourceMountOptions[1];
        vm.SelectedDestMount = vm.DestMountOptions[1];

        var nestedDest = Path.Combine(srcRoot, "NestedDest");
        var nestedTemp = Path.Combine(srcRoot, "NestedTemp");
        Directory.CreateDirectory(nestedDest);
        Directory.CreateDirectory(nestedTemp);
        vm.TempFolderPath = tempWorkspace;

        // 1. Source == Dest
        vm.SourceFolderInput = srcRoot;
        vm.DestFolderInput = srcRoot;
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.Equal(UiStrings.ErrorLocalSameSourceAndDest, dialog.LastErrorMessage);

        // 2. Dest inside Source
        vm.DestFolderInput = nestedDest;
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.Equal(UiStrings.ErrorLocalDestInsideSource, dialog.LastErrorMessage);

        // 3. Temp inside Source
        vm.DestFolderInput = destParent;
        vm.TempFolderPath = nestedTemp;
        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.Equal(UiStrings.ErrorLocalTempInsideSource, dialog.LastErrorMessage);
    }

    [Fact]
    public async Task LocalFolderComparison_Sha256Detects1ByteFlip_ExcludesSystemNoise_AndCliCompareRunsWithoutOAuth()
    {
        var srcRoot = Path.Combine(_tempDir, "CmpSrc", "Album");
        var dstRoot = Path.Combine(_tempDir, "CmpDst", "Album");
        Directory.CreateDirectory(srcRoot);
        Directory.CreateDirectory(dstRoot);

        var sameBytes = RandomNumberGenerator.GetBytes(16384);
        var flippedSrc = RandomNumberGenerator.GetBytes(8192);
        var flippedDst = (byte[])flippedSrc.Clone();
        flippedDst[4096] ^= 0xFF;

        await File.WriteAllBytesAsync(Path.Combine(srcRoot, "exact.jpg"), sameBytes);
        await File.WriteAllBytesAsync(Path.Combine(dstRoot, "exact.jpg"), sameBytes);
        await File.WriteAllBytesAsync(Path.Combine(srcRoot, "corrupt.jpg"), flippedSrc);
        await File.WriteAllBytesAsync(Path.Combine(dstRoot, "corrupt.jpg"), flippedDst);
        await File.WriteAllBytesAsync(Path.Combine(srcRoot, "missing.mp4"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(srcRoot, "desktop.ini"), [9, 9]);
        await File.WriteAllBytesAsync(Path.Combine(srcRoot, "Thumbs.db"), [8, 8]);

        var srcClient = new LocalFileSystemDriveClient(cacheReadHashes: true);
        var dstClient = new LocalFileSystemDriveClient(cacheReadHashes: false);

        var report = await AccountDriveComparisonService.CompareAsync(
            srcClient,
            srcRoot,
            dstClient,
            dstRoot,
            new AccountDriveComparisonOptions(ExcludeSystemFiles: true, VerifySha256: true));

        Assert.False(report.IsBinaryComplete);
        Assert.Equal(1, report.MatchedCount);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.MissingCount);
        Assert.Equal(2, report.ExcludedSourceSystemFileCount);

        var matchedEntry = Assert.Single(report.Entries, e => e.Outcome == AccountComparisonOutcome.Matched);
        Assert.Equal("Size+SHA256", matchedEntry.VerificationMethod);
        Assert.Equal(64, matchedEntry.SourceSha256?.Length);
        Assert.Equal(matchedEntry.SourceSha256, matchedEntry.DestSha256);

        var mismatchEntry = Assert.Single(report.Entries, e => e.Outcome == AccountComparisonOutcome.SizeOrChecksumMismatch);
        Assert.Equal("corrupt.jpg", mismatchEntry.FileName);
        Assert.Equal("Size+SHA256", mismatchEntry.VerificationMethod);
        Assert.NotEqual(mismatchEntry.SourceSha256, mismatchEntry.DestSha256);

        // CSV contains 64-hex SHA256
        var cmpCsv = Path.Combine(_tempDir, "cmp.csv");
        await AccountDriveComparisonCsvExporter.ExportAsync(cmpCsv, report);
        var csvText = await File.ReadAllTextAsync(cmpCsv, Encoding.UTF8);
        Assert.Contains(matchedEntry.SourceSha256!, csvText, StringComparison.Ordinal);

        // Remove missing & fix corrupt -> CLI compare returns exit 0 without OAuth
        File.Delete(Path.Combine(srcRoot, "missing.mp4"));
        await File.WriteAllBytesAsync(Path.Combine(dstRoot, "corrupt.jpg"), flippedSrc);

        var cliCsv = Path.Combine(_tempDir, "cli-local.csv");
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "cli-empty-secrets"));
        var exitCode = await DriveCopy.App.App.RunHeadlessCompareAsync(
            srcRoot,
            Path.Combine(_tempDir, "CmpDst"), // auto-aligns to Album!
            cliCsv,
            new AccountDriveComparisonOptions(ExcludeSystemFiles: true, VerifySha256: true),
            store,
            OAuthEndpoints.GoogleDefaults,
            DriveEndpoints.GoogleDefaults,
            new HttpClient(),
            backendMode: TransferBackendMode.LocalFolder);
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(cliCsv));

        // Flip 1 byte again -> --no-sha256 passes size check (0), SHA-256 catches corruption (2)
        await File.WriteAllBytesAsync(Path.Combine(dstRoot, "corrupt.jpg"), flippedDst);
        var exitNoSha = await DriveCopy.App.App.RunHeadlessCompareAsync(
            srcRoot,
            dstRoot,
            null,
            new AccountDriveComparisonOptions(ExcludeSystemFiles: true, VerifySha256: false),
            store,
            OAuthEndpoints.GoogleDefaults,
            DriveEndpoints.GoogleDefaults,
            new HttpClient(),
            backendMode: TransferBackendMode.LocalFolder);
        Assert.Equal(0, exitNoSha);

        var exitWithSha = await DriveCopy.App.App.RunHeadlessCompareAsync(
            srcRoot,
            dstRoot,
            null,
            new AccountDriveComparisonOptions(ExcludeSystemFiles: true, VerifySha256: true),
            store,
            OAuthEndpoints.GoogleDefaults,
            DriveEndpoints.GoogleDefaults,
            new HttpClient(),
            backendMode: TransferBackendMode.LocalFolder);
        Assert.Equal(2, exitWithSha);
    }

    [Fact]
    public async Task DesktopDriveDetectorAndRootedClient_AutoDetectsTwoAccounts_BrowsesFolderPicker_CopiesWithSha256_AndCompares()
    {
        var mountG = Path.Combine(_tempDir, "MountG", "マイドライブ");
        var mountH = Path.Combine(_tempDir, "MountH", "マイドライブ");
        var srcSub = Path.Combine(mountG, "PhotoData", "あ行");
        var srcEmpty = Path.Combine(srcSub, "空フォルダ");
        Directory.CreateDirectory(srcEmpty);
        Directory.CreateDirectory(mountH);

        var fileBytes = RandomNumberGenerator.GetBytes(65536 + 77);
        await File.WriteAllBytesAsync(Path.Combine(srcSub, "family.jpg"), fileBytes);

        var mounts = new List<MountedGoogleDriveInfo>
        {
            new(mountG, Path.Combine(_tempDir, "MountG") + Path.DirectorySeparatorChar, mountG, "Google ドライブ", $"Google ドライブ (G:) — {mountG}"),
            new(mountH, Path.Combine(_tempDir, "MountH") + Path.DirectorySeparatorChar, mountH, "Google ドライブ", $"Google ドライブ (H:) — {mountH}")
        };
        var detector = new FakeDesktopDetector { IsInstalled = true, Mounts = mounts };

        // Rooted client resolves "root", "マイドライブ / ...", and relative paths cleanly
        var rootedSrcClient = new LocalFileSystemDriveClient(cacheReadHashes: true, rootDirectoryPath: mountG);
        var resolver = new DriveFolderResolver();
        var relResolved = await resolver.ResolveFolderAsync(rootedSrcClient, "PhotoData/あ行");
        var jaResolved = await resolver.ResolveFolderAsync(rootedSrcClient, "マイドライブ / PhotoData / あ行");
        Assert.Equal(srcSub, relResolved.Id);
        Assert.Equal("マイドライブ / PhotoData / あ行", relResolved.FullPath);
        Assert.Equal(relResolved.FullPath, jaResolved.FullPath);

        // FolderPickerViewModel navigates マイドライブ -> PhotoData -> あ行 and blocks selecting root on Source
        var srcPickerVm = new FolderPickerViewModel(rootedSrcClient, AccountRole.Source);
        await srcPickerVm.InitializeAsync();
        Assert.True(srcPickerVm.IsAtRoot);
        Assert.False(srcPickerVm.SelectCurrentCommand.CanExecute(null));
        var photoChild = Assert.Single(srcPickerVm.ChildFolders, f => f.Name == "PhotoData");
        await ((AsyncRelayCommand)srcPickerVm.OpenChildCommand).ExecuteAsync(photoChild);
        var aChild = Assert.Single(srcPickerVm.ChildFolders, f => f.Name == "あ行");
        await ((AsyncRelayCommand)srcPickerVm.OpenChildCommand).ExecuteAsync(aChild);
        Assert.Equal("マイドライブ / PhotoData / あ行", srcPickerVm.CurrentPathDisplay);
        await ((AsyncRelayCommand)srcPickerVm.SelectCurrentCommand).ExecuteAsync();
        Assert.NotNull(srcPickerVm.SelectedResolvedFolder);
        Assert.Equal(srcSub, srcPickerVm.SelectedResolvedFolder!.Id);

        // Destination FolderPickerViewModel creates new folder inside H:\マイドライブ
        var rootedDstClient = new LocalFileSystemDriveClient(cacheReadHashes: false, rootDirectoryPath: mountH);
        var dstPickerVm = new FolderPickerViewModel(rootedDstClient, AccountRole.Destination);
        await dstPickerVm.InitializeAsync();
        dstPickerVm.NewFolderName = "2026_受取";
        await ((AsyncRelayCommand)dstPickerVm.CreateFolderCommand).ExecuteAsync();
        var createdDstFolder = Path.Combine(mountH, "2026_受取");
        Assert.True(Directory.Exists(createdDstFolder));
        await ((AsyncRelayCommand)dstPickerVm.OpenChildCommand).ExecuteAsync(
            Assert.Single(dstPickerVm.ChildFolders, f => f.Name == "2026_受取"));
        await ((AsyncRelayCommand)dstPickerVm.SelectCurrentCommand).ExecuteAsync();
        Assert.Equal(createdDstFolder, dstPickerVm.SelectedResolvedFolder!.Id);

        // Production MainViewModel auto-bypasses OAuth when Google Drive for desktop is installed
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "desktop-secrets"));
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "desktop.db"));
        var dialog = new FakeLocalDialogService
        {
            ConfirmStartResult = true,
            PickerResultsByRole =
            {
                [AccountRole.Source] = srcPickerVm.SelectedResolvedFolder!,
                [AccountRole.Destination] = dstPickerVm.SelectedResolvedFolder!
            }
        };

        var vm = new MainViewModel(
            themeService: null,
            appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
            secretStore: store,
            repository: repo,
            defaultTempFolderPath: Path.Combine(_tempDir, "DesktopTemp"),
            settingsService: new InMemoryAppSettingsService(),
            backendModeOverride: TransferBackendMode.LocalFolder,
            desktopDetector: detector);

        var dialogField = typeof(MainViewModel).GetField("_dialogService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        dialogField.SetValue(vm, dialog);
        var diskField = typeof(MainViewModel).GetField("_diskSpaceProvider", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        diskField.SetValue(vm, new TestDiskSpaceProvider(50_000_000_000L, 1));

        Assert.True(vm.IsLocalFolderMode);
        Assert.False(vm.IsOAuthModeEnabled);
        Assert.True(vm.SelectedSourceMount?.IsUnselected);
        Assert.True(vm.SelectedDestMount?.IsUnselected);
        Assert.Equal(UiStrings.AccountNotSelected, vm.SelectedSourceMount?.DisplayName);
        Assert.Equal(UiStrings.AccountNotSelected, vm.SelectedDestMount?.DisplayName);
        Assert.Equal(string.Empty, vm.DesktopMountWarningText);

        // User freely selects Source = G: and Dest = H:
        vm.SelectedSourceMount = vm.SourceMountOptions.Single(m => !m.IsUnselected && m.MyDriveRootPath == mountG);
        vm.SelectedDestMount = vm.DestMountOptions.Single(m => !m.IsUnselected && m.MyDriveRootPath == mountH);
        Assert.Equal(string.Empty, vm.DesktopMountWarningText);

        await ((AsyncRelayCommand)vm.BrowseSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.BrowseDestFolderCommand).ExecuteAsync();
        Assert.Equal("マイドライブ / PhotoData / あ行", vm.SourceFolderResolvedPath);
        Assert.Equal("マイドライブ / 2026_受取", vm.DestFolderResolvedPath);

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        Assert.NotNull(vm.LastScanSummary);

        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.True(vm.LastTransferResult!.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, vm.LastTransferResult.AuditResult!.Outcome);
        Assert.True(Directory.Exists(Path.Combine(createdDstFolder, "あ行", "空フォルダ")));
        Assert.Equal(fileBytes, await File.ReadAllBytesAsync(Path.Combine(createdDstFolder, "あ行", "family.jpg")));

        var cmpReport = await AccountDriveComparisonService.CompareAsync(
            rootedSrcClient,
            srcSub,
            rootedDstClient,
            createdDstFolder,
            new AccountDriveComparisonOptions(VerifySha256: true));
        Assert.True(cmpReport.IsSafeToDeleteSource);
        Assert.Equal(1, cmpReport.MatchedCount);
    }

    [Fact]
    public async Task LoggedInAccountB_CanAddAccountA_SelectAToB_SwapMounts_AndRestoreOnRestart()
    {
        var mountG = Path.Combine(_tempDir, "AccountB_G", "マイドライブ");
        var mountH = Path.Combine(_tempDir, "AccountA_H", "マイドライブ");
        var srcSub = Path.Combine(mountH, "PhotoData", "あ行");
        Directory.CreateDirectory(srcSub);
        Directory.CreateDirectory(mountG);
        var fileBytes = Encoding.UTF8.GetBytes("photo-from-account-a");
        await File.WriteAllBytesAsync(Path.Combine(srcSub, "a.jpg"), fileBytes);

        var detector = new FakeDesktopDetector
        {
            IsInstalled = true,
            Mounts =
            [
                new(mountG, Path.Combine(_tempDir, "AccountB_G") + Path.DirectorySeparatorChar, mountG, "Google ドライブ", "accountB@example.com - Google Drive (G:)")
            ]
        };

        var settings = new InMemoryAppSettingsService();
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "ab-secrets"));
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "ab.db"));
        var dialog = new FakeLocalDialogService { ConfirmStartResult = true };

        var vm = new MainViewModel(
            themeService: null,
            appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
            secretStore: store,
            repository: repo,
            defaultTempFolderPath: Path.Combine(_tempDir, "ABTemp"),
            settingsService: settings,
            backendModeOverride: TransferBackendMode.LocalFolder,
            desktopDetector: detector);

        var dialogField = typeof(MainViewModel).GetField("_dialogService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        dialogField.SetValue(vm, dialog);
        var diskField = typeof(MainViewModel).GetField("_diskSpaceProvider", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        diskField.SetValue(vm, new TestDiskSpaceProvider(50_000_000_000L, 1));

        // Step 1: Only G: (Account B) is mounted -> BOTH Source and Dest start as "未選択" (no forced Source assignment), no warning
        Assert.True(vm.SelectedSourceMount?.IsUnselected);
        Assert.True(vm.SelectedDestMount?.IsUnselected);
        Assert.Equal(string.Empty, vm.DesktopMountWarningText);
        Assert.False(vm.BrowseSourceFolderCommand.CanExecute(null));
        Assert.False(vm.BrowseDestFolderCommand.CanExecute(null));
        Assert.False(vm.SwapMountsCommand.CanExecute(null));

        // Step 2: User selects G: (Account B) as Destination, then adds H: (Account A) and refreshes
        vm.SelectedDestMount = vm.DestMountOptions.Single(m => !m.IsUnselected && m.MyDriveRootPath == mountG);
        Assert.True(vm.SwapMountsCommand.CanExecute(null)); // One-sided selection can swap

        // Test single-side swap: (Unselected, G:) -> (G:, Unselected) -> back to (Unselected, G:)
        vm.SwapMountsCommand.Execute(null);
        Assert.Equal(mountG, vm.SelectedSourceMount?.MyDriveRootPath);
        Assert.True(vm.SelectedDestMount?.IsUnselected);
        vm.SwapMountsCommand.Execute(null);
        Assert.True(vm.SelectedSourceMount?.IsUnselected);
        Assert.Equal(mountG, vm.SelectedDestMount?.MyDriveRootPath);

        detector.Mounts.Add(new(mountH, Path.Combine(_tempDir, "AccountA_H") + Path.DirectorySeparatorChar, mountH, "Google ドライブ", "accountA@example.com - Google Drive (H:)"));
        vm.RefreshMountedDrivesCommand.Execute(null);

        // Refresh preserves Dest = G: and leaves Source = 未選択 (never forces detected[0])
        Assert.True(vm.SelectedSourceMount?.IsUnselected);
        Assert.Equal(mountG, vm.SelectedDestMount?.MyDriveRootPath);

        // User picks H: (Account A) as Source -> A -> B copy + 3-point SHA-256 verification + comparison
        vm.SelectedSourceMount = vm.SourceMountOptions.Single(m => !m.IsUnselected && m.MyDriveRootPath == mountH);
        Assert.Equal(string.Empty, vm.DesktopMountWarningText);

        var rootedSrcClient = new LocalFileSystemDriveClient(cacheReadHashes: true, rootDirectoryPath: mountH);
        var srcPickerVm = new FolderPickerViewModel(rootedSrcClient, AccountRole.Source);
        await srcPickerVm.InitializeAsync();
        await ((AsyncRelayCommand)srcPickerVm.OpenChildCommand).ExecuteAsync(Assert.Single(srcPickerVm.ChildFolders, f => f.Name == "PhotoData"));
        await ((AsyncRelayCommand)srcPickerVm.OpenChildCommand).ExecuteAsync(Assert.Single(srcPickerVm.ChildFolders, f => f.Name == "あ行"));
        await ((AsyncRelayCommand)srcPickerVm.SelectCurrentCommand).ExecuteAsync();

        var rootedDstClient = new LocalFileSystemDriveClient(cacheReadHashes: false, rootDirectoryPath: mountG);
        var dstPickerVm = new FolderPickerViewModel(rootedDstClient, AccountRole.Destination);
        await dstPickerVm.InitializeAsync();
        await ((AsyncRelayCommand)dstPickerVm.SelectCurrentCommand).ExecuteAsync(); // MyDrive root of B (G:)

        dialog.PickerResultsByRole[AccountRole.Source] = srcPickerVm.SelectedResolvedFolder!;
        dialog.PickerResultsByRole[AccountRole.Destination] = dstPickerVm.SelectedResolvedFolder!;
        await ((AsyncRelayCommand)vm.BrowseSourceFolderCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.BrowseDestFolderCommand).ExecuteAsync();

        await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
        await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
        Assert.True(vm.LastTransferResult!.IsFullyVerified);
        Assert.Equal(fileBytes, await File.ReadAllBytesAsync(Path.Combine(mountG, "あ行", "a.jpg")));

        var cmp = await AccountDriveComparisonService.CompareAsync(
            rootedSrcClient,
            srcSub,
            rootedDstClient,
            mountG,
            new AccountDriveComparisonOptions(VerifySha256: true));
        Assert.True(cmp.IsSafeToDeleteSource);
        Assert.Equal(1, cmp.MatchedCount);

        // Step 3: Verify two-sided SwapMountsCommand works cleanly and clears mismatched resolved folders
        vm.SwapMountsCommand.Execute(null);
        Assert.Equal(mountG, vm.SelectedSourceMount?.MyDriveRootPath);
        Assert.Equal(mountH, vm.SelectedDestMount?.MyDriveRootPath);
        Assert.Equal(string.Empty, vm.SourceFolderInput);
        Assert.Equal(string.Empty, vm.DestFolderInput);
        vm.SwapMountsCommand.Execute(null);
        Assert.Equal(mountH, vm.SelectedSourceMount?.MyDriveRootPath);
        Assert.Equal(mountG, vm.SelectedDestMount?.MyDriveRootPath);

        // Step 4: Restarting with same settings restores Source = H: and Dest = G: in LocalFolder CLI mode
        var vmRestarted = new MainViewModel(
            themeService: null,
            appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
            secretStore: store,
            repository: repo,
            defaultTempFolderPath: Path.Combine(_tempDir, "ABTemp"),
            settingsService: settings,
            backendModeOverride: TransferBackendMode.LocalFolder,
            desktopDetector: detector);
        Assert.Equal(mountH, vmRestarted.SelectedSourceMount?.MyDriveRootPath);
        Assert.Equal(mountG, vmRestarted.SelectedDestMount?.MyDriveRootPath);

        // Step 5: In --mode=local when not installed + 0 mounts, stays in LocalFolder mode with Unselected
        var noDesktopDetector = new FakeDesktopDetector { IsInstalled = false, Mounts = [] };
        var vmNotInstalled = new MainViewModel(
            themeService: null,
            appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
            secretStore: store,
            repository: repo,
            defaultTempFolderPath: Path.Combine(_tempDir, "NoDesktopTemp"),
            settingsService: new InMemoryAppSettingsService(),
            backendModeOverride: TransferBackendMode.LocalFolder,
            desktopDetector: noDesktopDetector);

        Assert.True(vmNotInstalled.IsLocalFolderMode);
        Assert.False(vmNotInstalled.IsOAuthModeEnabled);
        Assert.True(vmNotInstalled.SelectedSourceMount?.IsUnselected);
        Assert.True(vmNotInstalled.SelectedDestMount?.IsUnselected);

        // Default startup (without backendModeOverride) ALWAYS starts in in-app Login mode even if old settings had LocalFolder
        var vmDefaultMode = new MainViewModel(
            themeService: null,
            appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
            secretStore: store,
            repository: repo,
            defaultTempFolderPath: Path.Combine(_tempDir, "DefaultModeTemp"),
            settingsService: new InMemoryAppSettingsService(new AppUiSettings(BackendMode: TransferBackendMode.LocalFolder, HasExplicitBackendModePreference: true)),
            desktopDetector: detector);

        Assert.False(vmDefaultMode.IsLocalFolderMode);
        Assert.True(vmDefaultMode.IsOAuthModeEnabled);
    }

    [Fact]
    public async Task TryAutoImportClientJsonFromDirectoriesAsync_ImportsValidJsonToDpapi_AndSkipsMalformedJson()
    {
        var dirBad = Path.Combine(_tempDir, "AutoImportBad");
        var dirGood = Path.Combine(_tempDir, "AutoImportGood");
        var dirEmpty = Path.Combine(_tempDir, "AutoImportEmpty");
        Directory.CreateDirectory(dirBad);
        Directory.CreateDirectory(dirGood);
        Directory.CreateDirectory(dirEmpty);

        await File.WriteAllTextAsync(Path.Combine(dirBad, "client_secret_bad.json"), "{ invalid json");
        await File.WriteAllTextAsync(
            Path.Combine(dirGood, "client_secret_1234567890.json"),
            """
            {
              "installed": {
                "client_id": "1234567890-abcdef.apps.googleusercontent.com",
                "client_secret": "GOCSPX-TestValidSecretValue123"
              }
            }
            """);

        var store = new DpapiSecretStore(Path.Combine(_tempDir, "autoimport-secrets"));
        var oauth = new GoogleOAuthService(store);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "autoimport.db"));
        var vm = new MainViewModel(
            store,
            oauth,
            new FakeLocalDialogService(),
            new TestDiskSpaceProvider(50_000_000_000L, 1),
            repository: repo,
            defaultTempFolderPath: Path.Combine(_tempDir, "AutoImportTemp"),
            settingsService: new InMemoryAppSettingsService(),
            allowAutoDiscoverClientJson: true);

        Assert.False(await vm.TryAutoImportClientJsonFromDirectoriesAsync([dirEmpty]));
        Assert.True(await vm.TryAutoImportClientJsonFromDirectoriesAsync([dirBad, dirGood]));

        var loaded = await oauth.LoadClientConfigAsync();
        Assert.NotNull(loaded);
        Assert.Equal("1234567890-abcdef.apps.googleusercontent.com", loaded!.ClientId);
        Assert.Equal("GOCSPX-TestValidSecretValue123", loaded.ClientSecret);
    }

    [Fact]
    public void MainWindow_DefaultUi_ShowsInAppLoginFourCards_HidesLocalDriveListAndOAuthLiterals_LightAndDark()
    {
        var mountG = Path.Combine(_tempDir, "UiG", "マイドライブ");
        var mountH = Path.Combine(_tempDir, "UiH", "マイドライブ");
        Directory.CreateDirectory(mountG);
        Directory.CreateDirectory(mountH);

        var detector = new FakeDesktopDetector
        {
            IsInstalled = true,
            Mounts =
            [
                new(mountG, Path.Combine(_tempDir, "UiG") + Path.DirectorySeparatorChar, mountG, "Google ドライブ", "accountB@example.com - Google Drive (G:)"),
                new(mountH, Path.Combine(_tempDir, "UiH") + Path.DirectorySeparatorChar, mountH, "Google ドライブ", "accountA@example.com - Google Drive (H:)")
            ]
        };

        var store = new DpapiSecretStore(Path.Combine(_tempDir, "ui-secrets"));
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "ui-local.db"));

        RunOnSta(() =>
        {
            EnsureWpfAppResources();
            foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
            {
                // Even if stale ui-settings.json had BackendMode = LocalFolder, default startup opens in-app Login UI
                var staleSettings = new InMemoryAppSettingsService(new AppUiSettings(
                    ThemeMode: mode,
                    BackendMode: TransferBackendMode.LocalFolder,
                    HasExplicitBackendModePreference: true));
                using var themeSvc = new ThemeService(staleSettings, new FakeThemeDetector { IsDark = mode == AppThemeMode.Dark });
                themeSvc.Initialize();
                themeSvc.ApplyTransientOverride(mode);

                var vm = new MainViewModel(
                    themeService: themeSvc,
                    appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
                    secretStore: store,
                    repository: repo,
                    defaultTempFolderPath: Path.Combine(_tempDir, $"UiTemp_{mode}"),
                    settingsService: staleSettings,
                    desktopDetector: detector);

                Assert.True(vm.IsOAuthModeEnabled);
                Assert.False(vm.IsLocalFolderMode);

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

                    // Exactly 4 visible cards (Accounts Login, Folders, Storage, Progress)
                    var card1 = FindTextBlock(win, UiStrings.SectionAccountsTitle);
                    var card2 = FindTextBlock(win, UiStrings.SectionFoldersTitle);
                    var card3 = FindTextBlock(win, UiStrings.SectionStorageTitle);
                    var card4 = FindTextBlock(win, UiStrings.SectionProgressTitle);

                    Assert.NotNull(card1);
                    Assert.NotNull(card2);
                    Assert.NotNull(card3);
                    Assert.NotNull(card4);
                    Assert.True(card1!.IsVisible);
                    Assert.True(card2!.IsVisible);
                    Assert.True(card3!.IsVisible);
                    Assert.True(card4!.IsVisible);

                    // Left/Right in-app login buttons must be visible
                    var visibleButtons = FindVisualChildren<Button>(win).Where(b => b.IsVisible).ToList();
                    Assert.Equal(2, visibleButtons.Count(b => string.Equals(b.Content?.ToString(), UiStrings.ButtonLogin, StringComparison.Ordinal)));
                    Assert.Equal(2, visibleButtons.Count(b => string.Equals(b.Content?.ToString(), UiStrings.ButtonReauth, StringComparison.Ordinal)));
                    Assert.Equal(2, visibleButtons.Count(b => string.Equals(b.Content?.ToString(), UiStrings.ButtonDisconnect, StringComparison.Ordinal)));

                    // OAuth config card removed & Desktop/Local card must remain Collapsed
                    Assert.Null(FindTextBlock(win, UiStrings.SectionOAuthTitle));
                    var desktopCard = FindTextBlock(win, UiStrings.SectionDesktopAccountsTitle);
                    Assert.NotNull(desktopCard);
                    Assert.False(desktopCard!.IsVisible);

                    // Zero visible TextBlock / Button / MenuItem contains "OAuth", "client_secret", "drive.readonly", or "フォルダ直接指定"
                    foreach (var tb in FindVisualChildren<TextBlock>(win).Where(t => t.IsVisible))
                    {
                        Assert.DoesNotContain("OAuth", tb.Text, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("client_secret", tb.Text, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("drive.readonly", tb.Text, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("フォルダ直接指定", tb.Text, StringComparison.OrdinalIgnoreCase);
                    }

                    foreach (var btn in visibleButtons)
                    {
                        var contentText = btn.Content?.ToString() ?? string.Empty;
                        Assert.DoesNotContain("OAuth", contentText, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("client_secret", contentText, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("drive.readonly", contentText, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("フォルダ直接指定", contentText, StringComparison.OrdinalIgnoreCase);
                    }

                    var topMenu = FindVisualChildren<Menu>(win).Single();
                    var topHeaders = topMenu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
                    Assert.Equal([UiStrings.MenuView, UiStrings.MenuSettings, UiStrings.MenuHelp], topHeaders);

                    var allMenuItems = EnumerateAllMenuItems(win).ToList();
                    Assert.Contains(allMenuItems, mi => string.Equals(mi.Header?.ToString(), UiStrings.MenuAuthFileConfig, StringComparison.Ordinal));
                    foreach (var mi in allMenuItems)
                    {
                        var headerText = mi.Header?.ToString() ?? string.Empty;
                        Assert.DoesNotContain("OAuth", headerText, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("client_secret", headerText, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("drive.readonly", headerText, StringComparison.OrdinalIgnoreCase);
                        Assert.DoesNotContain("フォルダ直接指定", headerText, StringComparison.OrdinalIgnoreCase);
                    }

                    // Only 2 visible ComboBoxes (OversizePolicy & ConflictPolicy), no local drive ComboBoxes shown
                    var visibleComboBoxes = FindVisualChildren<ComboBox>(win).Where(c => c.IsVisible).ToList();
                    Assert.Equal(2, visibleComboBoxes.Count);
                    foreach (var cb in visibleComboBoxes)
                    {
                        Assert.DoesNotContain("MountedGoogleDriveInfo", cb.Text, StringComparison.Ordinal);
                        Assert.DoesNotContain("EnumOption", cb.Text, StringComparison.Ordinal);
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
            }
        });
    }

    private static IEnumerable<MenuItem> EnumerateAllMenuItems(DependencyObject root)
    {
        foreach (var topMenu in FindVisualChildren<Menu>(root))
        {
            foreach (var item in topMenu.Items.OfType<MenuItem>())
            {
                foreach (var nested in FlattenMenuItem(item))
                {
                    yield return nested;
                }
            }
        }
    }

    private static IEnumerable<MenuItem> FlattenMenuItem(MenuItem item)
    {
        yield return item;
        foreach (var child in item.Items.OfType<MenuItem>())
        {
            foreach (var nested in FlattenMenuItem(child))
            {
                yield return nested;
            }
        }
    }

    private static void AwaitOnSta(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }

        task.GetAwaiter().GetResult();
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

    private static void EnsureWpfAppResources()
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }

        var dicts = Application.Current!.Resources.MergedDictionaries;
        if (dicts.Count == 0)
        {
            dicts.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DriveCopy;component/Themes/LightPalette.xaml", UriKind.Absolute) });
            dicts.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DriveCopy;component/Themes/AppStyles.xaml", UriKind.Absolute) });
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

    private static TextBlock? FindTextBlock(DependencyObject root, string text)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && string.Equals(tb.Text, text, StringComparison.Ordinal))
            {
                return tb;
            }

            var nested = FindTextBlock(child, text);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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

    private static Border FindParentCard(DependencyObject node)
    {
        var cur = VisualTreeHelper.GetParent(node);
        while (cur is not null)
        {
            if (cur is Border b && b.Parent is StackPanel)
            {
                return b;
            }

            cur = VisualTreeHelper.GetParent(cur);
        }

        throw new InvalidOperationException("Parent card Border not found.");
    }

    private sealed class FakeDesktopDetector : IGoogleDriveDesktopDetector
    {
        public bool IsInstalled { get; set; }
        public List<MountedGoogleDriveInfo> Mounts { get; init; } = [];
        public bool IsGoogleDriveDesktopInstalled(out string? executablePath)
        {
            executablePath = IsInstalled ? @"C:\Program Files\Google\Drive File Stream\99.0.0.0\GoogleDriveFS.exe" : null;
            return IsInstalled;
        }
        public IReadOnlyList<MountedGoogleDriveInfo> DetectMountedGoogleDrives() => Mounts.ToList();
        public bool TryLaunchGoogleDriveDesktop() => IsInstalled;
    }

    private sealed class FakeThemeDetector : ISystemThemeDetector
    {
        public bool IsDark { get; set; }
        public event EventHandler? SystemThemeChanged;
        public bool IsSystemDarkMode() => IsDark;
        public void Dispose() { _ = SystemThemeChanged; }
    }

    private sealed class FakeLocalDialogService : IDialogService
    {
        public Queue<string> FoldersToReturn { get; init; } = new();
        public Dictionary<AccountRole, ResolvedFolderInfo> PickerResultsByRole { get; } = [];
        public bool ConfirmStartResult { get; set; }
        public string? LastErrorMessage { get; private set; }

        public void ShowError(string message) => LastErrorMessage = message;
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => null;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client, AccountRole role, string? initialFolderId) =>
            PickerResultsByRole.TryGetValue(role, out var r) ? r : null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => ConfirmStartResult;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowUserManualDialog(UserManualViewModel viewModel) { }
        public void ShowAboutDialog(AboutViewModel viewModel) { }
        public string? SelectLocalFolder(string? initialPath) => FoldersToReturn.Count > 0 ? FoldersToReturn.Dequeue() : null;
        public string? SelectLocalFolder(string? initialPath, string? title) => SelectLocalFolder(initialPath);
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }
}
