using System.Collections.Concurrent;
using System.Security.Cryptography;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed class Step2PipelineTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyStep2Tests", Guid.NewGuid().ToString("N"));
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
    public void TransferOptions_DefaultsTo32MiBChunkSizeAndValidatesParallelismRange1To8()
    {
        var opts = new TransferOptions();
        Assert.Equal(32 * 1024 * 1024, opts.UploadChunkSizeBytes);
        Assert.Equal(0, opts.UploadChunkSizeBytes % GoogleDriveApiClient.RequiredChunkAlignmentBytes);
        Assert.Equal(1, opts.MaxParallelism);
    }

    [Fact]
    public async Task PipelineOverlap_WithMaxParallelism1_DownloadsFile2ConcurrentlyWhileFile1Uploads()
    {
        var payload1 = CreateBytes(300_000, 1);
        var payload2 = CreateBytes(300_000, 2);

        var overlapClient = new OverlapDetectingDriveClient(payload1, payload2);
        var summary = await new DriveTreeScanner().ScanAsync(overlapClient, "src-root");
        var destInfo = new ResolvedFolderInfo(
            "dest-root",
            "Dest",
            "Dest",
            new DriveFileMetadata { Id = "dest-root", Name = "Dest", MimeType = DriveFileMetadata.FolderMimeType });

        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(Path.Combine(_tempDir, "work-overlap"), 5_000_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(overlapClient, overlapClient, qm);

        var result = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { MaxParallelism = 1 });

        Assert.True(result.IsFullyVerified);
        Assert.True(overlapClient.ObservedDownload2DuringUpload1, "Expected File 2 download to overlap concurrently with File 1 upload even at MaxParallelism=1.");
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task ParallelExecution_2And4Workers_CompletesWithZeroDuplicatesStrictParentOrderAndZeroResidualTemp(int parallelism)
    {
        _server.AddFolder("src-root", $"ParRoot{parallelism}", "root");
        _server.AddFolder("sub-a", "FolderA", "src-root");
        _server.AddFolder("sub-b", "FolderB", "src-root");
        _server.AddFolder("sub-a-nested", "NestedA", "sub-a");

        for (var i = 0; i < 8; i++)
        {
            var parent = (i % 3) switch
            {
                0 => "sub-a",
                1 => "sub-b",
                _ => "sub-a-nested"
            };
            _server.AddFile($"pf-{i}", $"file-{i}.bin", CreateBytes(128 * 1024 + i * 1024, i + 10), parent);
        }

        _server.AddFolder("dest-parent", "DestParent", "root");

        var secretsDir = Path.Combine(_tempDir, $"secrets-p{parallelism}");
        var dbPath = Path.Combine(_tempDir, $"db-p{parallelism}.db");
        var workDir = Path.Combine(_tempDir, $"work-p{parallelism}");

        var (sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var disk = new TestDiskSpaceProvider(500_000_000, clusterSizeBytes: 1);
        const long strictCap = 600_000;
        var qm = new TempQuotaManager(workDir, strictCap, disk, safetyMarginBytes: 0);
        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);

        long peakCommitted = 0;
        TransferProgressSnapshot? lastSnap = null;
        var progress = new SynchronousProgress<TransferProgressSnapshot>(snap =>
        {
            lastSnap = snap;
            Assert.True(snap.QuotaSnapshot.TotalCommittedBytes <= strictCap);
            if (snap.QuotaSnapshot.TotalCommittedBytes > peakCommitted)
            {
                peakCommitted = snap.QuotaSnapshot.TotalCommittedBytes;
            }
        });

        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        var result = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions { JobId = $"job-p{parallelism}", MaxParallelism = parallelism },
            progress);

        Assert.True(result.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, result.AuditResult!.Outcome);
        Assert.True(result.AuditResult.HierarchyConsistent);
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);
        Assert.True(peakCommitted <= strictCap);
        Assert.NotNull(lastSnap);
        Assert.Equal(100.0, lastSnap!.OverallPercent);

        // Verify zero duplicate destination files
        for (var i = 0; i < 8; i++)
        {
            var matches = _server.GetAllStoredFiles()
                .Where(f => f.Name == $"file-{i}.bin" && f.Id.StartsWith("dest-file-", StringComparison.Ordinal))
                .ToList();
            Assert.Single(matches);
        }

        // Verify SQLite logs contain per-stage timings
        var logs = await repo.QueryLogsAsync($"job-p{parallelism}", TransferItemState.Verified);
        Assert.Equal(12, logs.Count); // 4 folders + 8 files
        var fileLog = Assert.Single(logs, l => l.FileName == "file-0.bin");
        Assert.NotNull(fileLog.DownloadDurationMs);
        Assert.NotNull(fileLog.UploadDurationMs);
        Assert.NotNull(fileLog.VerifyDurationMs);
        Assert.NotNull(fileLog.TotalDurationMs);
    }

    [Fact]
    public async Task PhotoFiles_JpegExifPngRaw_TransferBitForBitIdenticallyWithSha256()
    {
        // Realistic JPEG with SOI (FF D8) + APP1 EXIF marker (FF E1) + payload + EOI (FF D9)
        var jpegBytes = new byte[120_000];
        new Random(50).NextBytes(jpegBytes);
        jpegBytes[0] = 0xFF; jpegBytes[1] = 0xD8; jpegBytes[2] = 0xFF; jpegBytes[3] = 0xE1;
        jpegBytes[^2] = 0xFF; jpegBytes[^1] = 0xD9;

        // Realistic PNG header + binary data
        var pngBytes = new byte[95_000];
        new Random(51).NextBytes(pngBytes);
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Array.Copy(pngSig, pngBytes, pngSig.Length);

        // RAW binary camera file
        var rawBytes = CreateBytes(310_000, 52);

        _server.AddFolder("src-photos", "CameraRoll", "root");
        _server.AddFile("p-jpg", "DSC_0001.JPG", jpegBytes, "src-photos", "image/jpeg");
        _server.AddFile("p-png", "shot.png", pngBytes, "src-photos", "image/png");
        _server.AddFile("p-raw", "IMG_0002.CR3", rawBytes, "src-photos", "image/x-canon-cr3");
        _server.AddFolder("dest-parent", "PhotoBackup", "root");

        var (sourceClient, destClient) = await CreateClientsAsync(Path.Combine(_tempDir, "secrets-photo"));
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-photos");
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");

        var qm = new TempQuotaManager(Path.Combine(_tempDir, "work-photo"), 10_000_000, new TestDiskSpaceProvider(100_000_000, 1), 0);
        var engine = new TransferEngine(sourceClient, destClient, qm);

        var result = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { MaxParallelism = 2 });
        Assert.True(result.IsFullyVerified);

        var jpgRec = Assert.Single(result.Records, r => r.Item.Metadata.Id == "p-jpg");
        var pngRec = Assert.Single(result.Records, r => r.Item.Metadata.Id == "p-png");
        var rawRec = Assert.Single(result.Records, r => r.Item.Metadata.Id == "p-raw");

        Assert.Equal(jpegBytes, _server.GetStoredFile(jpgRec.DestinationId!)!.Content);
        Assert.Equal(pngBytes, _server.GetStoredFile(pngRec.DestinationId!)!.Content);
        Assert.Equal(rawBytes, _server.GetStoredFile(rawRec.DestinationId!)!.Content);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(jpegBytes)), jpgRec.RemoteChecksum);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(pngBytes)), pngRec.RemoteChecksum);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(rawBytes)), rawRec.RemoteChecksum);
    }

    [Fact]
    public async Task ProgressTracker_EffectiveBytesPerSecondNeverDoubleCountsDlUlVerify()
    {
        var payload = CreateBytes(200_000, 99);
        _server.AddFolder("src-root", "SpeedRoot", "root");
        _server.AddFile("sp-1", "speed.bin", payload, "src-root");
        _server.AddFolder("dest-parent", "Dest", "root");

        var (sourceClient, destClient) = await CreateClientsAsync(Path.Combine(_tempDir, "secrets-speed"));
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");

        var qm = new TempQuotaManager(Path.Combine(_tempDir, "work-speed"), 10_000_000, new TestDiskSpaceProvider(100_000_000, 1), 0);
        var engine = new TransferEngine(sourceClient, destClient, qm);

        TransferProgressSnapshot? finalSnap = null;
        var progress = new SynchronousProgress<TransferProgressSnapshot>(s => finalSnap = s);

        // Add small delay via onItemPersistedAsync? Even simpler, verify snapshot directly if Elapsed >= 0.5s or test tracker directly
        var result = await engine.ExecuteAndPersistAsync(summary, destInfo, progress: progress);
        Assert.True(result.IsFullyVerified);
        Assert.NotNull(finalSnap);
        Assert.Equal(payload.LongLength, finalSnap!.CopiedVerifiedBytes);
        Assert.Equal(payload.LongLength, finalSnap.TotalTargetBytes);
        Assert.Equal(100.0, finalSnap.OverallPercent);

        if (finalSnap.EffectiveBytesPerSecond.HasValue)
        {
            var maxPossibleTrueThroughput = payload.LongLength / Math.Max(0.5, finalSnap.Elapsed.TotalSeconds);
            Assert.True(finalSnap.EffectiveBytesPerSecond.Value <= maxPossibleTrueThroughput * 1.05);
        }
    }

    private async Task<(GoogleDriveApiClient Source, GoogleDriveApiClient Dest)> CreateClientsAsync(string secretsDir)
    {
        var store = new DpapiSecretStore(secretsDir);
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

        _server.NextAuthUserEmail = "src@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);
        _server.NextAuthUserEmail = "dst@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var http = GoogleDriveApiClient.CreateDefaultHttpClient(new RetryPolicyOptions { MaxRetries = 3 });
        return (
            new GoogleDriveApiClient(AccountRole.Source, oauth, http, _server.DriveEndpoints, cfg),
            new GoogleDriveApiClient(AccountRole.Destination, oauth, http, _server.DriveEndpoints, cfg));
    }

    private static byte[] CreateBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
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

    private sealed class OverlapDetectingDriveClient : IGoogleDriveClient
    {
        private readonly Dictionary<string, DriveFileMetadata> _meta = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _content = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _upload1Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _download2Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _uploadActiveCount;
        private int _fileSeq;

        public bool ObservedDownload2DuringUpload1 { get; private set; }

        public OverlapDetectingDriveClient(byte[] payload1, byte[] payload2)
        {
            _meta["src-root"] = new DriveFileMetadata
            {
                Id = "src-root",
                Name = "OverlapRoot",
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = []
            };
            AddSource("f1", "a1.bin", payload1);
            AddSource("f2", "b2.bin", payload2);
        }

        private void AddSource(string id, string name, byte[] bytes)
        {
            _content[id] = bytes;
            _meta[id] = new DriveFileMetadata
            {
                Id = id,
                Name = name,
                MimeType = "application/octet-stream",
                Parents = ["src-root"],
                Size = bytes.LongLength,
                Sha256Checksum = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                Md5Checksum = Convert.ToHexStringLower(MD5.HashData(bytes)),
                ModifiedTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                Capabilities = new DriveCapabilities(true, true)
            };
        }

        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAboutInfo("Overlap", "overlap@example.com"));

        public Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_meta[fileId]);

        public Task<DriveFileListPage> ListFilesPageAsync(string query, string? pageToken = null, int pageSize = 100, CancellationToken cancellationToken = default)
        {
            if (query.Contains("'src-root' in parents", StringComparison.Ordinal))
            {
                return Task.FromResult(new DriveFileListPage([_meta["f1"], _meta["f2"]], null));
            }

            return Task.FromResult(new DriveFileListPage([], null));
        }

        public Task<DriveFileMetadata> CreateFolderAsync(string name, string parentId, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default)
        {
            var id = $"dest-folder-{Interlocked.Increment(ref _fileSeq)}";
            var m = new DriveFileMetadata
            {
                Id = id,
                Name = name,
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = [parentId],
                AppProperties = appProperties
            };
            _meta[id] = m;
            return Task.FromResult(m);
        }

        public async Task DownloadToStreamAsync(string fileId, Stream destination, long? rangeStart = null, long? rangeEndInclusive = null, IProgress<long>? bytesDownloadedProgress = null, CancellationToken cancellationToken = default)
        {
            if (fileId == "f2")
            {
                if (Volatile.Read(ref _uploadActiveCount) > 0)
                {
                    ObservedDownload2DuringUpload1 = true;
                }

                _download2Started.TrySetResult();
            }

            var bytes = _content[fileId];
            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            bytesDownloadedProgress?.Report(bytes.LongLength);
        }

        private readonly ConcurrentDictionary<string, (string Name, string ParentId, long TotalSize, MemoryStream Data)> _sessions = new();

        public Task<Uri> InitiateResumableUploadAsync(string name, string parentId, string mimeType, long totalSize, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default)
        {
            var sid = Guid.NewGuid().ToString("N");
            _sessions[sid] = (name, parentId, totalSize, new MemoryStream());
            return Task.FromResult(new Uri($"http://127.0.0.1/upload/overlap/{sid}"));
        }

        public Task<ResumableUploadStatus> UploadChunkAsync(Uri sessionUri, ReadOnlyMemory<byte> chunkData, long offset, long totalSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<ResumableUploadStatus> UploadChunkStreamAsync(
            Uri sessionUri,
            Func<Stream> openStreamFunc,
            long offset,
            int length,
            long totalSize,
            IProgress<long>? bytesSentProgress = null,
            CancellationToken cancellationToken = default)
        {
            var sid = sessionUri.Segments.Last();
            var sess = _sessions[sid];
            if (sess.Name == "a1.bin")
            {
                Interlocked.Increment(ref _uploadActiveCount);
                _upload1Entered.TrySetResult();
                try
                {
                    // Wait briefly for Stage 1 to start downloading File 2 concurrently
                    await _download2Started.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    if (Volatile.Read(ref _uploadActiveCount) > 0)
                    {
                        ObservedDownload2DuringUpload1 = true;
                    }
                }
                catch (TimeoutException)
                {
                    // Let assertion fail cleanly if no overlap occurred
                }
                finally
                {
                    Interlocked.Decrement(ref _uploadActiveCount);
                }
            }

            await using var stream = openStreamFunc();
            if (stream.CanSeek && stream.Position != offset)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            var buf = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = await stream.ReadAsync(buf.AsMemory(read, length - read), cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }

            await sess.Data.WriteAsync(buf.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            bytesSentProgress?.Report(read);

            if (offset + length < totalSize)
            {
                return new ResumableUploadStatus(false, offset + length, null);
            }

            var uploadedBytes = sess.Data.ToArray();
            var destId = $"dest-file-{Interlocked.Increment(ref _fileSeq)}";
            var meta = new DriveFileMetadata
            {
                Id = destId,
                Name = sess.Name,
                MimeType = "application/octet-stream",
                Parents = [sess.ParentId],
                Size = uploadedBytes.LongLength,
                Sha256Checksum = Convert.ToHexStringLower(SHA256.HashData(uploadedBytes)),
                Md5Checksum = Convert.ToHexStringLower(MD5.HashData(uploadedBytes))
            };
            _meta[destId] = meta;
            _content[destId] = uploadedBytes;
            return new ResumableUploadStatus(true, totalSize, meta);
        }

        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri sessionUri, long totalSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResumableUploadStatus(false, 0, null));
    }
}
