using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using DriveCopy.App;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace DriveCopy.Tests;

[Collection("WpfApplication")]
public sealed class V114CrashAndResumeRegressionTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyV114Tests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _server = null!;

    public V114CrashAndResumeRegressionTests(ITestOutputHelper output)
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task LiveDataGridAndCollectionView_Parallel1_2_4_NeverThrowsNotSupportedAndUpdatesOnUiThread(int parallelism)
    {
        _server.SimulatedRttMs = 5;
        _server.AddFolder("src-root", $"SrcRoot-{parallelism}", "root");
        _server.AddFolder("src-sub1", "Sub1", "src-root");
        _server.AddFolder("src-sub2", "Sub2", "src-sub1");

        for (var i = 0; i < 8; i++)
        {
            var payload = new byte[128 * 1024 + i * 1024];
            new Random(100 + i).NextBytes(payload);
            _server.AddFile($"bin-{i}", $"file_{i}.bin", payload, i % 2 == 0 ? "src-sub1" : "src-sub2");
        }

        _server.AddFolder("dst-root", $"DstRoot-{parallelism}", "root");

        await RunAsyncInSharedSta(async uiDispatcher =>
        {
            var (vm, _, _, _) = await CreateAuthenticatedVmAsync($"live-p{parallelism}", uiDispatcher);
            vm.MaxParallelismText = parallelism.ToString();

            var window = new MainWindow(vm, autoInitialize: false)
            {
                ShowActivated = false,
                Width = 960,
                Height = 760
            };

            var crossThreadViolations = new ConcurrentQueue<string>();
            var sawActiveTransfer = false;
            var view = CollectionViewSource.GetDefaultView(vm.ActiveTransfers);
            Assert.NotNull(view);

            void TrackItem(ActiveTransferViewItem item)
            {
                item.PropertyChanged += (_, args) =>
                {
                    if (!uiDispatcher.CheckAccess())
                    {
                        crossThreadViolations.Enqueue($"ActiveTransferViewItem.PropertyChanged({args.PropertyName}) off UI thread");
                    }
                };
            }

            ((INotifyCollectionChanged)vm.ActiveTransfers).CollectionChanged += (_, args) =>
            {
                if (!uiDispatcher.CheckAccess())
                {
                    crossThreadViolations.Enqueue($"ActiveTransfers.CollectionChanged({args.Action}) off UI thread");
                }

                if (args.NewItems is not null)
                {
                    sawActiveTransfer = true;
                    foreach (ActiveTransferViewItem item in args.NewItems)
                    {
                        TrackItem(item);
                    }
                }
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                PumpDispatcher();

                vm.SourceFolderInput = "src-root";
                await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
                vm.DestFolderInput = "dst-root";
                await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

                await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
                Assert.Equal(ScanStatusKind.Completed, vm.ScanStatusKind);

                await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
                PumpDispatcher();

                Assert.Empty(crossThreadViolations);
                Assert.True(sawActiveTransfer || vm.VerifiedCountText == "11");
                Assert.Empty(vm.ActiveTransfers);
                Assert.Equal(100.0, vm.OverallProgressPercent);
                Assert.Equal("11", vm.VerifiedCountText);
                Assert.Equal("0", vm.FailedCountText);
                Assert.Equal("0 B", vm.TempUsedText);
                Assert.Equal("0 B", vm.TempReservedText);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public async Task HighFrequencyProgressBurst_300Files_MaintainsDispatcherResponsivenessAndMonotonicCompletion()
    {
        // Part A: CoalescingUiProgress high-frequency burst & responsiveness test
        await RunAsyncInSharedSta(async uiDispatcher =>
        {
            var delivered = new List<int>();
            long lastSeq = 0;
            var seqViolation = false;
            var threadViolation = false;

            var progress = new CoalescingUiProgress<int>(uiDispatcher, (val, seq) =>
            {
                if (!uiDispatcher.CheckAccess())
                {
                    threadViolation = true;
                }

                if (seq <= lastSeq)
                {
                    seqViolation = true;
                }

                lastSeq = seq;
                delivered.Add(val);
            });

            var burstTask = Task.Run(() =>
            {
                Parallel.For(1, 2001, i => progress.Report(i));
            });

            var maxProbeLatencyMs = 0.0;
            for (var p = 0; p < 10; p++)
            {
                var sw = Stopwatch.StartNew();
                await uiDispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
                sw.Stop();
                maxProbeLatencyMs = Math.Max(maxProbeLatencyMs, sw.Elapsed.TotalMilliseconds);
                await Task.Delay(5);
            }

            await burstTask;
            PumpDispatcher();

            Assert.False(threadViolation);
            Assert.False(seqViolation);
            Assert.True(delivered.Count > 0 && delivered.Count < 2000, $"Expected coalescing (<2000 callbacks), got {delivered.Count}");
            Assert.True(maxProbeLatencyMs < 2000, $"UI Dispatcher Input latency too high: {maxProbeLatencyMs:F1}ms");

            var countBeforeCancel = delivered.Count;
            progress.CancelPending();
            for (var i = 0; i < 100; i++)
            {
                progress.Report(99999 + i);
            }

            PumpDispatcher();
            Assert.Equal(countBeforeCancel, delivered.Count);
        });

        // Part B: 300-file mock transfer under live MainWindow + Parallelism=4
        _server.SimulatedRttMs = 0;
        _server.AddFolder("src-300", "ManyPhotos", "root");
        for (var s = 0; s < 5; s++)
        {
            _server.AddFolder($"sub-300-{s}", $"Album_{s}", "src-300");
        }

        for (var i = 0; i < 300; i++)
        {
            var data = Encoding.UTF8.GetBytes($"photo-payload-{i:D4}");
            _server.AddFile($"p300-{i}", $"IMG_{i:D4}.jpg", data, $"sub-300-{i % 5}");
        }

        _server.AddFolder("dst-300", "DestManyPhotos", "root");

        await RunAsyncInSharedSta(async uiDispatcher =>
        {
            var (vm, _, _, _) = await CreateAuthenticatedVmAsync("burst-300", uiDispatcher);
            vm.MaxParallelismText = "4";

            var window = new MainWindow(vm, autoInitialize: false)
            {
                ShowActivated = false,
                Width = 960,
                Height = 760
            };

            var crossThreadViolations = new ConcurrentQueue<string>();
            ((INotifyCollectionChanged)vm.ActiveTransfers).CollectionChanged += (_, args) =>
            {
                if (!uiDispatcher.CheckAccess())
                {
                    crossThreadViolations.Enqueue($"CollectionChanged off UI thread: {args.Action}");
                }
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                PumpDispatcher();

                vm.SourceFolderInput = "src-300";
                await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
                vm.DestFolderInput = "dst-300";
                await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

                await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();
                await ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
                PumpDispatcher();

                Assert.Empty(crossThreadViolations);
                Assert.Equal(100.0, vm.OverallProgressPercent);
                Assert.Equal("306", vm.VerifiedCountText);
                Assert.Equal("0", vm.FailedCountText);
                Assert.Empty(vm.ActiveTransfers);
                Assert.Equal("0 B", vm.TempUsedText);
                Assert.Equal("0 B", vm.TempReservedText);
                _output.WriteLine($"300-file live UI test completed cleanly: Verified={vm.VerifiedCountText}, Overall={vm.OverallProgressPercent}%");
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public async Task LiveCollectionView_PauseResumeCancel_NeverThrowsCrossThreadException()
    {
        _server.SimulatedRttMs = 15;
        _server.AddFolder("src-prc", "PauseResumeCancel", "root");
        for (var i = 0; i < 10; i++)
        {
            var payload = new byte[64 * 1024];
            new Random(200 + i).NextBytes(payload);
            _server.AddFile($"prc-{i}", $"chunk_{i}.dat", payload, "src-prc");
        }

        _server.AddFolder("src-cancel", "CancelTest", "root");
        for (var i = 0; i < 10; i++)
        {
            _server.AddFile($"can-{i}", $"cancel_{i}.dat", new byte[32 * 1024], "src-cancel");
        }

        _server.AddFolder("dst-prc", "DestPrc", "root");

        await RunAsyncInSharedSta(async uiDispatcher =>
        {
            var (vm, _, _, _) = await CreateAuthenticatedVmAsync("prc-live", uiDispatcher);
            vm.MaxParallelismText = "2";

            var window = new MainWindow(vm, autoInitialize: false)
            {
                ShowActivated = false,
                Width = 960,
                Height = 760
            };

            var crossThreadViolations = new ConcurrentQueue<string>();
            ((INotifyCollectionChanged)vm.ActiveTransfers).CollectionChanged += (_, args) =>
            {
                if (!uiDispatcher.CheckAccess())
                {
                    crossThreadViolations.Enqueue($"CollectionChanged off UI thread: {args.Action}");
                }
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                PumpDispatcher();

                // 1. Start -> Pause -> Resume -> Complete
                vm.SourceFolderInput = "src-prc";
                await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
                vm.DestFolderInput = "dst-prc";
                await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();
                await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

                var runTask = ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
                var waited = 0;
                while (!vm.PauseCommand.CanExecute(null) && waited < 3000)
                {
                    await Task.Delay(25);
                    waited += 25;
                }

                if (vm.PauseCommand.CanExecute(null))
                {
                    await Task.Delay(60);
                    vm.PauseCommand.Execute(null);
                    PumpDispatcher();
                    Assert.True(vm.IsPaused);
                    await Task.Delay(80);
                    if (vm.ResumeCommand.CanExecute(null))
                    {
                        await ((AsyncRelayCommand)vm.ResumeCommand).ExecuteAsync();
                        PumpDispatcher();
                    }
                }

                await runTask;
                PumpDispatcher();

                Assert.Equal(100.0, vm.OverallProgressPercent);
                Assert.Equal("11", vm.VerifiedCountText);
                Assert.Empty(vm.ActiveTransfers);

                // 2. Start -> Cancel mid-run
                vm.SourceFolderInput = "src-cancel";
                await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
                await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

                var cancelRunTask = ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
                await Task.Delay(60);
                if (vm.CancelCommand.CanExecute(null))
                {
                    vm.CancelCommand.Execute(null);
                }

                await cancelRunTask;
                PumpDispatcher();

                Assert.Empty(crossThreadViolations);
                Assert.Empty(vm.ActiveTransfers);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public async Task FamilyShareCrashState_Restores284FoldersAndDeletesPartial28KBTemp_ResumesWithZeroFolderDuplicates()
    {
        const string jobId = "job-famshare-crash";
        const int folderCount = 284;
        const int fileCount = 8;

        // Build 284 folders in source ("家族共有" + 283 subfolders)
        _server.AddFolder("src-fam-root", "家族共有", "root");
        var folders = new List<(string Id, string ParentId, string Name, string RelPath, int Depth, string DestId)>
        {
            ("src-fam-root", "root", "家族共有", "家族共有", 0, "dst-fam-root")
        };

        for (var i = 1; i < folderCount; i++)
        {
            var id = $"src-fam-{i:D3}";
            var parentId = i <= 20 ? "src-fam-root" : $"src-fam-{(i % 20) + 1:D3}";
            var parentRel = folders.First(f => f.Id == parentId).RelPath;
            var depth = folders.First(f => f.Id == parentId).Depth + 1;
            var name = $"Album_{i:D3}";
            var rel = $"{parentRel}/{name}";
            _server.AddFolder(id, name, parentId);
            folders.Add((id, parentId, name, rel, depth, $"dst-fam-{i:D3}"));
        }

        // Destination root + pre-created 284 destination folders with appProperties
        _server.AddFolder("dest-parent-root", "BackupTarget", "root");
        foreach (var f in folders)
        {
            var dstParent = f.Depth == 0
                ? "dest-parent-root"
                : folders.First(p => p.Id == f.ParentId).DestId;
            var created = _server.AddFolder(f.DestId, f.Name, dstParent);
            created.AppProperties = new Dictionary<string, string>
            {
                ["dc_job"] = jobId,
                ["dc_src"] = f.Id
            };
        }

        // Add binary files inside leaf folders
        var files = new List<(string Id, string ParentId, string Name, string RelPath, int Depth, byte[] Data)>();
        for (var i = 0; i < fileCount; i++)
        {
            var parent = folders[200 + i];
            var data = new byte[64 * 1024 + i * 512];
            new Random(500 + i).NextBytes(data);
            var id = $"fam-file-{i:D2}";
            var name = $"family_photo_{i:D2}.jpg";
            _server.AddFile(id, name, data, parent.Id);
            files.Add((id, parent.Id, name, $"{parent.RelPath}/{name}", parent.Depth + 1, data));
        }

        await RunAsyncInSharedSta(async uiDispatcher =>
        {
            var tag = "fam-crash-resume";
            var store = new DpapiSecretStore(Path.Combine(_tempDir, $"sec-{tag}"));
            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
            var dialog = new StubDialogService
            {
                ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret"),
                ConfirmStartResult = true
            };
            var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
            var repo = new SqliteJobRepository(Path.Combine(_tempDir, $"db-{tag}.db"));
            var workDir = Path.Combine(_tempDir, $"work-{tag}");
            Directory.CreateDirectory(workDir);

            // Create partial 28 KB (28,672 bytes) .tmp file for first binary file
            var quotaHelper = new TempQuotaManager(workDir, 1_000_000_000L, disk, safetyMarginBytes: 0);
            var partialTempPath = quotaHelper.BuildSafeTempFilePath(jobId, files[0].Id);
            await File.WriteAllBytesAsync(partialTempPath, new byte[28_672]);
            Assert.True(File.Exists(partialTempPath));

            // Seed crashed Running job in SQLite
            var now = DateTimeOffset.UtcNow;
            var jobRec = new PersistedJobRecord(
                JobId: jobId,
                SourceFolderId: "src-fam-root",
                SourceFolderName: "家族共有",
                SourceFolderPath: "マイドライブ / 家族共有",
                DestParentId: "dest-parent-root",
                DestFolderName: "BackupTarget",
                DestFolderPath: "マイドライブ / BackupTarget",
                TempDir: workDir,
                MaxQuotaBytes: 1_000_000_000L,
                MaxParallelism: 4,
                OversizePolicy: OversizeFilePolicy.Hold,
                ConflictPolicy: DestinationConflictPolicy.CreateDistinctName,
                Status: JobStatus.Running,
                CreatedAtUtc: now.AddMinutes(-5),
                UpdatedAtUtc: now);

            var itemRecords = new List<PersistedJobItemRecord>();
            foreach (var f in folders)
            {
                itemRecords.Add(new PersistedJobItemRecord(
                    JobId: jobId,
                    SourceId: f.Id,
                    SourceParentId: f.ParentId,
                    RelativePath: f.RelPath,
                    Name: f.Name,
                    MimeType: DriveFileMetadata.FolderMimeType,
                    Kind: ItemTransferKind.Folder,
                    Depth: f.Depth,
                    SourceSize: 0,
                    SourceModifiedUtc: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    SourceSha256: null,
                    SourceMd5: null,
                    DestId: f.DestId,
                    DestName: f.Name,
                    State: TransferItemState.Verified,
                    HoldReason: null,
                    ErrorMessage: null,
                    LocalSha256: null,
                    LocalMd5: null,
                    RemoteChecksum: null,
                    AlgorithmUsed: null,
                    RetryCount: 0,
                    TempFilePath: null,
                    EncryptedUploadSessionKey: null,
                    UpdatedAtUtc: now));
            }

            for (var i = 0; i < files.Count; i++)
            {
                var f = files[i];
                var meta = _server.GetStoredFile(f.Id)!;
                var sha256Hex = Convert.ToHexStringLower(SHA256.HashData(f.Data));
                var md5Hex = Convert.ToHexStringLower(MD5.HashData(f.Data));
                itemRecords.Add(new PersistedJobItemRecord(
                    JobId: jobId,
                    SourceId: f.Id,
                    SourceParentId: f.ParentId,
                    RelativePath: f.RelPath,
                    Name: f.Name,
                    MimeType: "application/octet-stream",
                    Kind: ItemTransferKind.BinaryFile,
                    Depth: f.Depth,
                    SourceSize: f.Data.Length,
                    SourceModifiedUtc: meta.ModifiedTime,
                    SourceSha256: sha256Hex,
                    SourceMd5: md5Hex,
                    DestId: null,
                    DestName: null,
                    State: i == 0 ? TransferItemState.InProgress : TransferItemState.Pending,
                    HoldReason: null,
                    ErrorMessage: null,
                    LocalSha256: null,
                    LocalMd5: null,
                    RemoteChecksum: null,
                    AlgorithmUsed: null,
                    RetryCount: 0,
                    TempFilePath: i == 0 ? partialTempPath : null,
                    EncryptedUploadSessionKey: null,
                    UpdatedAtUtc: now));
            }

            await repo.CreateJobWithItemsAsync(jobRec, itemRecords);

            // Seed 284 folder log entries
            for (var i = 0; i < folders.Count; i++)
            {
                var f = folders[i];
                await repo.UpdateItemAndAppendLogAsync(
                    itemRecords[i],
                    new TransferLogEntry(
                        0,
                        jobId,
                        now,
                        f.Id,
                        f.RelPath,
                        f.DestId,
                        f.RelPath,
                        f.Name,
                        0,
                        null,
                        null,
                        CoreStrings.LogStatusSkipped,
                        CoreStrings.LogStatusCompleted,
                        CoreStrings.LogStatusCompleted,
                        0,
                        TransferItemState.Verified,
                        CoreStrings.VerificationPassed));
            }

            var settingsSvc = new AppSettingsService(Path.Combine(_tempDir, $"ui-{tag}.json"));
            var themeSvc = new ThemeService(settingsSvc, new FixedSystemThemeDetector(false), applyToWpfApplication: false);
            var vm = new MainViewModel(
                store,
                oauth,
                dialog,
                disk,
                _server.DriveEndpoints,
                new HttpClient(),
                repo,
                themeSvc,
                new AppInfoProvider(typeof(MainViewModel).Assembly),
                uiDispatcher: uiDispatcher);

            await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
            _server.NextAuthUserEmail = "src@example.com";
            await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
            _server.NextAuthUserEmail = "dst@example.com";
            await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

            var window = new MainWindow(vm, autoInitialize: false)
            {
                ShowActivated = false,
                Width = 960,
                Height = 760
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                await vm.InitializeAsync();
                PumpDispatcher();

                Assert.Equal("284", vm.VerifiedCountText);
                Assert.True(vm.ResumeCommand.CanExecute(null));

                var folderCountBefore = _server.GetAllStoredFiles().Count(f => f.IsFolder);
                var requestCountBefore = _server.GetRequestLog().Count;

                await ((AsyncRelayCommand)vm.ResumeCommand).ExecuteAsync();
                PumpDispatcher();

                var folderCountAfter = _server.GetAllStoredFiles().Count(f => f.IsFolder);
                var requestsDuringResume = _server.GetRequestLog().Skip(requestCountBefore).ToList();

                // Zero duplicate folder creations
                Assert.Equal(folderCountBefore, folderCountAfter);
                Assert.DoesNotContain(requestsDuringResume, r => r.StartsWith("POST /drive/v3/files", StringComparison.OrdinalIgnoreCase));

                // Partial 28KB .tmp deleted & temp workspace clean
                Assert.False(File.Exists(partialTempPath));
                Assert.Equal("0 B", vm.TempUsedText);
                Assert.Equal("0 B", vm.TempReservedText);
                Assert.Equal(100.0, vm.OverallProgressPercent);
                Assert.Equal((folderCount + fileCount).ToString(), vm.VerifiedCountText);

                // All 284 folder logs + 8 file logs preserved
                var allLogs = await repo.QueryLogsAsync(jobId);
                Assert.True(allLogs.Count >= folderCount + fileCount);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public void CrashLogService_WritesStructuredRedactedLog()
    {
        var logsDir = Path.Combine(_tempDir, "crash-logs");
        var crashSvc = new CrashLogService(logsDir, typeof(MainViewModel).Assembly);
        crashSvc.SetContextProvider(() => new CrashExecutionContext("Transfer:Uploading", "job-crash-01"));

        var innerSecretEx = new InvalidOperationException(
            "Token failed with Bearer ya29.super_secret_access_token and \"refresh_token\":\"1//super_secret_refresh\" and \"client_secret\":\"GOCSPX-topsecret\"");
        var uploadSecretEx = new HttpRequestException(
            "Upload failed at https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=SECRET_UPLOAD_SESSION_999",
            innerSecretEx);
        var aggregate = new AggregateException("Outer crash wrapper", uploadSecretEx);

        var writtenPath = crashSvc.WriteCrashLog(
            "UnitTest.DispatcherUnhandledException",
            aggregate,
            isTerminating: true,
            faultingThread: Thread.CurrentThread,
            isUiThread: true);

        Assert.True(File.Exists(writtenPath));
        Assert.StartsWith(Path.GetFullPath(logsDir), Path.GetFullPath(writtenPath), StringComparison.OrdinalIgnoreCase);

        var content = File.ReadAllText(writtenPath, Encoding.UTF8);
        Assert.Contains("LocalTime:", content);
        Assert.Contains("UtcTime:", content);
        var expectedVersion = new AppInfoProvider(typeof(MainViewModel).Assembly).GetAppInfo().Version;
        Assert.Contains($"AppVersion: {expectedVersion}", content);
        Assert.Contains("Transfer:Uploading", content);
        Assert.Contains("job-crash-01", content);
        Assert.Contains("Thread: Id=", content);
        Assert.Contains("AggregateException", content);
        Assert.Contains("HttpRequestException", content);
        Assert.Contains("InvalidOperationException", content);

        // Secrets must be completely redacted
        Assert.DoesNotContain("ya29.super_secret_access_token", content, StringComparison.Ordinal);
        Assert.DoesNotContain("1//super_secret_refresh", content, StringComparison.Ordinal);
        Assert.DoesNotContain("GOCSPX-topsecret", content, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_UPLOAD_SESSION_999", content, StringComparison.Ordinal);
    }

    [Fact]
    public void CoalescingUiProgress_AndInvokeOnUi_WhenDispatcherShutDown_DoNotThrowOrHang()
    {
        Dispatcher? dedicatedDispatcher = null;
        using var ready = new ManualResetEventSlim(false);
        var staThread = new Thread(() =>
        {
            dedicatedDispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dedicatedDispatcher));
            ready.Set();
            Dispatcher.Run();
        })
        {
            IsBackground = true
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        ready.Wait();

        Assert.NotNull(dedicatedDispatcher);

        var callbackCount = 0;
        var progress = new CoalescingUiProgress<int>(dedicatedDispatcher, (_, _) => Interlocked.Increment(ref callbackCount));

        dedicatedDispatcher!.InvokeShutdown();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(5)), "Dedicated STA Dispatcher thread did not exit promptly after InvokeShutdown.");

        Assert.True(dedicatedDispatcher.HasShutdownStarted || dedicatedDispatcher.HasShutdownFinished);

        // None of these should throw or hang
        progress.Report(1);
        progress.Report(2);
        UiDispatcherHelper.InvokeOnUi(dedicatedDispatcher, () => Interlocked.Increment(ref callbackCount));
        progress.CancelPending();

        Assert.Equal(0, callbackCount);
    }

    private async Task<(MainViewModel Vm, SqliteJobRepository Repo, string TempWorkDir, DpapiSecretStore Store)> CreateAuthenticatedVmAsync(
        string tag,
        Dispatcher uiDispatcher)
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
        var crashSvc = new CrashLogService(Path.Combine(_tempDir, $"logs-{tag}"), typeof(MainViewModel).Assembly);

        var vm = new MainViewModel(
            store,
            oauth,
            dialog,
            disk,
            _server.DriveEndpoints,
            new HttpClient(),
            repo,
            themeSvc,
            new AppInfoProvider(typeof(MainViewModel).Assembly),
            crashSvc,
            uiDispatcher);

        var workDir = Path.Combine(_tempDir, $"work-{tag}");
        vm.TempFolderPath = workDir;
        vm.MaxQuotaGbText = "1";

        await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "src@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
        _server.NextAuthUserEmail = "dst@example.com";
        await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

        return (vm, repo, workDir, store);
    }

    private static readonly object StaInitLock = new();
    private static Dispatcher? _sharedStaDispatcher;

    private static async Task RunAsyncInSharedSta(Func<Dispatcher, Task> asyncAction)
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

        _sharedStaDispatcher.Invoke(EnsureWpfApplicationResources);

        var op = _sharedStaDispatcher.InvokeAsync(() => asyncAction(_sharedStaDispatcher));
        var task = await op.Task.ConfigureAwait(false);
        await task.ConfigureAwait(false);
    }

    private static void EnsureWpfApplicationResources()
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
}
