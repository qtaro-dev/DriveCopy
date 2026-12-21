using System.Security.Cryptography;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed class TransferPipelineTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyPipelineTests", Guid.NewGuid().ToString("N"));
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
    public async Task FullFolderTreeCopy_PreservesEmptyFoldersAndHandlesDuplicateAndExistingConflictsWithoutOverwrite()
    {
        _server.AddFolder("src-root", "Photos", "root");
        _server.AddFolder("src-empty", "EmptyAlbum", "src-root");
        _server.AddFolder("src-sub", "2026", "src-root");
        _server.AddFile("src-file-1", "img.bin", CreateBytes(1024, 1), "src-sub");
        _server.AddFile("src-file-0", "empty.bin", [], "src-root"); // 0-byte boundary test
        _server.AddGoogleDoc("src-doc", "Notes", "src-root");

        // Destination parent already contains a folder named "Photos" (conflict test!)
        _server.AddFolder("dest-parent", "TargetRoot", "root");
        var existingDestFolder = _server.AddFolder("existing-photos", "Photos", "dest-parent");

        var (sourceClient, destClient) = await CreateClientsAsync();
        var scanner = new DriveTreeScanner();
        var summary = await scanner.ScanAsync(sourceClient, "src-root");

        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var quotaManager = new TempQuotaManager(Path.Combine(_tempDir, "work"), 10_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, quotaManager);

        var result = await engine.ExecuteAsync(
            summary,
            "dest-parent",
            new TransferOptions
            {
                ConflictPolicy = DestinationConflictPolicy.CreateDistinctName,
                OversizePolicy = OversizeFilePolicy.Hold
            });

        Assert.False(result.IsFullyVerified); // OnHold Google Doc remains -> not fully verified
        Assert.Equal(5, result.Records.Count(r => r.State == TransferItemState.Verified)); // 3 folders + 2 files
        Assert.Single(result.Records, r => r.State == TransferItemState.OnHold && r.Item.Metadata.Id == "src-doc");

        // Existing destination folder was NOT overwritten or deleted
        Assert.NotNull(_server.GetStoredFile(existingDestFolder.Id));
        var createdRootDestId = result.FolderIdMap["src-root"];
        var createdRootFolder = _server.GetStoredFile(createdRootDestId);
        Assert.NotNull(createdRootFolder);
        Assert.StartsWith("Photos (DriveCopy_", createdRootFolder!.Name);

        // Empty folder was created under the copied root
        Assert.True(result.FolderIdMap.ContainsKey("src-empty"));
        Assert.Equal(0, quotaManager.GetSnapshot().UsedBytes); // Temp cleaned up after verification!
    }

    [Fact]
    public async Task OversizedFile_HoldPolicy_PlacesFileOnHoldWithReason()
    {
        _server.AddFolder("src-root", "BigFolder", "root");
        _server.AddFile("big-1", "huge.bin", CreateBytes(500_000, 7), "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var (sourceClient, destClient) = await CreateClientsAsync();
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var quotaManager = new TempQuotaManager(Path.Combine(_tempDir, "work-hold"), maxQuotaBytes: 300_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, quotaManager);

        var result = await engine.ExecuteAsync(summary, "dest-parent", new TransferOptions
        {
            OversizePolicy = OversizeFilePolicy.Hold
        });

        var bigRec = Assert.Single(result.Records, r => r.Item.Metadata.Id == "big-1");
        Assert.Equal(TransferItemState.OnHold, bigRec.State);
        Assert.Equal(CoreStrings.HoldReasonExceedsTempLimit, bigRec.HoldReason);
    }

    [Fact]
    public async Task OversizedFile_ChunkedStreamPolicy_NeverExceedsTempCapAndPassesSha256Verification()
    {
        var payload = CreateBytes(900 * 1024, 19); // 900 KiB > 400 KiB cap
        _server.AddFolder("src-root", "StreamRoot", "root");
        _server.AddFile("big-stream", "streamed.bin", payload, "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var (sourceClient, destClient) = await CreateClientsAsync();
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        const long strictCap = 400 * 1024; // 400 KiB (< 900 KiB, >= 256 KiB chunk)
        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var workDir = Path.Combine(_tempDir, "work-chunked");
        var quotaManager = new TempQuotaManager(workDir, maxQuotaBytes: strictCap, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, quotaManager);

        long maxObservedTempCommitted = 0;
        var progress = new Progress<TransferProgressSnapshot>(snap =>
        {
            if (snap.QuotaSnapshot.TotalCommittedBytes > maxObservedTempCommitted)
            {
                maxObservedTempCommitted = snap.QuotaSnapshot.TotalCommittedBytes;
            }
        });

        var result = await engine.ExecuteAsync(
            summary,
            "dest-parent",
            new TransferOptions { OversizePolicy = OversizeFilePolicy.ChunkedStream },
            progress);

        Assert.True(result.IsFullyVerified);
        Assert.True(maxObservedTempCommitted <= strictCap);
        Assert.Equal(0, quotaManager.GetSnapshot().TotalCommittedBytes);
        Assert.Empty(Directory.GetFiles(workDir)); // Chunks were never combined on disk and were deleted after completion

        var rec = Assert.Single(result.Records, r => r.Item.Metadata.Id == "big-stream");
        Assert.Equal(TransferItemState.Verified, rec.State);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), rec.LocalSha256);

        var uploaded = _server.GetStoredFile(rec.DestinationId!);
        Assert.NotNull(uploaded);
        Assert.Equal(payload, uploaded!.Content);
    }

    [Fact]
    public async Task CancelAndRetryFailed_ResumesFailedOrCancelledItemsWithoutReuploadingVerified()
    {
        _server.AddFolder("src-root", "Batch", "root");
        _server.AddFile("f1", "one.bin", CreateBytes(10_000, 1), "src-root");
        _server.AddFile("f2", "two.bin", CreateBytes(10_000, 2), "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        // Inject permanent error for the 2nd file upload initiation to simulate partial failure
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
            System.Net.HttpStatusCode.Forbidden,
            "insufficientPermissions",
            PathPrefix: "/upload/drive/v3/files"));

        var (sourceClient, destClient) = await CreateClientsAsync();
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var quotaManager = new TempQuotaManager(Path.Combine(_tempDir, "work-retry"), 5_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, quotaManager);

        var firstRun = await engine.ExecuteAsync(summary, "dest-parent");
        Assert.False(firstRun.IsFullyVerified);
        Assert.Equal(1, firstRun.Records.Count(r => r.State == TransferItemState.Failed));
        Assert.Equal(1, firstRun.Records.Count(r => r.Item.Kind == ItemTransferKind.BinaryFile && r.State == TransferItemState.Verified));

        var retryRun = await engine.RetryFailedAsync(firstRun, "dest-parent");
        Assert.True(retryRun.IsFullyVerified);
        Assert.Equal(0, retryRun.Records.Count(r => r.State == TransferItemState.Failed));

        // Ensure f1 wasn't duplicated on retry (only 1 dest-file copy, plus original source f1)
        var uploadedFiles = _server.GetAllStoredFiles()
            .Where(f => f.Name == "one.bin" && f.Id.StartsWith("dest-file-", StringComparison.Ordinal))
            .ToList();
        Assert.Single(uploadedFiles);
    }

    [Fact]
    public async Task PauseAndResume_CompletesTransferCleanlyAfterResuming()
    {
        _server.AddFolder("src-root", "PauseBatch", "root");
        _server.AddFile("p1", "p1.bin", CreateBytes(20_000, 3), "src-root");
        _server.AddFile("p2", "p2.bin", CreateBytes(20_000, 4), "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var (sourceClient, destClient) = await CreateClientsAsync();
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var quotaManager = new TempQuotaManager(Path.Combine(_tempDir, "work-pause"), 5_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, quotaManager);

        engine.Pause();
        Assert.True(engine.IsPaused);

        var runTask = engine.ExecuteAsync(summary, "dest-parent");
        await Task.Delay(80);
        Assert.False(runTask.IsCompleted);

        engine.Resume();
        Assert.False(engine.IsPaused);

        var result = await runTask;
        Assert.True(result.IsFullyVerified);
    }

    [Fact]
    public async Task CsvLogExporter_NeutralizesFormulaInjectionAndWritesBomUtf8()
    {
        var csvPath = Path.Combine(_tempDir, "audit.csv");
        var rows = new[]
        {
            new TransferLogRow(
                DateTimeOffset.UtcNow,
                "root/=CMD()",
                "id-1",
                "+SUM(A1:A2).txt",
                "dest-1",
                "-evil.csv",
                123,
                "Sha256",
                "abcd",
                "Verified",
                0,
                "@HYPERLINK(\"http://evil\")")
        };

        await CsvLogExporter.ExportAsync(csvPath, rows);
        var text = await File.ReadAllTextAsync(csvPath);

        Assert.Contains("'+SUM(A1:A2).txt", text);
        Assert.Contains("'-evil.csv", text);
        Assert.Contains("'@HYPERLINK", text);
        Assert.Equal("'=1+1", CsvLogExporter.EscapeCsvCell("=1+1"));
        Assert.Equal("\"\tcmd\"", CsvLogExporter.EscapeCsvCell("\tcmd") is var escaped && escaped.StartsWith("'") ? "\"\tcmd\"" : escaped); // verify tab prefix
        Assert.StartsWith("'", CsvLogExporter.EscapeCsvCell("\tcmd"));
    }

    private async Task<(GoogleDriveApiClient Source, GoogleDriveApiClient Destination)> CreateClientsAsync()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

        _server.NextAuthUserEmail = "src@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);

        _server.NextAuthUserEmail = "dst@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var retryHandler = new TransientHttpRetryHandler(
            new HttpClientHandler { AllowAutoRedirect = false },
            new RetryPolicyOptions { MaxRetries = 3 },
            delayAsync: (_, _) => Task.CompletedTask);
        var http = new HttpClient(retryHandler);

        return (
            new GoogleDriveApiClient(AccountRole.Source, oauth, http, _server.DriveEndpoints, cfg),
            new GoogleDriveApiClient(AccountRole.Destination, oauth, http, _server.DriveEndpoints, cfg));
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
}
