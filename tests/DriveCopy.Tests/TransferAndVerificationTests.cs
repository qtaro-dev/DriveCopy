using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Security;
using DriveCopy.Core.Verification;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed class TransferAndVerificationTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyTransferTests", Guid.NewGuid().ToString("N"));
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
    public void GoogleDriveClient_StrictlyOmitsDeleteOverwritePermissionAndServerCopyOperations()
    {
        var methodNames = typeof(IGoogleDriveClient)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.Name)
            .ToArray();

        Assert.DoesNotContain(methodNames, n => n.Contains("Delete", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(methodNames, n => n.Contains("Overwrite", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(methodNames, n => n.Contains("Update", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(methodNames, n => n.Contains("Patch", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(methodNames, n => n.Contains("Permission", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(methodNames, n => n.Contains("Copy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RoundTripBinaryTransfer_600KiB_MultipleChunks_PassesThreePointSha256Verification()
    {
        var payload = CreateDeterministicBinaryPayload(600 * 1024); // 614,400 bytes -> 256KiB + 256KiB + 88KiB
        _server.AddFile("src-file-1", "archive.bin", payload);

        var (sourceClient, destClient) = await CreateAuthenticatedClientsAsync();
        var verifier = new HashVerificationService();

        var sourceBefore = await sourceClient.GetFileMetadataAsync("src-file-1");
        var tempFilePath = Path.Combine(_tempDir, "src-file-1.tmp");

        await using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await sourceClient.DownloadToStreamAsync("src-file-1", fs);
        }

        var localHashes = await verifier.ComputeFileHashesAsync(tempFilePath);
        var uploadedMeta = await UploadFileInAlignedChunksAsync(destClient, tempFilePath, "archive.bin", "root", "application/octet-stream");
        var destMeta = await destClient.GetFileMetadataAsync(uploadedMeta.Id);
        var sourceAfter = await sourceClient.GetFileMetadataAsync("src-file-1");

        var verification = await verifier.VerifyThreePointAsync(
            sourceBefore,
            sourceAfter,
            localHashes,
            destMeta);

        Assert.True(verification.IsVerified);
        Assert.Equal(ChecksumAlgorithm.Sha256, verification.AlgorithmUsed);
        Assert.Equal(payload.LongLength, verification.ExpectedSize);
        Assert.Equal(payload.LongLength, verification.ActualSize);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), verification.ActualChecksum);
    }

    [Fact]
    public async Task RoundTripBinaryTransfer_WhenSha256Omitted_FallsBackToMd5AndRecordsMethod()
    {
        var payload = CreateDeterministicBinaryPayload(300 * 1024); // 256KiB + 44KiB
        _server.AddFile("src-file-md5", "legacy.bin", payload, omitSha256: true, omitMd5: false);

        var (sourceClient, destClient) = await CreateAuthenticatedClientsAsync();
        var verifier = new HashVerificationService();

        var sourceBefore = await sourceClient.GetFileMetadataAsync("src-file-md5");
        var tempFilePath = Path.Combine(_tempDir, "src-file-md5.tmp");
        await using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await sourceClient.DownloadToStreamAsync("src-file-md5", fs);
        }

        var localHashes = await verifier.ComputeFileHashesAsync(tempFilePath);
        var uploadedMeta = await UploadFileInAlignedChunksAsync(destClient, tempFilePath, "legacy.bin", "root", "application/octet-stream");
        var sourceAfter = await sourceClient.GetFileMetadataAsync("src-file-md5");

        var verification = await verifier.VerifyThreePointAsync(sourceBefore, sourceAfter, localHashes, uploadedMeta);

        Assert.True(verification.IsVerified);
        Assert.Equal(ChecksumAlgorithm.Md5, verification.AlgorithmUsed);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(payload)), localHashes.Md5Hex);
    }

    [Fact]
    public async Task RoundTripBinaryTransfer_WhenDriveOmitsAllChecksums_StreamsDirectlyToSha256WithoutTempFiles()
    {
        var payload = CreateDeterministicBinaryPayload(270 * 1024);
        _server.AddFile("src-no-hash", "nohash.bin", payload, omitSha256: true, omitMd5: true);
        _server.OmitDestinationChecksums = true;

        var (sourceClient, destClient) = await CreateAuthenticatedClientsAsync();
        var verifier = new HashVerificationService();

        var sourceBefore = await sourceClient.GetFileMetadataAsync("src-no-hash");
        var tempFilePath = Path.Combine(_tempDir, "src-no-hash.tmp");
        await using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await sourceClient.DownloadToStreamAsync("src-no-hash", fs);
        }

        var localHashes = await verifier.ComputeFileHashesAsync(tempFilePath);
        var uploadedMeta = await UploadFileInAlignedChunksAsync(destClient, tempFilePath, "nohash.bin", "root", "application/octet-stream");
        var sourceAfter = await sourceClient.GetFileMetadataAsync("src-no-hash");

        var filesBeforeVerify = Directory.GetFiles(_tempDir);
        var verification = await verifier.VerifyThreePointAsync(
            sourceBefore,
            sourceAfter,
            localHashes,
            uploadedMeta,
            streamSourceToSinkAsync: (id, sink, ct) => sourceClient.DownloadToStreamAsync(id, sink, cancellationToken: ct),
            streamDestinationToSinkAsync: (id, sink, ct) => destClient.DownloadToStreamAsync(id, sink, cancellationToken: ct));
        var filesAfterVerify = Directory.GetFiles(_tempDir);

        Assert.True(verification.IsVerified);
        Assert.Equal(ChecksumAlgorithm.StreamSha256, verification.AlgorithmUsed);
        Assert.Equal(filesBeforeVerify, filesAfterVerify); // No extra temp file created on disk!
    }

    [Fact]
    public async Task Verification_WhenDestinationHashCorrupted_FailsAndNeverMarksVerified()
    {
        var payload = CreateDeterministicBinaryPayload(260 * 1024);
        _server.AddFile("src-corrupt-test", "corrupt.bin", payload);
        _server.CorruptUploadedDestinationContent = true;

        var (sourceClient, destClient) = await CreateAuthenticatedClientsAsync();
        var verifier = new HashVerificationService();

        var sourceBefore = await sourceClient.GetFileMetadataAsync("src-corrupt-test");
        var tempFilePath = Path.Combine(_tempDir, "corrupt.tmp");
        await using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await sourceClient.DownloadToStreamAsync("src-corrupt-test", fs);
        }

        var localHashes = await verifier.ComputeFileHashesAsync(tempFilePath);
        var uploadedMeta = await UploadFileInAlignedChunksAsync(destClient, tempFilePath, "corrupt.bin", "root", "application/octet-stream");
        var sourceAfter = await sourceClient.GetFileMetadataAsync("src-corrupt-test");

        var verification = await verifier.VerifyThreePointAsync(sourceBefore, sourceAfter, localHashes, uploadedMeta);

        Assert.False(verification.IsVerified);
        Assert.False(verification.SourceModified);
    }

    [Fact]
    public async Task Verification_WhenSourceModifiedMidTransfer_FailsAndFlagsSourceModified()
    {
        var payload = CreateDeterministicBinaryPayload(128 * 1024);
        _server.AddFile("src-mutated", "mutated.bin", payload);

        var (sourceClient, destClient) = await CreateAuthenticatedClientsAsync();
        var verifier = new HashVerificationService();

        var sourceBefore = await sourceClient.GetFileMetadataAsync("src-mutated");
        var tempFilePath = Path.Combine(_tempDir, "mutated.tmp");
        await using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await sourceClient.DownloadToStreamAsync("src-mutated", fs);
        }

        var localHashes = await verifier.ComputeFileHashesAsync(tempFilePath);
        var uploadedMeta = await UploadFileInAlignedChunksAsync(destClient, tempFilePath, "mutated.bin", "root", "application/octet-stream");

        // Simulate source modification before post-transfer verification
        var mutatedPayload = CreateDeterministicBinaryPayload(128 * 1024, seed: 99);
        _server.SimulateSourceModification("src-mutated", mutatedPayload, sourceBefore.ModifiedTime!.Value.AddMinutes(5));
        var sourceAfter = await sourceClient.GetFileMetadataAsync("src-mutated");

        var verification = await verifier.VerifyThreePointAsync(sourceBefore, sourceAfter, localHashes, uploadedMeta);

        Assert.False(verification.IsVerified);
        Assert.True(verification.SourceModified);
    }

    [Fact]
    public async Task UploadChunkAsync_WhenNonFinalChunkNotMultipleOf256KiB_ThrowsArgumentException()
    {
        var (_, destClient) = await CreateAuthenticatedClientsAsync();
        var totalSize = 300_000L;
        var sessionUri = await destClient.InitiateResumableUploadAsync("bad-chunk.bin", "root", "application/octet-stream", totalSize);

        var badChunk = new byte[100_000]; // Not a multiple of 262,144 and not final
        await Assert.ThrowsAsync<ArgumentException>(() =>
            destClient.UploadChunkAsync(sessionUri, badChunk, offset: 0, totalSize));
    }

    [Fact]
    public async Task QueryUploadSessionAsync_ReturnsCommittedOffsetAndAllowsResumingRemainingChunks()
    {
        var payload = CreateDeterministicBinaryPayload(600 * 1024);
        var (_, destClient) = await CreateAuthenticatedClientsAsync();

        var sessionUri = await destClient.InitiateResumableUploadAsync("resumed.bin", "root", "application/octet-stream", payload.LongLength);
        const int chunkSize = GoogleDriveApiClient.RequiredChunkAlignmentBytes;

        // Upload only first 256 KiB chunk
        var firstStatus = await destClient.UploadChunkAsync(sessionUri, payload.AsMemory(0, chunkSize), 0, payload.LongLength);
        Assert.False(firstStatus.IsCompleted);
        Assert.Equal(chunkSize, firstStatus.BytesCommitted);

        // Query committed offset as if recovering from crash
        var queryStatus = await destClient.QueryUploadSessionAsync(sessionUri, payload.LongLength);
        Assert.False(queryStatus.IsCompleted);
        Assert.Equal(chunkSize, queryStatus.BytesCommitted);

        // Resume from queried offset
        long offset = queryStatus.BytesCommitted;
        ResumableUploadStatus finalStatus = queryStatus;
        while (offset < payload.LongLength)
        {
            var len = (int)Math.Min(chunkSize, payload.LongLength - offset);
            finalStatus = await destClient.UploadChunkAsync(sessionUri, payload.AsMemory((int)offset, len), offset, payload.LongLength);
            offset += len;
        }

        Assert.True(finalStatus.IsCompleted);
        Assert.NotNull(finalStatus.CompletedFile);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), finalStatus.CompletedFile!.Sha256Checksum);
    }

    private async Task<(GoogleDriveApiClient Source, GoogleDriveApiClient Destination)> CreateAuthenticatedClientsAsync()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var browser = new LoopbackLauncher();
        var oauth = new GoogleOAuthService(store, new HttpClient(), browser, _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

        _server.NextAuthUserEmail = "source@example.com";
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);

        _server.NextAuthUserEmail = "dest@example.com";
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var retryHandler = new TransientHttpRetryHandler(
            new HttpClientHandler { AllowAutoRedirect = false },
            new RetryPolicyOptions { MaxRetries = 3 },
            delayAsync: (_, _) => Task.CompletedTask);
        var httpClient = new HttpClient(retryHandler);

        var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, httpClient, _server.DriveEndpoints, cfg);
        var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, httpClient, _server.DriveEndpoints, cfg);
        return (sourceClient, destClient);
    }

    private static async Task<DriveFileMetadata> UploadFileInAlignedChunksAsync(
        IGoogleDriveClient destClient,
        string localFilePath,
        string name,
        string parentId,
        string mimeType)
    {
        var fileInfo = new FileInfo(localFilePath);
        var totalSize = fileInfo.Length;
        var sessionUri = await destClient.InitiateResumableUploadAsync(name, parentId, mimeType, totalSize);

        if (totalSize == 0)
        {
            var zeroStatus = await destClient.UploadChunkAsync(sessionUri, ReadOnlyMemory<byte>.Empty, 0, 0);
            return zeroStatus.CompletedFile!;
        }

        const int chunkSize = GoogleDriveApiClient.RequiredChunkAlignmentBytes; // 256 KiB
        var buffer = new byte[chunkSize];
        long offset = 0;

        await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        while (offset < totalSize)
        {
            var toRead = (int)Math.Min(chunkSize, totalSize - offset);
            var totalReadInChunk = 0;
            while (totalReadInChunk < toRead)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(totalReadInChunk, toRead - totalReadInChunk));
                if (n == 0)
                {
                    break;
                }

                totalReadInChunk += n;
            }

            var status = await destClient.UploadChunkAsync(sessionUri, buffer.AsMemory(0, totalReadInChunk), offset, totalSize);
            offset += totalReadInChunk;

            if (status.IsCompleted)
            {
                return status.CompletedFile!;
            }
        }

        throw new InvalidOperationException("Upload finished loop without completion metadata.");
    }

    private static byte[] CreateDeterministicBinaryPayload(int length, int seed = 42)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private sealed class LoopbackLauncher : IBrowserLauncher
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
