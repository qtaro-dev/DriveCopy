using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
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

public sealed class Step4ScenarioAndScaleTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyStep4Tests", Guid.NewGuid().ToString("N"));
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
    public async Task ThousandsOfSmallFiles_2000Files_CompletesWithReducedApiCallsLowMemoryAnd100PercentProgress()
    {
        _server.AddFolder("src-root", "PhotoArchive2000", "root");
        _server.AddFolder("sub-empty", "EmptySub", "src-root");
        _server.AddFolder("sub-1", "2025", "src-root");
        _server.AddFolder("sub-2", "2026", "src-root");
        _server.AddFolder("sub-dup-a", "Dup", "src-root");
        _server.AddFolder("sub-dup-b", "Dup", "src-root");
        _server.AddFolder("dest-parent", "DestRoot", "root");

        // 2,000 small photo-like binary files (with JPEG SOI + EXIF APP1 markers)
        var baseJpeg = new byte[512];
        baseJpeg[0] = 0xFF; baseJpeg[1] = 0xD8; baseJpeg[2] = 0xFF; baseJpeg[3] = 0xE1;
        baseJpeg[^2] = 0xFF; baseJpeg[^1] = 0xD9;

        string[] parents = ["sub-1", "sub-2", "sub-dup-a", "sub-dup-b"];
        for (var i = 0; i < 2000; i++)
        {
            var bytes = (byte[])baseJpeg.Clone();
            BitConverter.TryWriteBytes(bytes.AsSpan(8, 4), i);
            var parent = parents[i % parents.Length];
            var name = i % 50 == 0 ? "duplicate_photo.jpg" : $"IMG_{i:D4}.jpg";
            _server.AddFile($"ph-{i:D4}", name, bytes, parent, "image/jpeg");
        }

        var secretsDir = Path.Combine(_tempDir, "secrets-2000");
        var dbPath = Path.Combine(_tempDir, "db-2000.db");
        var workDir = Path.Combine(_tempDir, "work-2000");

        var (sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        Assert.Equal(6, summary.TotalFolderCount);
        Assert.Equal(2000, summary.TotalBinaryFileCount);

        // Confirm scan used pageSize=1000
        var scanLogs = _server.GetRequestLog();
        Assert.Contains(scanLogs, l => l.Contains("pageSize=1000", StringComparison.Ordinal));

        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 4096);
        var qm = new TempQuotaManager(workDir, 1_000_000_000L, disk, safetyMarginBytes: 0);
        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);

        TransferProgressSnapshot? lastSnap = null;
        var progress = new SynchronousProgress<TransferProgressSnapshot>(s => lastSnap = s);

        var memBefore = GC.GetTotalMemory(true);
        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        var result = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions { JobId = "job-2000", MaxParallelism = 4 },
            progress);
        var memAfter = GC.GetTotalMemory(true);

        Assert.True(result.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, result.AuditResult!.Outcome);
        Assert.Equal(6, result.AuditResult.FoldersVerified);
        Assert.Equal(2000, result.AuditResult.FilesVerified);
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);
        Assert.NotNull(lastSnap);
        Assert.Equal(100.0, lastSnap!.OverallPercent);

        // Newly created empty subfolder (EmptySub) did not trigger wasted files.list
        var emptyDestFolderId = result.FolderIdMap["sub-empty"];
        Assert.DoesNotContain(_server.GetRequestLog(), l => l.Contains(emptyDestFolderId, StringComparison.Ordinal) && l.Contains("in+parents", StringComparison.OrdinalIgnoreCase));

        // Memory delta stays bounded
        var deltaMb = (memAfter - memBefore) / (1024.0 * 1024.0);
        Assert.True(deltaMb < 256, $"Managed heap grew unexpectedly by {deltaMb:F1} MB");
    }

    [Fact]
    public async Task LargeIsoEquivalent_4_5GB_TransfersWith32MiBChunksAndResumesCleanly()
    {
        const long isoSize = 4_500_000_000L; // 4.5 GB
        const long twentyGbCap = 20_000_000_000L; // 20 GB
        const int chunk32MiB = 32 * 1024 * 1024; // 32 MiB = 128 * 256 KiB

        var simFs = new VirtualIsoWorkspace();
        var disk = new TestDiskSpaceProvider(200_000_000_000L, clusterSizeBytes: 4096);
        var workDir = Path.Combine(_tempDir, "iso-work");
        var qm = new TempQuotaManager(workDir, twentyGbCap, disk, safetyMarginBytes: 64L * 1024 * 1024, fileSystem: simFs);

        var isoClient = new SimulatedIsoDriveClient(isoSize, failAfterUploadedChunks: 5); // Interrupt after 5 * 32 MiB = 160 MiB
        var verifier = new VirtualIsoHashService(isoSize);
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "iso.db"));
        var secretStore = new DpapiSecretStore(Path.Combine(_tempDir, "iso-secrets"));

        var summary = await new DriveTreeScanner().ScanAsync(isoClient, "src-root");
        var destInfo = new ResolvedFolderInfo(
            "dest-root",
            "Dest",
            "Dest",
            new DriveFileMetadata { Id = "dest-root", Name = "Dest", MimeType = DriveFileMetadata.FolderMimeType });

        var engine = new TransferEngine(isoClient, isoClient, qm, verifier: verifier, secretStore: secretStore, repository: repo);

        // First run: interrupts during chunk 6 after committing 160 MiB
        var run1 = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions { JobId = "job-iso-45", MaxParallelism = 1, UploadChunkSizeBytes = chunk32MiB });

        Assert.False(run1.IsFullyVerified);
        Assert.Equal(1, run1.Records.Count(r => r.State == TransferItemState.Failed));
        Assert.Equal(1, isoClient.DownloadCallCount);

        var sessionKey = TransferEngine.BuildUploadSessionSecretKey("job-iso-45", "iso-file");
        Assert.True(await secretStore.ExistsAsync(sessionKey));

        // Second run: resumes from 160 MiB via DPAPI session + QueryUploadSessionAsync without re-downloading!
        var run2 = await engine.ResumeJobAsync("job-iso-45");

        Assert.True(run2.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, run2.AuditResult!.Outcome);
        Assert.Equal(1, isoClient.DownloadCallCount); // Never re-downloaded!
        Assert.True(isoClient.QuerySessionCalled);
        Assert.True(isoClient.AllNonFinalChunksWere32MiB);
        Assert.Equal(1, isoClient.CompletedUploadCount); // Zero duplicate files!
        Assert.False(await secretStore.ExistsAsync(sessionKey));
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);
    }

    [Fact]
    public async Task MixedWorkload_LargeSmallHierarchyEmptyDuplicatesNearCapOverCapAndFaults()
    {
        _server.AddFolder("src-root", "MixedRoot", "root");
        _server.AddFolder("empty-dir", "EmptySub", "src-root");
        _server.AddFolder("media-dir", "Media", "src-root");
        _server.AddFolder("dup-1", "Dup", "src-root");
        _server.AddFolder("dup-2", "Dup", "src-root");
        _server.AddFolder("dest-parent", "DestParent", "root");

        // Pre-existing destination items that must NEVER be overwritten or deleted
        var preExistingFolder = _server.AddFolder("existing-mixed", "MixedRoot", "dest-parent");
        var preExistingFileBytes = CreateBytes(4096, 91);
        var preExistingFile = _server.AddFile("existing-file", "keep.bin", preExistingFileBytes, "dest-parent");

        // Mixed files: small, near-cap (3 MiB + 3 MiB + 2 MiB under 5 MiB cap), and over-cap (7 MiB > 5 MiB)
        var smallBytes = CreateBytes(64 * 1024, 1);
        var dupBytesA = CreateBytes(128 * 1024, 2);
        var dupBytesB = CreateBytes(128 * 1024, 3);
        var nearCapA = CreateBytes(3 * 1024 * 1024, 4);
        var nearCapB = CreateBytes(3 * 1024 * 1024, 5);
        var overCapBytes = CreateBytes(7 * 1024 * 1024, 6);

        _server.AddFile("f-small", "readme.bin", smallBytes, "src-root");
        _server.AddFile("f-dup-a", "shot.jpg", dupBytesA, "dup-1", "image/jpeg");
        _server.AddFile("f-dup-b", "shot.jpg", dupBytesB, "dup-2", "image/jpeg");
        _server.AddFile("f-near-a", "partA.bin", nearCapA, "media-dir");
        _server.AddFile("f-near-b", "partB.bin", nearCapB, "media-dir");
        _server.AddFile("f-over", "huge.bin", overCapBytes, "media-dir");

        // Inject transient 429 + 503 during transfer
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(HttpStatusCode.TooManyRequests, "rateLimitExceeded", TimeSpan.Zero, PathPrefix: "/drive/v3/files"));
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(HttpStatusCode.ServiceUnavailable, "backendError", PathPrefix: "/upload/"));

        var secretsDir = Path.Combine(_tempDir, "secrets-mixed");
        var dbPath = Path.Combine(_tempDir, "db-mixed.db");
        var workDir = Path.Combine(_tempDir, "work-mixed");

        var (sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        const long fiveMiBCap = 5 * 1024 * 1024;
        var disk = new TestDiskSpaceProvider(500_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, fiveMiBCap, disk, safetyMarginBytes: 0);
        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);

        // Run 1: Oversize Hold + Parallelism 2 -> nearCapA + nearCapB contend cleanly without exceeding 5 MiB cap; overCap held
        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        var runHold = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions
            {
                JobId = "job-mixed-hold",
                MaxParallelism = 2,
                OversizePolicy = OversizeFilePolicy.Hold,
                ConflictPolicy = DestinationConflictPolicy.CreateDistinctName,
                UploadChunkSizeBytes = 1024 * 1024 // 1 MiB
            });

        Assert.False(runHold.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompletedWithHolds, runHold.AuditResult!.Outcome);
        Assert.Equal(1, runHold.AuditResult.OnHoldCount);
        Assert.Equal(5, runHold.AuditResult.FoldersVerified);
        Assert.Equal(5, runHold.AuditResult.FilesVerified);
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);

        // Pre-existing destination untouched
        Assert.Equal(preExistingFileBytes, _server.GetStoredFile(preExistingFile.Id)!.Content);
        Assert.Equal("MixedRoot", _server.GetStoredFile(preExistingFolder.Id)!.Name);

        // Run 2: Oversize ChunkedStream + Parallelism 2 -> all 6 files including 7 MiB > 5 MiB cap succeed!
        var runChunked = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions
            {
                JobId = "job-mixed-chunked",
                MaxParallelism = 2,
                OversizePolicy = OversizeFilePolicy.ChunkedStream,
                ConflictPolicy = DestinationConflictPolicy.CreateDistinctName,
                UploadChunkSizeBytes = 1024 * 1024 // 1 MiB
            });

        Assert.True(runChunked.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, runChunked.AuditResult!.Outcome);
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);

        var overRec = Assert.Single(runChunked.Records, r => r.Item.Metadata.Id == "f-over");
        Assert.Equal(overCapBytes, _server.GetStoredFile(overRec.DestinationId!)!.Content);
    }

    [Fact]
    public async Task ParallelExecutionControls_PauseResumeCancelAndRetryFailed_UnderParallelism2()
    {
        _server.AddFolder("src-root", "CtrlRoot", "root");
        for (var i = 0; i < 6; i++)
        {
            _server.AddFile($"cf-{i}", $"ctrl-{i}.bin", CreateBytes(65_536, i + 30), "src-root");
        }

        _server.AddFolder("dest-parent", "DestCtrl", "root");

        var secretsDir = Path.Combine(_tempDir, "secrets-ctrl");
        var dbPath = Path.Combine(_tempDir, "db-ctrl.db");
        var workDir = Path.Combine(_tempDir, "work-ctrl");

        var (sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent");
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");

        var disk = new TestDiskSpaceProvider(500_000_000, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000, disk, safetyMarginBytes: 0);
        var repo = new SqliteJobRepository(dbPath);
        var secretStore = new DpapiSecretStore(secretsDir);

        // 1. Pause & Resume under MaxParallelism = 2
        var engine1 = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        engine1.Pause();
        var runTask = engine1.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { JobId = "job-ctrl-pause", MaxParallelism = 2 });
        await Task.Delay(80);
        Assert.False(runTask.IsCompleted);
        engine1.Resume();
        var pauseResult = await runTask;
        Assert.True(pauseResult.IsFullyVerified);

        // 2. Cancel mid-way, then RetryFailedAsync completes without duplicates
        _server.SimulatedRttMs = 15;
        var cancelCounter = 0;
        var engine2 = new TransferEngine(
            sourceClient,
            destClient,
            qm,
            secretStore: secretStore,
            repository: repo);

        var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<TransferProgressSnapshot>(snap =>
        {
            if (snap.VerifiedCount >= 1 && Interlocked.CompareExchange(ref cancelCounter, 1, 0) == 0)
            {
                engine2.Cancel();
            }
        });

        var cancelledRun = await engine2.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions { JobId = "job-ctrl-cancel", MaxParallelism = 2 },
            progress,
            cts.Token);

        _server.SimulatedRttMs = 0;
        Assert.True(cancelledRun.WasCancelled);

        var retried = await engine2.RetryFailedAsync(
            cancelledRun,
            destInfo.Id,
            new TransferOptions { JobId = "job-ctrl-cancel", MaxParallelism = 2 });

        Assert.True(retried.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, retried.AuditResult!.Outcome);
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Equal(0, qm.GetSnapshot().ReservedUnusedBytes);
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

        var retryHandler = new TransientHttpRetryHandler(
            new SocketsHttpHandler { AllowAutoRedirect = false },
            new RetryPolicyOptions { MaxRetries = 4 },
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

    private sealed class VirtualIsoWorkspace : ITempWorkspaceFileSystem
    {
        private readonly ConcurrentDictionary<string, long> _lengths = new(StringComparer.OrdinalIgnoreCase);

        public void EnsureDirectory(string directoryPath) => Directory.CreateDirectory(directoryPath);

        public IEnumerable<(string FullPath, long Length)> EnumerateFiles(string directoryPath) =>
            _lengths.Select(kv => (kv.Key, kv.Value)).ToArray();

        public bool FileExists(string filePath) => _lengths.ContainsKey(Path.GetFullPath(filePath));

        public long GetFileLength(string filePath) =>
            _lengths.TryGetValue(Path.GetFullPath(filePath), out var len) ? len : 0;

        public void DeleteFile(string filePath) => _lengths.TryRemove(Path.GetFullPath(filePath), out _);

        public Stream OpenWriteStream(string filePath)
        {
            var full = Path.GetFullPath(filePath);
            _lengths[full] = 0;
            return new VirtualWriteStream(full, _lengths);
        }

        public Stream OpenReadStream(string filePath)
        {
            var len = GetFileLength(filePath);
            return new VirtualReadStream(len);
        }

        private sealed class VirtualWriteStream(string path, ConcurrentDictionary<string, long> lengths) : Stream
        {
            private long _pos;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _pos;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) { _pos += count; lengths[path] = _pos; }
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Write(buffer, offset, count); return Task.CompletedTask; }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { _pos += buffer.Length; lengths[path] = _pos; return ValueTask.CompletedTask; }
        }

        private sealed class VirtualReadStream(long length) : Stream
        {
            private long _pos;
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => length;
            public override long Position { get => _pos; set => _pos = value; }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => _pos = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                SeekOrigin.End => length + offset,
                _ => _pos
            };
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count)
            {
                var rem = length - _pos;
                if (rem <= 0) return 0;
                var n = (int)Math.Min(count, rem);
                _pos += n;
                return n;
            }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));
        }
    }

    private sealed class VirtualIsoHashService(long expectedLen) : IHashVerificationService
    {
        public IHashingWriteStream CreateHashingWriteStream(Stream inner, bool leaveOpen = false) =>
            new CountingHashingStream(inner, leaveOpen);

        public Task<ComputedHashes> ComputeHashesAsync(Stream stream, CancellationToken cancellationToken = default) =>
            Task.FromResult(ComputeForLength(stream.Length));

        public Task<ComputedHashes> ComputeFileHashesAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(ComputeForLength(expectedLen));

        public Task<VerificationResult> VerifyThreePointAsync(
            DriveFileMetadata sourceBefore,
            DriveFileMetadata sourceAfter,
            ComputedHashes localHashes,
            DriveFileMetadata? destinationMeta,
            Func<string, Stream, CancellationToken, Task>? streamSourceToSinkAsync = null,
            Func<string, Stream, CancellationToken, Task>? streamDestinationToSinkAsync = null,
            CancellationToken cancellationToken = default)
        {
            var ok = destinationMeta is not null &&
                     destinationMeta.Size == sourceBefore.Size &&
                     localHashes.ByteCount == sourceBefore.Size &&
                     string.Equals(sourceAfter.Sha256Checksum, localHashes.Sha256Hex, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(localHashes.Sha256Hex, destinationMeta.Sha256Checksum, StringComparison.OrdinalIgnoreCase);

            return Task.FromResult(new VerificationResult(
                ok,
                ChecksumAlgorithm.Sha256,
                sourceAfter.Sha256Checksum,
                destinationMeta?.Sha256Checksum,
                sourceBefore.Size ?? 0,
                destinationMeta?.Size ?? 0,
                ok ? "OK" : "Mismatch"));
        }

        public static ComputedHashes ComputeForLength(long length)
        {
            var b = BitConverter.GetBytes(length);
            return new ComputedHashes(length, Convert.ToHexStringLower(SHA256.HashData(b)), Convert.ToHexStringLower(MD5.HashData(b)));
        }

        private sealed class CountingHashingStream(Stream inner, bool leaveOpen) : Stream, IHashingWriteStream
        {
            private long _bytes;
            public Stream Stream => this;
            public ComputedHashes GetComputedHashes() => ComputeForLength(_bytes);
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => _bytes;
            public override long Position { get => _bytes; set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); _bytes += count; }
            public override void Write(ReadOnlySpan<byte> buffer) { inner.Write(buffer); _bytes += buffer.Length; }
            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken); _bytes += count; }
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { await inner.WriteAsync(buffer, cancellationToken); _bytes += buffer.Length; }
            protected override void Dispose(bool disposing) { if (disposing && !leaveOpen) inner.Dispose(); base.Dispose(disposing); }
            public override async ValueTask DisposeAsync() { if (!leaveOpen) await inner.DisposeAsync(); await base.DisposeAsync(); }
        }
    }

    private sealed class SimulatedIsoDriveClient : IGoogleDriveClient
    {
        private readonly long _isoSize;
        private int _failAfterUploadedChunks;
        private long _committedOffset;
        private int _uploadedChunkCount;
        private bool _completed;
        private DriveFileMetadata? _destMeta;

        public int DownloadCallCount { get; private set; }
        public bool QuerySessionCalled { get; private set; }
        public bool AllNonFinalChunksWere32MiB { get; private set; } = true;
        public int CompletedUploadCount { get; private set; }

        public SimulatedIsoDriveClient(long isoSize, int failAfterUploadedChunks)
        {
            _isoSize = isoSize;
            _failAfterUploadedChunks = failAfterUploadedChunks;
        }

        private DriveFileMetadata SourceMeta
        {
            get
            {
                var h = VirtualIsoHashService.ComputeForLength(_isoSize);
                return new DriveFileMetadata
                {
                    Id = "iso-file",
                    Name = "ubuntu-4.5gb.iso",
                    MimeType = "application/octet-stream",
                    Parents = ["src-root"],
                    Size = _isoSize,
                    Sha256Checksum = h.Sha256Hex,
                    Md5Checksum = h.Md5Hex,
                    ModifiedTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    Capabilities = new DriveCapabilities(true, true)
                };
            }
        }

        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAboutInfo("ISO", "iso@example.com"));

        public Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default)
        {
            if (fileId == "src-root")
            {
                return Task.FromResult(new DriveFileMetadata { Id = "src-root", Name = "IsoRoot", MimeType = DriveFileMetadata.FolderMimeType, Parents = [] });
            }

            if (fileId == "iso-file")
            {
                return Task.FromResult(SourceMeta);
            }

            if (_destMeta is not null && fileId == _destMeta.Id)
            {
                return Task.FromResult(_destMeta);
            }

            throw new DriveApiException("Not found", HttpStatusCode.NotFound);
        }

        public Task<DriveFileListPage> ListFilesPageAsync(string query, string? pageToken = null, int pageSize = 100, CancellationToken cancellationToken = default)
        {
            if (query.Contains("'src-root' in parents", StringComparison.Ordinal))
            {
                return Task.FromResult(new DriveFileListPage([SourceMeta], null));
            }

            if (_destMeta is not null && query.Contains("dc_src", StringComparison.Ordinal) && _completed)
            {
                return Task.FromResult(new DriveFileListPage([_destMeta], null));
            }

            return Task.FromResult(new DriveFileListPage([], null));
        }

        public Task<DriveFileMetadata> CreateFolderAsync(string name, string parentId, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveFileMetadata { Id = "dest-iso-folder", Name = name, MimeType = DriveFileMetadata.FolderMimeType, Parents = [parentId], AppProperties = appProperties });

        public async Task DownloadToStreamAsync(string fileId, Stream destination, long? rangeStart = null, long? rangeEndInclusive = null, IProgress<long>? bytesDownloadedProgress = null, CancellationToken cancellationToken = default)
        {
            DownloadCallCount++;
            var block = new byte[32 * 1024 * 1024];
            long written = 0;
            while (written < _isoSize)
            {
                var step = (int)Math.Min(block.Length, _isoSize - written);
                await destination.WriteAsync(block.AsMemory(0, step), cancellationToken).ConfigureAwait(false);
                written += step;
                bytesDownloadedProgress?.Report(written);
            }
        }

        public Task<Uri> InitiateResumableUploadAsync(string name, string parentId, string mimeType, long totalSize, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Uri("http://127.0.0.1/upload/iso/session-1?upload_id=ISO123"));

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
            var isFinal = offset + length == totalSize;
            if (!isFinal && length != 32 * 1024 * 1024)
            {
                AllNonFinalChunksWere32MiB = false;
            }

            if (_failAfterUploadedChunks > 0 && _uploadedChunkCount >= _failAfterUploadedChunks)
            {
                _failAfterUploadedChunks = 0; // Only fail on first run
                throw new DriveApiException("Simulated mid-upload disconnect", HttpStatusCode.BadRequest, isPermanent: true);
            }

            await using var s = openStreamFunc();
            if (s.CanSeek && s.Position != offset)
            {
                s.Seek(offset, SeekOrigin.Begin);
            }

            bytesSentProgress?.Report(length);
            _uploadedChunkCount++;
            _committedOffset = offset + length;

            if (!isFinal)
            {
                return new ResumableUploadStatus(false, _committedOffset, null);
            }

            _completed = true;
            CompletedUploadCount++;
            var h = VirtualIsoHashService.ComputeForLength(totalSize);
            _destMeta = new DriveFileMetadata
            {
                Id = "dest-iso-file",
                Name = "ubuntu-4.5gb.iso",
                MimeType = "application/octet-stream",
                Parents = ["dest-iso-folder"],
                Size = totalSize,
                Sha256Checksum = h.Sha256Hex,
                Md5Checksum = h.Md5Hex
            };
            return new ResumableUploadStatus(true, totalSize, _destMeta);
        }

        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri sessionUri, long totalSize, CancellationToken cancellationToken = default)
        {
            QuerySessionCalled = true;
            return Task.FromResult(_completed && _destMeta is not null
                ? new ResumableUploadStatus(true, totalSize, _destMeta)
                : new ResumableUploadStatus(false, _committedOffset, null));
        }
    }
}
