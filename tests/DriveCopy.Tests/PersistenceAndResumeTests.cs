using System.Security.Cryptography;
using System.Text;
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
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed class PersistenceAndResumeTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyPhase2Tests", Guid.NewGuid().ToString("N"));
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
    public void DriveAppPropertiesHelper_Enforces124Utf8BytesLimit()
    {
        var longMultibyteSourceId = new string('あ', 60); // 180 UTF-8 bytes > 124
        var props = DriveAppPropertiesHelper.CreateForFile("job-123456", longMultibyteSourceId, DateTimeOffset.UtcNow);

        foreach (var kv in props)
        {
            var bytes = Encoding.UTF8.GetByteCount(kv.Key) + Encoding.UTF8.GetByteCount(kv.Value);
            Assert.True(bytes <= DriveAppPropertiesHelper.MaxEntryUtf8Bytes);
        }

        var oversized = new Dictionary<string, string>
        {
            ["dc_custom"] = new string('x', 120)
        };
        Assert.Throws<ArgumentException>(() => DriveAppPropertiesHelper.ValidateEntries(oversized));
    }

    [Fact]
    public async Task CrashMidJob_NewRepositoryAndEngineResumes_ZeroDuplicatesAndCompletesAll()
    {
        _server.AddFolder("src-root", "CrashFolder", "root");
        _server.AddFolder("src-sub", "Sub", "src-root");
        _server.AddFile("f1", "first.bin", CreateBytes(16_384, 1), "src-root");
        _server.AddFile("f2", "second.bin", CreateBytes(24_576, 2), "src-sub");
        _server.AddFolder("dest-parent", "Target", "root");

        var dbPath = Path.Combine(_tempDir, "crash-resume.db");
        var secretsDir = Path.Combine(_tempDir, "secrets");
        var workDir = Path.Combine(_tempDir, "work");

        var (oauth, cfg, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var repo1 = new SqliteJobRepository(dbPath);
        var secretStore1 = new DpapiSecretStore(secretsDir);
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm1 = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);

        using var cts = new CancellationTokenSource();
        TransferEngine? engine1 = null;
        engine1 = new TransferEngine(
            sourceClient,
            destClient,
            qm1,
            secretStore: secretStore1,
            repository: repo1,
            onItemPersistedAsync: (rec, _) =>
            {
                if (rec.Item.Metadata.Id == "f1" && rec.State == TransferItemState.Verified)
                {
                    cts.Cancel();
                }

                return Task.CompletedTask;
            });

        var run1 = await engine1.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions { JobId = "job-crash-1" },
            cancellationToken: cts.Token);

        Assert.True(run1.WasCancelled);

        // Simulate app restart with fresh repository, secret store, quota manager, and engine
        var repo2 = new SqliteJobRepository(dbPath);
        var secretStore2 = new DpapiSecretStore(secretsDir);
        var qm2 = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);
        var engine2 = new TransferEngine(sourceClient, destClient, qm2, secretStore: secretStore2, repository: repo2);

        var run2 = await engine2.ResumeJobAsync("job-crash-1");

        Assert.True(run2.IsFullyVerified);
        var allStored = _server.GetAllStoredFiles();
        Assert.Single(allStored, f => f.Name == "CrashFolder" && f.Id.StartsWith("dest-folder-", StringComparison.Ordinal));
        Assert.Single(allStored, f => f.Name == "Sub" && f.Id.StartsWith("dest-folder-", StringComparison.Ordinal));
        Assert.Single(allStored, f => f.Name == "first.bin" && f.Id.StartsWith("dest-file-", StringComparison.Ordinal));
        Assert.Single(allStored, f => f.Name == "second.bin" && f.Id.StartsWith("dest-file-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PartialFailedTempFile_ReusedWhenHashMatches_AndRedownloadedWhenCorrupted()
    {
        var goodPayload = CreateBytes(32_768, 10);
        var badPayload = CreateBytes(32_768, 20);
        _server.AddFolder("src-root", "TempReuse", "root");
        _server.AddFile("good-file", "good.bin", goodPayload, "src-root");
        _server.AddFile("bad-file", "bad.bin", badPayload, "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var dbPath = Path.Combine(_tempDir, "temp-reuse.db");
        var secretsDir = Path.Combine(_tempDir, "secrets-reuse");
        var workDir = Path.Combine(_tempDir, "work-reuse");
        Directory.CreateDirectory(workDir);

        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);

        const string jobId = "job-reuse-1";
        var goodTempPath = qm.BuildSafeTempFilePath(jobId, "good-file");
        var badTempPath = qm.BuildSafeTempFilePath(jobId, "bad-file");
        await File.WriteAllBytesAsync(goodTempPath, goodPayload);

        var corruptedBytes = badPayload.ToArray();
        corruptedBytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(badTempPath, corruptedBytes);

        // Pre-seed job as interrupted with both temp files on disk
        var now = DateTimeOffset.UtcNow;
        var persistedJob = new PersistedJobRecord(
            jobId, summary.SourceRoot.Id, summary.SourceRoot.Name, summary.SourceRoot.FullPath,
            destInfo.Id, destInfo.Name, destInfo.FullPath, workDir, 10_000_000, 1,
            OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.Cancelled, now, now);

        var items = summary.Items.Select(item =>
        {
            var rec = new TransferItemRecord { Item = item, State = TransferItemState.Pending };
            if (item.Metadata.Id == "good-file")
            {
                rec.TempFilePath = goodTempPath;
            }
            else if (item.Metadata.Id == "bad-file")
            {
                rec.TempFilePath = badTempPath;
            }

            return PersistedJobItemRecord.FromTransferItemRecord(jobId, rec);
        });

        await repo.CreateJobWithItemsAsync(persistedJob, items);

        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        var result = await engine.ResumeJobAsync(jobId);

        Assert.True(result.IsFullyVerified);

        // good-file reused temp without GET ?alt=media! bad-file was re-downloaded!
        var logs = _server.GetRequestLog();
        Assert.DoesNotContain(logs, l => l.Contains("/drive/v3/files/good-file?alt=media", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Contains("/drive/v3/files/bad-file?alt=media", StringComparison.Ordinal));

        var goodLogs = await repo.QueryLogsAsync(jobId, searchText: "good.bin");
        Assert.Contains(goodLogs, l => l.DownloadStatus == CoreStrings.LogStatusReusedTemp);
    }

    [Fact]
    public async Task PartialResumableUpload_SessionUriEncryptedInDpapiNotSqlite_AndResumesFromOffset()
    {
        var payload = CreateBytes(600 * 1024, 33); // 600 KiB
        _server.AddFolder("src-root", "UploadResume", "root");
        _server.AddFile("big-1", "resume600k.bin", payload, "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var dbPath = Path.Combine(_tempDir, "session-resume.db");
        var secretsDir = Path.Combine(_tempDir, "secrets-sess");
        var workDir = Path.Combine(_tempDir, "work-sess");
        Directory.CreateDirectory(workDir);

        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);

        const string jobId = "job-sess-1";
        var destRoot = await destClient.CreateFolderAsync("UploadResume", "dest-parent", DriveAppPropertiesHelper.CreateForFolder(jobId, "src-root"));

        var tempPath = qm.BuildSafeTempFilePath(jobId, "big-1");
        await File.WriteAllBytesAsync(tempPath, payload);

        // Initiate upload and upload only first 256 KiB chunk
        var appProps = DriveAppPropertiesHelper.CreateForFile(jobId, "big-1", summary.Items.First(i => i.Metadata.Id == "big-1").Metadata.ModifiedTime);
        var sessionUri = await destClient.InitiateResumableUploadAsync("resume600k.bin", destRoot.Id, "application/octet-stream", payload.LongLength, appProps);
        var firstChunkStatus = await destClient.UploadChunkAsync(sessionUri, payload.AsMemory(0, GoogleDriveApiClient.RequiredChunkAlignmentBytes), 0, payload.LongLength);
        Assert.False(firstChunkStatus.IsCompleted);

        var sessionKey = TransferEngine.BuildUploadSessionSecretKey(jobId, "big-1");
        await secretStore.SaveSecretAsync(sessionKey, sessionUri.AbsoluteUri);

        // Persist interrupted state to SQLite
        var now = DateTimeOffset.UtcNow;
        var persistedJob = new PersistedJobRecord(
            jobId, summary.SourceRoot.Id, summary.SourceRoot.Name, summary.SourceRoot.FullPath,
            destInfo.Id, destInfo.Name, destInfo.FullPath, workDir, 10_000_000, 1,
            OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.Running, now, now);

        var items = summary.Items.Select(item =>
        {
            var rec = new TransferItemRecord { Item = item, State = TransferItemState.Pending };
            if (item.Metadata.Id == "src-root")
            {
                rec.DestinationId = destRoot.Id;
                rec.DestinationName = destRoot.Name;
                rec.State = TransferItemState.Verified;
            }
            else if (item.Metadata.Id == "big-1")
            {
                rec.TempFilePath = tempPath;
                rec.EncryptedUploadSessionKey = sessionKey;
                rec.State = TransferItemState.InProgress;
            }

            return PersistedJobItemRecord.FromTransferItemRecord(jobId, rec);
        });
        await repo.CreateJobWithItemsAsync(persistedJob, items);

        // Verify SQLite DB does NOT contain plaintext session URI or upload_id!
        var dbRawText = Encoding.UTF8.GetString(await ReadAllBytesSharedAsync(dbPath));
        Assert.DoesNotContain("upload_id=", dbRawText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/upload/drive/v3/sessions/", dbRawText, StringComparison.OrdinalIgnoreCase);

        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        var resumed = await engine.ResumeJobAsync(jobId);

        Assert.True(resumed.IsFullyVerified);
        Assert.False(await secretStore.ExistsAsync(sessionKey)); // Secret cleaned up after verification!

        var logs = await repo.QueryLogsAsync(jobId, searchText: "resume600k.bin");
        Assert.Contains(logs, l => l.UploadStatus == CoreStrings.LogStatusResumedUpload);
    }

    [Fact]
    public async Task UploadResponseUncertain_ServerCommitsAndDropsConnection_ResumeDeduplicatesViaAppProperties()
    {
        var payload = CreateBytes(100_000, 77);
        _server.AddFolder("src-root", "UncertainRoot", "root");
        _server.AddFile("u1", "uncertain.bin", payload, "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var dbPath = Path.Combine(_tempDir, "uncertain.db");
        var secretsDir = Path.Combine(_tempDir, "secrets-uncertain");
        var workDir = Path.Combine(_tempDir, "work-uncertain");

        // Use MaxRetries=0 so the simulated TCP drop surfaces immediately as a failed upload response
        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir, maxRetries: 0);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);

        _server.DropFinalUploadResponseAfterCommitOnce = true;

        var firstRun = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { JobId = "job-uncertain", EnableInlineUncertainUploadRecovery = false });
        Assert.False(firstRun.IsFullyVerified);
        Assert.Equal(1, firstRun.Records.Count(r => r.State == TransferItemState.Failed));

        // Resume: server already committed destination file -> appProperties lookup finds & verifies without duplicating!
        var resumed = await engine.ResumeJobAsync("job-uncertain");
        Assert.True(resumed.IsFullyVerified);

        var destCopies = _server.GetAllStoredFiles().Where(f => f.Name == "uncertain.bin" && f.Id.StartsWith("dest-file-", StringComparison.Ordinal)).ToList();
        Assert.Single(destCopies);
        Assert.Equal(payload, destCopies[0].Content);
    }

    [Fact]
    public async Task SourceModifiedWhileInterrupted_ResumeDetectsModificationAndHoldsInsteadOfFalselyVerifying()
    {
        var payload = CreateBytes(64_000, 55);
        _server.AddFolder("src-root", "ModifiedRoot", "root");
        var srcMeta = _server.AddFile("m1", "changing.bin", payload, "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var dbPath = Path.Combine(_tempDir, "modified-resume.db");
        var secretsDir = Path.Combine(_tempDir, "secrets-mod");
        var workDir = Path.Combine(_tempDir, "work-mod");

        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir, maxRetries: 0);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);

        _server.DropFinalUploadResponseAfterCommitOnce = true;
        var firstRun = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { JobId = "job-mod", EnableInlineUncertainUploadRecovery = false });
        Assert.False(firstRun.IsFullyVerified);

        // Source file changes while app is offline
        _server.SimulateSourceModification("m1", CreateBytes(64_000, 99), srcMeta.ModifiedTime.AddMinutes(10));

        var resumed = await engine.ResumeJobAsync("job-mod");
        Assert.False(resumed.IsFullyVerified);

        var rec = Assert.Single(resumed.Records, r => r.Item.Metadata.Id == "m1");
        Assert.Equal(TransferItemState.OnHold, rec.State);
        Assert.Equal(CoreStrings.VerificationSourceModified, rec.HoldReason);
    }

    [Fact]
    public async Task AuthTokenExpiryMidTransfer_AutomaticRefreshAndTransferCompletes()
    {
        _server.AddFolder("src-root", "TokenExpiry", "root");
        _server.AddFile("t1", "token.bin", CreateBytes(16_384, 5), "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var dbPath = Path.Combine(_tempDir, "token-expiry.db");
        var secretsDir = Path.Combine(_tempDir, "secrets-tok");
        var workDir = Path.Combine(_tempDir, "work-tok");

        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        // Expire all active access tokens on server before transfer starts
        _server.ExpireAllAccessTokens();

        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);

        var result = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { JobId = "job-tok" });
        Assert.True(result.IsFullyVerified);
        Assert.True(_server.TokenRefreshCount >= 2); // Both Source and Destination refreshed transparently!
    }

    [Fact]
    public async Task LogQueryAndCsvExport_FiltersByStateAndKeyword_RedactsSecretsAndNeutralizesFormulas()
    {
        var dbPath = Path.Combine(_tempDir, "logs-query.db");
        var repo = new SqliteJobRepository(dbPath);
        var now = DateTimeOffset.UtcNow;

        var job = new PersistedJobRecord(
            "job-log-1", "src", "Src", "Src", "dst", "Dst", "Dst", _tempDir, 1000, 1,
            OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.CompletedWithIssues, now, now);

        var item1 = new PersistedJobItemRecord(
            "job-log-1", "s1", "src", "Src/=cmd.txt", "=cmd.txt", "text/plain", ItemTransferKind.BinaryFile, 1,
            100, now, "abc", "def", "d1", "=cmd.txt", TransferItemState.Verified, null, null, "abc", "def", "abc",
            ChecksumAlgorithm.Sha256, 0, null, null, now);

        var item2 = new PersistedJobItemRecord(
            "job-log-1", "s2", "src", "Src/+fail.txt", "+fail.txt", "text/plain", ItemTransferKind.BinaryFile, 1,
            200, now, null, null, null, null, TransferItemState.Failed, null,
            "Error Bearer ya29.SecretAccessToken uri=https://www.googleapis.com/upload/drive/v3/files?upload_id=XYZ",
            null, null, null, null, 2, null, null, now);

        await repo.CreateJobWithItemsAsync(job, [item1, item2]);

        await repo.UpdateItemAndAppendLogAsync(item1, new TransferLogEntry(
            0, "job-log-1", now, "s1", "Src/=cmd.txt", "d1", "=cmd.txt", "=cmd.txt", 100, "Sha256", "abc",
            "Done", "Done", "Done", 0, TransferItemState.Verified, "@SUM(1,2)"));

        await repo.UpdateItemAndAppendLogAsync(item2, new TransferLogEntry(
            0, "job-log-1", now.AddSeconds(1), "s2", "Src/+fail.txt", null, null, "+fail.txt", 200, null, null,
            "Failed", "Skipped", "Failed", 2, TransferItemState.Failed,
            "-2+3 Bearer ya29.SecretAccessToken https://www.googleapis.com/upload/drive/v3/files?upload_id=XYZ"));

        var failedLogs = await repo.QueryLogsAsync("job-log-1", TransferItemState.Failed);
        Assert.Single(failedLogs);
        Assert.DoesNotContain("ya29.SecretAccessToken", failedLogs[0].Message);
        Assert.DoesNotContain("upload_id=XYZ", failedLogs[0].Message);

        var keywordLogs = await repo.QueryLogsAsync("job-log-1", searchText: "=cmd");
        Assert.Single(keywordLogs);

        var csvPath = Path.Combine(_tempDir, "exported.csv");
        var allLogs = await repo.QueryLogsAsync("job-log-1");
        await CsvLogExporter.ExportAsync(csvPath, allLogs);

        var csvText = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("'=cmd.txt", csvText);
        Assert.Contains("'+fail.txt", csvText);
        Assert.Contains("'@SUM(1,2)", csvText);
        Assert.Contains("'-2+3", csvText);
        Assert.DoesNotContain("ya29.SecretAccessToken", csvText);
        Assert.DoesNotContain("upload_id=XYZ", csvText);
    }

    [Fact]
    public async Task MainViewModel_StartupRestoresUnfinishedJob_AndResumesCleanly()
    {
        _server.AddFolder("src-root", "VmResumeRoot", "root");
        _server.AddFile("r1", "file1.bin", CreateBytes(12_000, 11), "src-root");
        _server.AddFolder("dest-parent", "DestRoot", "root");

        var dbPath = Path.Combine(_tempDir, "vm-resume.db");
        var secretsDir = Path.Combine(_tempDir, "vm-secrets");
        var workDir = Path.Combine(_tempDir, "vm-work");

        var store = new DpapiSecretStore(secretsDir);
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");
        await oauth.SaveClientConfigAsync(cfg);

        _server.NextAuthUserEmail = "src@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);
        _server.NextAuthUserEmail = "dst@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var repo = new SqliteJobRepository(dbPath);
        var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, endpoints: _server.DriveEndpoints, clientConfig: cfg);
        var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, endpoints: _server.DriveEndpoints, clientConfig: cfg);
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");

        var now = DateTimeOffset.UtcNow;
        var persistedJob = new PersistedJobRecord(
            "job-vm-1", summary.SourceRoot.Id, summary.SourceRoot.Name, summary.SourceRoot.FullPath,
            destInfo.Id, destInfo.Name, destInfo.FullPath, workDir, 1_000_000_000L, 1,
            OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.Cancelled, now, now);

        await repo.CreateJobWithItemsAsync(
            persistedJob,
            summary.Items.Select(i => PersistedJobItemRecord.FromTransferItemRecord("job-vm-1", new TransferItemRecord
            {
                Item = i,
                State = TransferItemState.Pending
            })));

        // Boot fresh MainViewModel
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var vm = new MainViewModel(store, oauth, new NoOpDialogService(), disk, _server.DriveEndpoints, new HttpClient(), repo);
        await vm.InitializeAsync();

        Assert.True(vm.ResumeCommand.CanExecute(null));
        Assert.Contains("VmResumeRoot", vm.StatusMessage);

        await ((DriveCopy.App.Commands.AsyncRelayCommand)vm.ResumeCommand).ExecuteAsync();

        Assert.NotNull(vm.LastTransferResult);
        Assert.True(vm.LastTransferResult!.IsFullyVerified);
    }

    private async Task<(GoogleOAuthService OAuth, OAuthClientConfig Config, GoogleDriveApiClient Source, GoogleDriveApiClient Dest)> CreateClientsAsync(
        string secretsDir,
        int maxRetries = 3)
    {
        var store = new DpapiSecretStore(secretsDir);
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

        _server.NextAuthUserEmail = "src@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);
        _server.NextAuthUserEmail = "dst@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var retryHandler = new TransientHttpRetryHandler(
            new HttpClientHandler { AllowAutoRedirect = false },
            new RetryPolicyOptions { MaxRetries = maxRetries },
            delayAsync: (_, _) => Task.CompletedTask);
        var http = new HttpClient(retryHandler);

        return (
            oauth,
            cfg,
            new GoogleDriveApiClient(AccountRole.Source, oauth, http, _server.DriveEndpoints, cfg),
            new GoogleDriveApiClient(AccountRole.Destination, oauth, http, _server.DriveEndpoints, cfg));
    }

    private static async Task<byte[]> ReadAllBytesSharedAsync(string path)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static byte[] CreateBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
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

    private sealed class NoOpDialogService : IDialogService
    {
        public void ShowError(string message) { }
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => null;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => true;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowUserManualDialog(UserManualViewModel viewModel) { }
        public void ShowAboutDialog(AboutViewModel viewModel) { }
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }
}
