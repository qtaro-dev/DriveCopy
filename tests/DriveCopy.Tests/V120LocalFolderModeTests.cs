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
        var vm = new MainViewModel(
            store,
            new GoogleOAuthService(store),
            dialog,
            new TestDiskSpaceProvider(50_000_000_000L, 1),
            repository: repo,
            settingsService: new InMemoryAppSettingsService(new AppUiSettings(BackendMode: TransferBackendMode.LocalFolder)),
            backendMode: TransferBackendMode.LocalFolder);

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
    public void MainViewModel_DefaultStartsInLocalFolderMode_HidesOAuthCards_SavesFolders_AndSwitchesToOAuthMode()
    {
        // Legacy ui-settings.json without BackendMode defaults to LocalFolder
        var settingsFile = Path.Combine(_tempDir, "legacy-ui-settings.json");
        File.WriteAllText(settingsFile, "{\"ThemeMode\":\"Dark\",\"DownloadParallelism\":5}", Encoding.UTF8);
        var fileSettings = new AppSettingsService(settingsFile);
        Assert.Equal(TransferBackendMode.LocalFolder, fileSettings.Load().BackendMode);

        var srcLocal = Path.Combine(_tempDir, "UiSrc", "MyBatch");
        var dstLocal = Path.Combine(_tempDir, "UiDst");
        Directory.CreateDirectory(srcLocal);
        Directory.CreateDirectory(dstLocal);
        File.WriteAllBytes(Path.Combine(srcLocal, "item.bin"), [10, 20, 30]);

        var memSettings = new InMemoryAppSettingsService();
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "ui-secrets"));
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "ui-local.db"));
        var dialog = new FakeLocalDialogService
        {
            FoldersToReturn = new Queue<string>([srcLocal, dstLocal]),
            ConfirmStartResult = true
        };

        // Check production MainViewModel via STA MainWindow rendering
        RunOnSta(() =>
        {
            EnsureWpfAppResources();
            var vm = new MainViewModel(
                themeService: null,
                appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
                secretStore: store,
                repository: repo,
                defaultTempFolderPath: Path.Combine(_tempDir, "UiTemp"),
                settingsService: memSettings);

            Assert.True(vm.IsLocalFolderMode);
            Assert.False(vm.IsOAuthModeEnabled);

            var dialogField = typeof(MainViewModel).GetField("_dialogService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            dialogField.SetValue(vm, dialog);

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

                var oauthHeader = FindTextBlock(win, UiStrings.SectionOAuthTitle);
                var accountsHeader = FindTextBlock(win, UiStrings.SectionAccountsTitle);
                Assert.NotNull(oauthHeader);
                Assert.NotNull(accountsHeader);
                Assert.Equal(Visibility.Collapsed, FindParentCard(oauthHeader!).Visibility);
                Assert.Equal(Visibility.Collapsed, FindParentCard(accountsHeader!).Visibility);

                // Browse Source & Dest in Local Folder Mode without OAuth
                AwaitOnSta(((AsyncRelayCommand)vm.BrowseSourceFolderCommand).ExecuteAsync());
                AwaitOnSta(((AsyncRelayCommand)vm.BrowseDestFolderCommand).ExecuteAsync());

                Assert.Equal(srcLocal, vm.SourceFolderResolvedPath);
                Assert.Equal(dstLocal, vm.DestFolderResolvedPath);
                Assert.True(vm.ScanCommand.CanExecute(null));
                Assert.True(vm.CompareDrivesCommand.CanExecute(null));

                // Settings remembered (and restored on a fresh instance)
                Assert.Equal(srcLocal, memSettings.Load().LastLocalSourceFolderPath);
                Assert.Equal(dstLocal, memSettings.Load().LastLocalDestFolderPath);
                var vmRestored = new MainViewModel(
                    themeService: null,
                    appInfoProvider: new AppInfoProvider(typeof(MainViewModel).Assembly),
                    secretStore: store,
                    repository: repo,
                    defaultTempFolderPath: Path.Combine(_tempDir, "UiTemp"),
                    settingsService: memSettings);
                AwaitOnSta(vmRestored.InitializeAsync());
                Assert.Equal(srcLocal, vmRestored.SourceFolderResolvedPath);
                Assert.Equal(dstLocal, vmRestored.DestFolderResolvedPath);

                // Switch to OAuth mode -> Sections 1 & 2 become Visible
                vm.SetOAuthModeCommand.Execute(null);
                PumpDispatcher();
                Assert.True(vm.IsOAuthModeEnabled);
                Assert.Equal(TransferBackendMode.GoogleDriveOAuth, memSettings.Load().BackendMode);
                Assert.Equal(Visibility.Visible, FindParentCard(oauthHeader!).Visibility);
                Assert.Equal(Visibility.Visible, FindParentCard(accountsHeader!).Visibility);

                // Switch back to Local Folder mode -> saved local folders restored
                vm.SetLocalFolderModeCommand.Execute(null);
                PumpDispatcher();
                Assert.True(vm.IsLocalFolderMode);
                Assert.Equal(srcLocal, vm.SourceFolderResolvedPath);
                Assert.Equal(dstLocal, vm.DestFolderResolvedPath);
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

    private sealed class FakeLocalDialogService : IDialogService
    {
        public Queue<string> FoldersToReturn { get; init; } = new();
        public bool ConfirmStartResult { get; set; }
        public string? LastErrorMessage { get; private set; }

        public void ShowError(string message) => LastErrorMessage = message;
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => null;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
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
