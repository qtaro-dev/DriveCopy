using System.Net;
using System.Security.Cryptography;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Security;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;
using DriveCopy.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DriveCopy.Tests;

public sealed class Step1OptimizationTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyStep1Tests", Guid.NewGuid().ToString("N"));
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
    public async Task HashingWriteStream_ComputesSha256AndMd5InSinglePass()
    {
        var payload = new byte[600_000];
        new Random(123).NextBytes(payload);
        var path = Path.Combine(_tempDir, "hashing-write.bin");

        ComputedHashes hashes;
        await using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        await using (var hws = new HashingWriteStream(fs))
        {
            await hws.WriteAsync(payload.AsMemory(0, 262_144));
            await hws.WriteAsync(payload.AsMemory(262_144));
            await hws.FlushAsync();
            hashes = hws.GetComputedHashes();
        }

        Assert.Equal(payload.LongLength, hashes.ByteCount);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), hashes.Sha256Hex);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(payload)), hashes.Md5Hex);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task UploadChunkStreamAsync_With503Retry_ReopensSliceCleanlyAndReportsProgress()
    {
        var payload = new byte[600 * 1024];
        new Random(77).NextBytes(payload);
        var localPath = Path.Combine(_tempDir, "slice-upload.bin");
        await File.WriteAllBytesAsync(localPath, payload);

        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");
        await oauth.AuthenticateAsync(AccountRole.Destination, cfg);

        var retryHandler = new TransientHttpRetryHandler(
            new SocketsHttpHandler { AllowAutoRedirect = false },
            new RetryPolicyOptions { MaxRetries = 3 },
            delayAsync: (_, _) => Task.CompletedTask);
        var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, new HttpClient(retryHandler), _server.DriveEndpoints, cfg);

        var sessionUri = await destClient.InitiateResumableUploadAsync("slice.bin", "root", "application/octet-stream", payload.LongLength);

        // Inject 503 on first chunk PUT so StreamSliceHttpContent must recreate & re-read cleanly on retry
        _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(HttpStatusCode.ServiceUnavailable, "backendError", PathPrefix: "/upload/drive/v3/sessions/"));

        long lastProgressChunk1 = 0;
        var s1 = await destClient.UploadChunkStreamAsync(
            sessionUri,
            () => File.OpenRead(localPath),
            offset: 0,
            length: GoogleDriveApiClient.RequiredChunkAlignmentBytes,
            totalSize: payload.LongLength,
            bytesSentProgress: new SynchronousProgress<long>(v => lastProgressChunk1 = v));

        Assert.False(s1.IsCompleted);
        Assert.Equal(GoogleDriveApiClient.RequiredChunkAlignmentBytes, s1.BytesCommitted);
        Assert.Equal(GoogleDriveApiClient.RequiredChunkAlignmentBytes, lastProgressChunk1);

        var s2 = await destClient.UploadChunkStreamAsync(
            sessionUri,
            () => File.OpenRead(localPath),
            offset: GoogleDriveApiClient.RequiredChunkAlignmentBytes,
            length: GoogleDriveApiClient.RequiredChunkAlignmentBytes,
            totalSize: payload.LongLength);
        Assert.False(s2.IsCompleted);

        var remaining = (int)(payload.LongLength - 2 * GoogleDriveApiClient.RequiredChunkAlignmentBytes);
        var s3 = await destClient.UploadChunkStreamAsync(
            sessionUri,
            () => File.OpenRead(localPath),
            offset: 2 * GoogleDriveApiClient.RequiredChunkAlignmentBytes,
            length: remaining,
            totalSize: payload.LongLength);

        Assert.True(s3.IsCompleted);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), s3.CompletedFile!.Sha256Checksum);
    }

    [Fact]
    public async Task SharedRateLimitCoordinator_CoordinatesBackoffAcrossWorkers()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fakeTime = new MutableFakeTimeProvider(start);
        var coordinator = new SharedRateLimitCoordinator(fakeTime);
        var observedDelays = new List<TimeSpan>();

        var attempts = 0;
        var stub = new SequenceHandler(_ =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                return r;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var handler = new TransientHttpRetryHandler(
            stub,
            new RetryPolicyOptions { MaxRetries = 3 },
            fakeTime,
            delayAsync: (delay, _) =>
            {
                observedDelays.Add(delay);
                return Task.CompletedTask;
            },
            rateLimitCoordinator: coordinator);

        using var client = new HttpClient(handler);
        using var resp1 = await client.GetAsync("http://localhost/test1");
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // Second request arrives immediately before fakeTime advances -> waits for shared backoff window
        using var resp2 = await client.GetAsync("http://localhost/test2");
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Equal(2, observedDelays.Count);
        Assert.All(observedDelays, d => Assert.Equal(TimeSpan.FromSeconds(5), d));
    }

    [Fact]
    public async Task SqliteJobRepository_MigratesLegacyTransferLogsAndCsvPreservesColumnOrder()
    {
        var dbPath = Path.Combine(_tempDir, "legacy.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();

        // Create legacy schema without the 13 new timing/speed columns
        await using (var conn = new SqliteConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE jobs (
                    job_id TEXT PRIMARY KEY,
                    source_folder_id TEXT NOT NULL,
                    source_folder_name TEXT NOT NULL,
                    source_folder_path TEXT NOT NULL,
                    dest_parent_id TEXT NOT NULL,
                    dest_folder_name TEXT NOT NULL,
                    dest_folder_path TEXT NOT NULL,
                    temp_dir TEXT NOT NULL,
                    max_quota_bytes INTEGER NOT NULL,
                    max_parallelism INTEGER NOT NULL,
                    oversize_policy INTEGER NOT NULL,
                    conflict_policy INTEGER NOT NULL,
                    status INTEGER NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE job_items (
                    job_id TEXT NOT NULL,
                    source_id TEXT NOT NULL,
                    source_parent_id TEXT NOT NULL,
                    relative_path TEXT NOT NULL,
                    name TEXT NOT NULL,
                    mime_type TEXT NOT NULL,
                    kind INTEGER NOT NULL,
                    depth INTEGER NOT NULL,
                    source_size INTEGER NULL,
                    source_modified_utc TEXT NULL,
                    source_sha256 TEXT NULL,
                    source_md5 TEXT NULL,
                    dest_id TEXT NULL,
                    dest_name TEXT NULL,
                    state INTEGER NOT NULL,
                    hold_reason TEXT NULL,
                    error_message TEXT NULL,
                    local_sha256 TEXT NULL,
                    local_md5 TEXT NULL,
                    remote_checksum TEXT NULL,
                    algorithm_used INTEGER NULL,
                    retry_count INTEGER NOT NULL,
                    temp_file_path TEXT NULL,
                    encrypted_upload_session_key TEXT NULL,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (job_id, source_id)
                );
                CREATE TABLE transfer_logs (
                    log_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    job_id TEXT NOT NULL,
                    timestamp_utc TEXT NOT NULL,
                    source_id TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    dest_id TEXT NULL,
                    dest_path TEXT NULL,
                    file_name TEXT NOT NULL,
                    size_bytes INTEGER NULL,
                    checksum_algorithm TEXT NULL,
                    checksum_value TEXT NULL,
                    download_status TEXT NOT NULL,
                    upload_status TEXT NOT NULL,
                    verify_status TEXT NOT NULL,
                    retry_count INTEGER NOT NULL,
                    outcome_state INTEGER NOT NULL,
                    message TEXT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var repo = new SqliteJobRepository(dbPath);
        var now = DateTimeOffset.UtcNow;
        var job = new PersistedJobRecord(
            "job-mig", "s0", "Src", "Src", "d0", "Dst", "Dst", _tempDir, 10_000, 1,
            OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.CompletedVerified, now, now);

        var item = new PersistedJobItemRecord(
            "job-mig", "s1", "s0", "Src/f.bin", "f.bin", "application/octet-stream",
            Core.Scanning.ItemTransferKind.BinaryFile, 1, 1024, now, "aa", "bb", "d1", "f.bin",
            TransferItemState.Verified, null, null, "aa", "bb", "aa", ChecksumAlgorithm.Sha256, 0, null, null, now);

        await repo.CreateJobWithItemsAsync(job, [item]);
        await repo.UpdateItemAndAppendLogAsync(item, new TransferLogEntry(
            0, "job-mig", now, "s1", "Src/f.bin", "d1", "f.bin", "f.bin", 1024, "Sha256", "aa",
            "Done", "Done", "Done", 0, TransferItemState.Verified, null,
            DownloadStartedUtc: now.AddSeconds(-3),
            DownloadEndedUtc: now.AddSeconds(-2),
            DownloadDurationMs: 1000,
            AvgDownloadBps: 1024,
            UploadStartedUtc: now.AddSeconds(-2),
            UploadEndedUtc: now.AddSeconds(-1),
            UploadDurationMs: 1000,
            AvgUploadBps: 1024,
            VerifyStartedUtc: now.AddSeconds(-1),
            VerifyEndedUtc: now,
            VerifyDurationMs: 1000,
            TotalDurationMs: 3000,
            WaitDurationMs: 12.5));

        var logs = await repo.QueryLogsAsync("job-mig");
        var entry = Assert.Single(logs);
        Assert.Equal(1000, entry.DownloadDurationMs);
        Assert.Equal(12.5, entry.WaitDurationMs);

        var csvPath = Path.Combine(_tempDir, "migrated.csv");
        await CsvLogExporter.ExportAsync(csvPath, logs);
        var lines = await File.ReadAllLinesAsync(csvPath);
        Assert.StartsWith(
            "TimestampUtc,SourcePath,SourceId,DestinationName,DestinationId,FileName,SizeBytes,ChecksumMethod,ChecksumValue,DownloadStatus,UploadStatus,VerifyStatus,State,RetryCount,Message,DownloadStartedUtc,DownloadEndedUtc,DownloadDurationMs,AvgDownloadBps,UploadStartedUtc,UploadEndedUtc,UploadDurationMs,AvgUploadBps,VerifyStartedUtc,VerifyEndedUtc,VerifyDurationMs,TotalDurationMs,WaitDurationMs",
            lines[0],
            StringComparison.Ordinal);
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

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed class MutableFakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class SequenceHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
