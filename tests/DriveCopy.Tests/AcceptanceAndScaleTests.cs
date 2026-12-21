using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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

public sealed class AcceptanceAndScaleTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyAcceptanceTests", Guid.NewGuid().ToString("N"));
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
    public async Task ScaleSimulation_800GbWorkloadUnder20GbCap_NeverExceeds20GbAndAuditsCleanly()
    {
        const long twentyGbCap = 20_000_000_000L; // 20 GB (1 GB = 10^9 bytes)
        const int fileCount = 50;
        const long fileSize = 16_000_000_000L; // 50 * 16 GB = 800,000,000,000 bytes (800 GB)

        var simFs = new SimulatedLargeFileWorkspace();
        var disk = new TestDiskSpaceProvider(availableFreeBytes: 250_000_000_000L, clusterSizeBytes: 4096);
        var qm = new TempQuotaManager(
            Path.Combine(_tempDir, "sim-800gb-work"),
            twentyGbCap,
            disk,
            safetyMarginBytes: 64L * 1024 * 1024,
            fileSystem: simFs);

        simFs.OnWriteLengthUpdated = () =>
        {
            var snap = qm.GetSnapshot();
            Assert.True(snap.TotalCommittedBytes <= twentyGbCap, $"Quota exceeded: {snap.TotalCommittedBytes} > {twentyGbCap}");
            simFs.UpdatePeakCommitted(snap.TotalCommittedBytes);
        };

        var sourceClient = new SimulatedScaleDriveClient(fileCount, fileSize);
        var destClient = new SimulatedScaleDriveClient(0, 0);
        var verifier = new DeterministicScaleHashService();
        var repo = new SqliteJobRepository(Path.Combine(_tempDir, "scale-800gb.db"));
        var secretStore = new DpapiSecretStore(Path.Combine(_tempDir, "scale-secrets"));

        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");
        Assert.Equal(fileCount, summary.TotalBinaryFileCount);
        Assert.Equal(800_000_000_000L, summary.TotalBinaryBytes);

        var destInfo = new ResolvedFolderInfo(
            "dest-root",
            "Dest",
            "MyDrive / Dest",
            new DriveFileMetadata { Id = "dest-root", Name = "Dest", MimeType = DriveFileMetadata.FolderMimeType });

        var engine = new TransferEngine(
            sourceClient,
            destClient,
            qm,
            verifier: verifier,
            secretStore: secretStore,
            repository: repo);

        var result = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions
            {
                JobId = "job-800gb-sim",
                MaxParallelism = 1,
                UploadChunkSizeBytes = 64 * 1024 * 1024 // 64 MiB (multiple of 256 KiB)
            });

        Assert.True(result.IsFullyVerified);
        Assert.NotNull(result.AuditResult);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, result.AuditResult!.Outcome);
        Assert.Equal(800_000_000_000L, result.AuditResult.ExpectedBinaryBytes);
        Assert.Equal(800_000_000_000L, result.AuditResult.VerifiedBinaryBytes);
        Assert.True(simFs.PeakCommittedBytes <= twentyGbCap);
        Assert.Equal(16_000_000_000L, simFs.PeakCommittedBytes); // 1 file at a time, never exceeded 20 GB
        Assert.Equal(0, qm.GetSnapshot().TotalCommittedBytes);
    }

    [Fact]
    public async Task ScaleSimulation_25GbOversizedFileUnder20GbCap_HoldAndChunkedStreamBothRespect20GbCap()
    {
        const long twentyGbCap = 20_000_000_000L;
        const long oversizedBytes = 25_000_000_000L; // 25 GB > 20 GB cap

        var simFs = new SimulatedLargeFileWorkspace();
        var disk = new TestDiskSpaceProvider(availableFreeBytes: 250_000_000_000L, clusterSizeBytes: 4096);
        var qm = new TempQuotaManager(
            Path.Combine(_tempDir, "sim-25gb-work"),
            twentyGbCap,
            disk,
            safetyMarginBytes: 64L * 1024 * 1024,
            fileSystem: simFs);

        var sourceClient = new SimulatedScaleDriveClient(1, oversizedBytes);
        var destClient = new SimulatedScaleDriveClient(0, 0);
        var verifier = new DeterministicScaleHashService();
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root");
        var destInfo = new ResolvedFolderInfo(
            "dest-root",
            "Dest",
            "Dest",
            new DriveFileMetadata { Id = "dest-root", Name = "Dest", MimeType = DriveFileMetadata.FolderMimeType });

        // 1. Default Hold policy puts 25 GB file on hold without exceeding cap
        var holdEngine = new TransferEngine(sourceClient, destClient, qm, verifier: verifier);
        var holdResult = await holdEngine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions
        {
            OversizePolicy = OversizeFilePolicy.Hold
        });

        Assert.False(holdResult.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompletedWithHolds, holdResult.AuditResult!.Outcome);
        Assert.Equal(1, holdResult.AuditResult.OnHoldCount);
        Assert.Equal(0, simFs.PeakCommittedBytes);

        // 2. ChunkedStream policy transfers oversized file (> cap) in 2 MiB non-combined chunks -> peak committed <= 2 MiB < cap
        const long smallCap = 5_000_000L; // 5 MB
        const long oversizeFileBytes = 10_000_000L; // 10 MB > 5 MB cap
        var simFsChunked = new SimulatedLargeFileWorkspace();
        var qmChunked = new TempQuotaManager(
            Path.Combine(_tempDir, "sim-chunked-work"),
            smallCap,
            disk,
            safetyMarginBytes: 0,
            fileSystem: simFsChunked);
        simFsChunked.OnWriteLengthUpdated = () =>
        {
            var snap = qmChunked.GetSnapshot();
            Assert.True(snap.TotalCommittedBytes <= smallCap);
            simFsChunked.UpdatePeakCommitted(snap.TotalCommittedBytes);
        };

        var srcChunked = new SimulatedScaleDriveClient(1, oversizeFileBytes, useRealZeroContentHash: true);
        var dstChunked = new SimulatedScaleDriveClient(0, 0, useRealZeroContentHash: true);
        var chunkedSummary = await new DriveTreeScanner().ScanAsync(srcChunked, "src-root");
        var chunkedEngine = new TransferEngine(srcChunked, dstChunked, qmChunked, verifier: new HashVerificationService());

        var chunkedResult = await chunkedEngine.ExecuteAndPersistAsync(chunkedSummary, destInfo, new TransferOptions
        {
            OversizePolicy = OversizeFilePolicy.ChunkedStream,
            UploadChunkSizeBytes = 2 * 1024 * 1024 // 2 MiB chunks
        });

        Assert.True(chunkedResult.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, chunkedResult.AuditResult!.Outcome);
        Assert.True(simFsChunked.PeakCommittedBytes <= 2 * 1024 * 1024);
        Assert.True(simFsChunked.PeakCommittedBytes < smallCap);
        Assert.Equal(0, qmChunked.GetSnapshot().TotalCommittedBytes);
    }

    [Fact]
    public void JobCompletionAuditor_NeverReportsFullSuccess_WhenHoldOrFailedOrCancelledItemsExist()
    {
        var folder = new ScannedItem(
            new DriveFileMetadata { Id = "f0", Name = "Root", MimeType = DriveFileMetadata.FolderMimeType },
            string.Empty, "Root", string.Empty, 0, ItemTransferKind.Folder);

        var binFile = new ScannedItem(
            new DriveFileMetadata { Id = "b1", Name = "a.bin", MimeType = "application/octet-stream", Size = 100 },
            "f0", "Root/a.bin", "Root", 1, ItemTransferKind.BinaryFile);

        var docHold = new ScannedItem(
            new DriveFileMetadata { Id = "d1", Name = "Doc", MimeType = "application/vnd.google-apps.document" },
            "f0", "Root/Doc", "Root", 1, ItemTransferKind.OnHoldGoogleWorkspaceFormat, CoreStrings.HoldReasonGoogleNativeFormat);

        var folderMap = new Dictionary<string, string> { ["f0"] = "dest-f0" };

        // Case 1: With hold item
        var withHold = JobCompletionAuditor.Audit(
            [
                new TransferItemRecord { Item = folder, State = TransferItemState.Verified, DestinationId = "dest-f0" },
                new TransferItemRecord { Item = binFile, State = TransferItemState.Verified, DestinationId = "dest-b1" },
                new TransferItemRecord { Item = docHold, State = TransferItemState.OnHold, HoldReason = docHold.HoldReason }
            ],
            folderMap);
        Assert.Equal(JobCompletionOutcome.CompletedWithHolds, withHold.Outcome);
        Assert.DoesNotContain("完全成功:", withHold.SummaryMessage);

        // Case 2: With failed item
        var withFail = JobCompletionAuditor.Audit(
            [
                new TransferItemRecord { Item = folder, State = TransferItemState.Verified, DestinationId = "dest-f0" },
                new TransferItemRecord { Item = binFile, State = TransferItemState.Failed, ErrorMessage = "err" }
            ],
            folderMap);
        Assert.Equal(JobCompletionOutcome.CompletedWithFailures, withFail.Outcome);
        Assert.DoesNotContain("完全成功:", withFail.SummaryMessage);

        // Case 3: All verified & consistent hierarchy
        var allGood = JobCompletionAuditor.Audit(
            [
                new TransferItemRecord { Item = folder, State = TransferItemState.Verified, DestinationId = "dest-f0" },
                new TransferItemRecord { Item = binFile, State = TransferItemState.Verified, DestinationId = "dest-b1" }
            ],
            folderMap);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, allGood.Outcome);
        Assert.True(allGood.HierarchyConsistent);
    }

    [Fact]
    public async Task RestartAuthPersistence_DpapiRestoresBothAccounts_AndNoPlaintextSecretsOnDisk()
    {
        var secretsDir = Path.Combine(_tempDir, "restart-secrets");
        var dbPath = Path.Combine(_tempDir, "restart.db");
        var cfg = new OAuthClientConfig("12345-client.apps.googleusercontent.com", "GOCSPX-top-secret-client-value");

        var store1 = new DpapiSecretStore(secretsDir);
        var oauth1 = new GoogleOAuthService(store1, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        await oauth1.SaveClientConfigAsync(cfg);

        _server.NextAuthUserEmail = "restart-src@example.com";
        _server.NextAuthDisplayName = "Restart Src";
        var srcTok = await oauth1.AuthenticateAsync(AccountRole.Source, cfg);

        _server.NextAuthUserEmail = "restart-dst@example.com";
        _server.NextAuthDisplayName = "Restart Dst";
        var dstTok = await oauth1.AuthenticateAsync(AccountRole.Destination, cfg);

        var repo1 = new SqliteJobRepository(dbPath);
        await repo1.InitializeAsync();

        // Simulate restart with fresh instances
        var store2 = new DpapiSecretStore(secretsDir);
        var oauth2 = new GoogleOAuthService(store2, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var restoredCfg = await oauth2.LoadClientConfigAsync();
        Assert.Equal(cfg, restoredCfg);

        var srcClient = new GoogleDriveApiClient(AccountRole.Source, oauth2, endpoints: _server.DriveEndpoints, clientConfig: restoredCfg);
        var dstClient = new GoogleDriveApiClient(AccountRole.Destination, oauth2, endpoints: _server.DriveEndpoints, clientConfig: restoredCfg);

        Assert.Equal("restart-src@example.com", (await srcClient.GetAboutAsync()).EmailAddress);
        Assert.Equal("restart-dst@example.com", (await dstClient.GetAboutAsync()).EmailAddress);

        // Scan every file in secretsDir and db directory for plaintext secrets
        foreach (var file in Directory.GetFiles(secretsDir).Append(dbPath))
        {
            var raw = Encoding.UTF8.GetString(await ReadAllBytesSharedAsync(file));
            Assert.DoesNotContain(cfg.ClientSecret, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(srcTok.AccessToken, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(srcTok.RefreshToken!, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(dstTok.AccessToken, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(dstTok.RefreshToken!, raw, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SafetyGuarantees_SourceAndPreExistingDestinationFilesUntouchedAndNeverDeleted()
    {
        var srcBytes = CreateBytes(8192, 12);
        var existingDstBytes = CreateBytes(4096, 88);

        _server.AddFolder("src-root", "SafeCopy", "root");
        _server.AddFile("src-1", "data.bin", srcBytes, "src-root");
        _server.AddFolder("dest-parent", "TargetParent", "root");
        _server.AddFolder("existing-folder", "SafeCopy", "dest-parent");
        _server.AddFile("existing-file", "important.bin", existingDstBytes, "dest-parent");

        var secretsDir = Path.Combine(_tempDir, "safety-secrets");
        var store = new DpapiSecretStore(secretsDir);
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var srcClient = new GoogleDriveApiClient(AccountRole.Source, oauth, endpoints: _server.DriveEndpoints, clientConfig: cfg);
        var dstClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, endpoints: _server.DriveEndpoints, clientConfig: cfg);

        var summary = await new DriveTreeScanner().ScanAsync(srcClient, "src-root");
        var qm = new TempQuotaManager(Path.Combine(_tempDir, "safety-work"), 10_000_000, new TestDiskSpaceProvider(100_000_000, 1), 0);
        var engine = new TransferEngine(srcClient, dstClient, qm);

        var result = await engine.ExecuteAsync(summary, "dest-parent");
        Assert.True(result.IsFullyVerified);

        // Source and pre-existing destination objects are completely intact
        Assert.Equal(srcBytes, _server.GetStoredFile("src-1")!.Content);
        Assert.Equal("SafeCopy", _server.GetStoredFile("existing-folder")!.Name);
        Assert.Equal(existingDstBytes, _server.GetStoredFile("existing-file")!.Content);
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
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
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

    private sealed class SimulatedLargeFileWorkspace : ITempWorkspaceFileSystem
    {
        private readonly ConcurrentDictionary<string, long> _virtualLengths = new(StringComparer.OrdinalIgnoreCase);
        private long _peakCommittedBytes;

        public Action? OnWriteLengthUpdated { get; set; }
        public long PeakCommittedBytes => Interlocked.Read(ref _peakCommittedBytes);

        public void UpdatePeakCommitted(long current)
        {
            long prev;
            do
            {
                prev = Interlocked.Read(ref _peakCommittedBytes);
                if (current <= prev)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref _peakCommittedBytes, current, prev) != prev);
        }

        public void EnsureDirectory(string directoryPath) => Directory.CreateDirectory(directoryPath);

        public IEnumerable<(string FullPath, long Length)> EnumerateFiles(string directoryPath) =>
            _virtualLengths.Select(kv => (kv.Key, kv.Value)).ToArray();

        public bool FileExists(string filePath) => _virtualLengths.ContainsKey(Path.GetFullPath(filePath));

        public long GetFileLength(string filePath) =>
            _virtualLengths.TryGetValue(Path.GetFullPath(filePath), out var len) ? len : 0;

        public void DeleteFile(string filePath) => _virtualLengths.TryRemove(Path.GetFullPath(filePath), out _);

        public Stream OpenWriteStream(string filePath)
        {
            var full = Path.GetFullPath(filePath);
            _virtualLengths[full] = 0;
            return new VirtualWriteStream(full, this);
        }

        public Stream OpenReadStream(string filePath)
        {
            var full = Path.GetFullPath(filePath);
            var len = _virtualLengths.TryGetValue(full, out var l) ? l : 0;
            return new VirtualReadStream(len);
        }

        private void AddWrittenBytes(string fullPath, int count)
        {
            _virtualLengths.AddOrUpdate(fullPath, count, (_, old) => old + count);
            OnWriteLengthUpdated?.Invoke();
        }

        private sealed class VirtualWriteStream(string path, SimulatedLargeFileWorkspace owner) : Stream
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

            public override void Write(byte[] buffer, int offset, int count)
            {
                _pos += count;
                owner.AddWrittenBytes(path, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _pos += buffer.Length;
                owner.AddWrittenBytes(path, buffer.Length);
                return ValueTask.CompletedTask;
            }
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
            public override long Seek(long offset, SeekOrigin origin)
            {
                _pos = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _pos + offset,
                    SeekOrigin.End => length + offset,
                    _ => _pos
                };
                return _pos;
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                var remaining = length - _pos;
                if (remaining <= 0)
                {
                    return 0;
                }

                var toRead = (int)Math.Min(count, remaining);
                _pos += toRead;
                return toRead;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromResult(Read(buffer.Span));

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(Read(buffer, offset, count));
        }
    }

    private sealed class DeterministicScaleHashService : IHashVerificationService
    {
        public IHashingWriteStream CreateHashingWriteStream(Stream inner, bool leaveOpen = false) =>
            new ScaleCountingHashingWriteStream(inner, leaveOpen);

        public Task<ComputedHashes> ComputeHashesAsync(Stream stream, CancellationToken cancellationToken = default)
        {
            var len = stream.Length;
            return Task.FromResult(ComputeForLength(len));
        }

        public Task<ComputedHashes> ComputeFileHashesAsync(string filePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<VerificationResult> VerifyThreePointAsync(
            DriveFileMetadata sourceBefore,
            DriveFileMetadata sourceAfter,
            ComputedHashes localHashes,
            DriveFileMetadata? destinationMeta,
            Func<string, Stream, CancellationToken, Task>? streamSourceToSinkAsync = null,
            Func<string, Stream, CancellationToken, Task>? streamDestinationToSinkAsync = null,
            CancellationToken cancellationToken = default)
        {
            if (destinationMeta is null || destinationMeta.Size != sourceBefore.Size || localHashes.ByteCount != sourceBefore.Size)
            {
                return Task.FromResult(new VerificationResult(false, ChecksumAlgorithm.Sha256, sourceBefore.Sha256Checksum, destinationMeta?.Sha256Checksum, sourceBefore.Size ?? 0, localHashes.ByteCount, "Mismatch"));
            }

            var match = string.Equals(sourceAfter.Sha256Checksum, localHashes.Sha256Hex, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(localHashes.Sha256Hex, destinationMeta.Sha256Checksum, StringComparison.OrdinalIgnoreCase);

            return Task.FromResult(new VerificationResult(
                match,
                ChecksumAlgorithm.Sha256,
                sourceAfter.Sha256Checksum,
                destinationMeta.Sha256Checksum,
                sourceBefore.Size!.Value,
                destinationMeta.Size!.Value,
                match ? CoreStrings.VerificationPassed : "Hash mismatch"));
        }

        public static ComputedHashes ComputeForLength(long length, bool useRealZeroContentHash = false)
        {
            if (useRealZeroContentHash)
            {
                var zeros = new byte[length];
                return new ComputedHashes(
                    length,
                    Convert.ToHexStringLower(SHA256.HashData(zeros)),
                    Convert.ToHexStringLower(MD5.HashData(zeros)));
            }

            var bytes = BitConverter.GetBytes(length);
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var md5 = Convert.ToHexStringLower(MD5.HashData(bytes));
            return new ComputedHashes(length, sha, md5);
        }

        private sealed class ScaleCountingHashingWriteStream(Stream inner, bool leaveOpen) : Stream, IHashingWriteStream
        {
            private long _bytesWritten;

            public Stream Stream => this;

            public ComputedHashes GetComputedHashes() => ComputeForLength(_bytesWritten);

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => _bytesWritten;
            public override long Position { get => _bytesWritten; set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                inner.Write(buffer, offset, count);
                _bytesWritten += count;
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                inner.Write(buffer);
                _bytesWritten += buffer.Length;
            }

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
                _bytesWritten += count;
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                _bytesWritten += buffer.Length;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !leaveOpen)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }

            public override async ValueTask DisposeAsync()
            {
                if (!leaveOpen)
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                }

                await base.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class SimulatedScaleDriveClient : IGoogleDriveClient
    {
        private static readonly byte[] s_sharedZeroBlock = new byte[64 * 1024 * 1024];
        private readonly Dictionary<string, DriveFileMetadata> _items = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _sessionSizes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Name, string ParentId)> _sessionMeta = new(StringComparer.Ordinal);
        private readonly bool _useRealZeroContentHash;
        private int _counter;

        public SimulatedScaleDriveClient(int fileCount, long fileSize, bool useRealZeroContentHash = false)
        {
            _useRealZeroContentHash = useRealZeroContentHash;
            _items["src-root"] = new DriveFileMetadata
            {
                Id = "src-root",
                Name = "Scale800GB",
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = []
            };

            for (var i = 0; i < fileCount; i++)
            {
                var hashes = DeterministicScaleHashService.ComputeForLength(fileSize, useRealZeroContentHash);
                var id = $"scale-file-{i:D3}";
                _items[id] = new DriveFileMetadata
                {
                    Id = id,
                    Name = $"dataset-{i:D3}.bin",
                    MimeType = "application/octet-stream",
                    Parents = ["src-root"],
                    Size = fileSize,
                    Sha256Checksum = hashes.Sha256Hex,
                    Md5Checksum = hashes.Md5Hex,
                    ModifiedTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    Capabilities = new DriveCapabilities(true, true)
                };
            }
        }

        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAboutInfo("Scale User", "scale@example.com"));

        public Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items[fileId]);

        public Task<DriveFileListPage> ListFilesPageAsync(string query, string? pageToken = null, int pageSize = 100, CancellationToken cancellationToken = default)
        {
            if (query.Contains("'src-root' in parents", StringComparison.Ordinal))
            {
                var files = _items.Values.Where(f => f.Parents.Contains("src-root")).ToList();
                return Task.FromResult(new DriveFileListPage(files, null));
            }

            return Task.FromResult(new DriveFileListPage([], null));
        }

        public Task<DriveFileMetadata> CreateFolderAsync(string name, string parentId, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default)
        {
            var id = $"sim-dest-folder-{Interlocked.Increment(ref _counter)}";
            var meta = new DriveFileMetadata
            {
                Id = id,
                Name = name,
                MimeType = DriveFileMetadata.FolderMimeType,
                Parents = [parentId],
                AppProperties = appProperties
            };
            _items[id] = meta;
            return Task.FromResult(meta);
        }

        public async Task DownloadToStreamAsync(string fileId, Stream destination, long? rangeStart = null, long? rangeEndInclusive = null, IProgress<long>? bytesDownloadedProgress = null, CancellationToken cancellationToken = default)
        {
            var file = _items[fileId];
            var start = rangeStart ?? 0;
            var end = rangeEndInclusive ?? (file.Size!.Value - 1);
            var total = end - start + 1;

            long written = 0;
            while (written < total)
            {
                var step = (int)Math.Min(s_sharedZeroBlock.Length, total - written);
                await destination.WriteAsync(s_sharedZeroBlock.AsMemory(0, step), cancellationToken).ConfigureAwait(false);
                written += step;
            }
        }

        public Task<Uri> InitiateResumableUploadAsync(string name, string parentId, string mimeType, long totalSize, IReadOnlyDictionary<string, string>? appProperties = null, CancellationToken cancellationToken = default)
        {
            var sessionId = Guid.NewGuid().ToString("N");
            _sessionSizes[sessionId] = totalSize;
            _sessionMeta[sessionId] = (name, parentId);
            return Task.FromResult(new Uri($"http://127.0.0.1/upload/sim/{sessionId}"));
        }

        public Task<ResumableUploadStatus> UploadChunkAsync(Uri sessionUri, ReadOnlyMemory<byte> chunkData, long offset, long totalSize, CancellationToken cancellationToken = default)
        {
            var sessionId = sessionUri.Segments.Last();
            if (offset + chunkData.Length < totalSize)
            {
                return Task.FromResult(new ResumableUploadStatus(false, offset + chunkData.Length, null));
            }

            var (name, parentId) = _sessionMeta[sessionId];
            var hashes = DeterministicScaleHashService.ComputeForLength(totalSize, _useRealZeroContentHash);
            var destId = $"sim-dest-file-{Interlocked.Increment(ref _counter)}";
            var meta = new DriveFileMetadata
            {
                Id = destId,
                Name = name,
                MimeType = "application/octet-stream",
                Parents = [parentId],
                Size = totalSize,
                Sha256Checksum = hashes.Sha256Hex,
                Md5Checksum = hashes.Md5Hex
            };
            _items[destId] = meta;
            return Task.FromResult(new ResumableUploadStatus(true, totalSize, meta));
        }

        public async Task<ResumableUploadStatus> UploadChunkStreamAsync(
            Uri sessionUri,
            Func<Stream> openStreamFunc,
            long offset,
            int length,
            long totalSize,
            IProgress<long>? bytesSentProgress = null,
            CancellationToken cancellationToken = default)
        {
            await using var stream = openStreamFunc();
            if (stream.CanSeek && stream.Position != offset)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            bytesSentProgress?.Report(length);
            var sessionId = sessionUri.Segments.Last();
            if (offset + length < totalSize)
            {
                return new ResumableUploadStatus(false, offset + length, null);
            }

            var (name, parentId) = _sessionMeta[sessionId];
            var hashes = DeterministicScaleHashService.ComputeForLength(totalSize, _useRealZeroContentHash);
            var destId = $"sim-dest-file-{Interlocked.Increment(ref _counter)}";
            var meta = new DriveFileMetadata
            {
                Id = destId,
                Name = name,
                MimeType = "application/octet-stream",
                Parents = [parentId],
                Size = totalSize,
                Sha256Checksum = hashes.Sha256Hex,
                Md5Checksum = hashes.Md5Hex
            };
            _items[destId] = meta;
            return new ResumableUploadStatus(true, totalSize, meta);
        }

        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri sessionUri, long totalSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResumableUploadStatus(false, 0, null));
    }
}
