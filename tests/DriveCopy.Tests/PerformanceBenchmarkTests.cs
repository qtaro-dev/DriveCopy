using System.Diagnostics;
using System.Globalization;
using System.Text;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Persistence;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Storage;
using DriveCopy.Core.Transfer;
using DriveCopy.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace DriveCopy.Tests;

[Trait("Category", "Benchmark")]
public sealed class PerformanceBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public PerformanceBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public sealed record BenchmarkRow(
        string Group,
        string Label,
        int ChunkSizeMiB,
        int Parallelism,
        double ElapsedSeconds,
        double? DownloadMBps,
        double? UploadMBps,
        double VerifyDurationMs,
        double EffectiveMBps,
        int ApiRequestCount,
        int RetryCount,
        double DeltaMemoryMB,
        double CpuTimeMs,
        long PeakTempBytes,
        double VerificationSuccessRatePct);

    [Fact]
    public async Task RunAllComparativeBenchmarks_AndEmitMeasuredReport()
    {
        var results = new List<BenchmarkRow>();

        // 1. Chunk size comparison on 2 x 64 MiB (= 128 MiB) with 120ms simulated API RTT
        int[] chunkSizesMiB = [1, 4, 8, 16, 32, 64];
        foreach (var chunkMiB in chunkSizesMiB)
        {
            var row = await RunMockServerBenchmarkAsync(
                group: "ChunkSizeComparison_128MiB_120msRTT",
                label: $"Chunk_{chunkMiB}MiB_P1",
                fileCount: 2,
                fileSizeBytes: 64 * 1024 * 1024,
                chunkSizeBytes: chunkMiB * 1024 * 1024,
                parallelism: 1,
                rttMs: 120).ConfigureAwait(true);
            results.Add(row);
        }

        // 2. Parallelism comparison on Large files (2 x 64 MiB = 128 MiB, 120ms RTT, 32 MiB chunks)
        foreach (var p in new[] { 1, 2, 4 })
        {
            var row = await RunMockServerBenchmarkAsync(
                group: "WorkloadA_Large128MiB_120msRTT",
                label: $"Pipeline_32MiB_P{p}",
                fileCount: 2,
                fileSizeBytes: 64 * 1024 * 1024,
                chunkSizeBytes: 32 * 1024 * 1024,
                parallelism: p,
                rttMs: 120).ConfigureAwait(true);
            results.Add(row);
        }

        // 3. Workload B: Many small files (500 x 32 KiB = 16 MiB, 15ms RTT)
        // Legacy-style baseline (per-file sequential get/dl/ul/get, pageSize=200) vs New Pipeline (P=1, 2, 4)
        var legacySmallRow = await RunLegacySerialSmallFilesBaselineAsync(
            fileCount: 500,
            fileSizeBytes: 32 * 1024,
            rttMs: 15).ConfigureAwait(true);
        results.Add(legacySmallRow);

        foreach (var p in new[] { 1, 2, 4 })
        {
            var row = await RunMockServerBenchmarkAsync(
                group: "WorkloadB_Small500x32KiB_15msRTT",
                label: $"NewPipeline_32MiB_P{p}",
                fileCount: 500,
                fileSizeBytes: 32 * 1024,
                chunkSizeBytes: 32 * 1024 * 1024,
                parallelism: p,
                rttMs: 15).ConfigureAwait(true);
            results.Add(row);
        }

        // 4. Real Local NTFS Disk + SHA-256 + Loopback HTTP Throughput (4 x 50 MiB = 200 MiB, 0ms RTT, P=2, 32 MiB)
        var realDiskRow = await RunMockServerBenchmarkAsync(
            group: "RealNtfsAndSha256_200MiB_0msRTT",
            label: "RealDisk_32MiB_P2",
            fileCount: 4,
            fileSizeBytes: 50 * 1024 * 1024,
            chunkSizeBytes: 32 * 1024 * 1024,
            parallelism: 2,
            rttMs: 0).ConfigureAwait(true);
        results.Add(realDiskRow);

        var reportText = FormatMarkdownTable(results);
        _output.WriteLine(reportText);

        var reportOutPath = Path.Combine(Path.GetTempPath(), "DriveCopy_LatestBenchmarkResults.md");
        await File.WriteAllTextAsync(reportOutPath, reportText, Encoding.UTF8).ConfigureAwait(true);

        Assert.All(results, r => Assert.Equal(100.0, r.VerificationSuccessRatePct));
    }

    public sealed record V115StageBenchmarkRow(
        string Workload,
        string Profile,
        double ElapsedSeconds,
        double EffectiveMBps,
        double DownloadMBps,
        double UploadMBps,
        double VerifyMBps,
        double TotalWaitMs,
        double CpuTimeMs,
        double DeltaMemoryMB,
        long PeakTempBytes,
        int ApiRequestCount,
        int RetryCount,
        int FailedCount,
        int OnHoldCount,
        int DuplicateCount);

    [Fact]
    public async Task RunV115StageParallelismBenchmarks_AndEmitMeasuredReport()
    {
        var profiles = new (string Name, int Dl, int Ul, int Ver)[]
        {
            ("1/1/1", 1, 1, 1),
            ("5/5/5", 5, 5, 5),
            ("10/10/10", 10, 10, 10),
            ("5/10/3", 5, 10, 3)
        };

        var rows = new List<V115StageBenchmarkRow>();

        // 1. Small many files: 300 x 64 KiB, 15ms RTT
        foreach (var (name, dl, ul, ver) in profiles)
        {
            rows.Add(await RunV115WorkloadAsync(
                "SmallFiles_300x64KiB_15msRTT",
                name,
                Enumerable.Repeat(64L * 1024, 300).ToArray(),
                dl, ul, ver, rttMs: 15, injectRateLimits: 0).ConfigureAwait(true));
        }

        // 2. Multi-MB photo files: 24 x 4 MiB (= 96 MiB), 25ms RTT
        foreach (var (name, dl, ul, ver) in profiles)
        {
            rows.Add(await RunV115WorkloadAsync(
                "Photos_24x4MiB_25msRTT",
                name,
                Enumerable.Repeat(4L * 1024 * 1024, 24).ToArray(),
                dl, ul, ver, rttMs: 25, injectRateLimits: 0).ConfigureAwait(true));
        }

        // 3. Mixed workload: 20 x 64 KiB + 10 x 2 MiB + 2 x 16 MiB, 25ms RTT
        var mixedSizes = Enumerable.Repeat(64L * 1024, 20)
            .Concat(Enumerable.Repeat(2L * 1024 * 1024, 10))
            .Concat(Enumerable.Repeat(16L * 1024 * 1024, 2))
            .ToArray();
        foreach (var (name, dl, ul, ver) in profiles)
        {
            rows.Add(await RunV115WorkloadAsync(
                "Mixed_32Files_53MiB_25msRTT",
                name,
                mixedSizes,
                dl, ul, ver, rttMs: 25, injectRateLimits: 0).ConfigureAwait(true));
        }

        // 4. Fault / 429 throttled workload: 20 x 512 KiB, 20ms RTT + 4 x 429 Retry-After=30ms
        foreach (var (name, dl, ul, ver) in profiles)
        {
            rows.Add(await RunV115WorkloadAsync(
                "Throttled_20x512KiB_4x429",
                name,
                Enumerable.Repeat(512L * 1024, 20).ToArray(),
                dl, ul, ver, rttMs: 20, injectRateLimits: 4).ConfigureAwait(true));
        }

        var md = FormatV115MarkdownTable(rows);
        _output.WriteLine(md);
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "DriveCopy_V115BenchmarkResults.md"), md, Encoding.UTF8)
            .ConfigureAwait(true);

        Assert.All(rows, r =>
        {
            Assert.Equal(0, r.FailedCount);
            Assert.Equal(0, r.OnHoldCount);
            Assert.Equal(0, r.DuplicateCount);
        });
    }

    private static async Task<V115StageBenchmarkRow> RunV115WorkloadAsync(
        string workload,
        string profile,
        long[] fileSizes,
        int dlParallel,
        int ulParallel,
        int verParallel,
        int rttMs,
        int injectRateLimits)
    {
        var runDir = Path.Combine(Path.GetTempPath(), "DriveCopyV115Bench", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        try
        {
            await using var server = new MockGoogleServer { SimulatedRttMs = rttMs };
            server.AddFolder("src-root", "BenchSrc", "root");
            server.AddFolder("dest-parent", "BenchDest", "root");

            var cacheBySize = new Dictionary<long, byte[]>();
            for (var i = 0; i < fileSizes.Length; i++)
            {
                var sz = fileSizes[i];
                if (!cacheBySize.TryGetValue(sz, out var tmpl))
                {
                    tmpl = new byte[sz];
                    new Random(42 + (int)(sz & 0xFFFF)).NextBytes(tmpl);
                    cacheBySize[sz] = tmpl;
                }

                var payload = (byte[])tmpl.Clone();
                BitConverter.TryWriteBytes(payload.AsSpan(0, Math.Min(4, payload.Length)), i);
                server.AddFile($"f-{i:D4}", $"item-{i:D4}.bin", payload, "src-root");
            }

            for (var k = 0; k < injectRateLimits; k++)
            {
                server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
                    System.Net.HttpStatusCode.TooManyRequests,
                    "rateLimitExceeded",
                    RetryAfterDelta: TimeSpan.FromMilliseconds(30),
                    PathPrefix: "/upload/"));
            }

            var secretsDir = Path.Combine(runDir, "secrets");
            var workDir = Path.Combine(runDir, "work");
            var dbPath = Path.Combine(runDir, "bench.db");

            var store = new DpapiSecretStore(secretsDir);
            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), server.OAuthEndpoints);
            var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

            server.NextAuthUserEmail = "src@example.com";
            await oauth.AuthenticateAsync(AccountRole.Source, cfg).ConfigureAwait(false);
            server.NextAuthUserEmail = "dst@example.com";
            await oauth.AuthenticateAsync(AccountRole.Destination, cfg).ConfigureAwait(false);

            var coordinator = new SharedRateLimitCoordinator();
            using var http = GoogleDriveApiClient.CreateDefaultHttpClient(
                new RetryPolicyOptions { MaxRetries = 5, BaseDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(60) },
                coordinator);
            var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, http, server.DriveEndpoints, cfg);
            var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, http, server.DriveEndpoints, cfg);

            var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent").ConfigureAwait(false);
            var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root").ConfigureAwait(false);

            var reqBefore = server.DriveRequestCount;
            var disk = new TestDiskSpaceProvider(500_000_000_000L, clusterSizeBytes: 4096);
            var qm = new TempQuotaManager(workDir, 20_000_000_000L, disk, safetyMarginBytes: 0);
            var repo = new SqliteJobRepository(dbPath);
            var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: store, repository: repo);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var memBefore = GC.GetTotalMemory(true);
            var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            var sw = Stopwatch.StartNew();

            var result = await engine.ExecuteAndPersistAsync(
                summary,
                destInfo,
                new TransferOptions
                {
                    JobId = $"v115-{Guid.NewGuid():N}"[..14],
                    MaxParallelism = ulParallel,
                    DownloadParallelism = dlParallel,
                    UploadParallelism = ulParallel,
                    VerifyParallelism = verParallel
                }).ConfigureAwait(false);

            sw.Stop();
            var cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
            var memAfter = GC.GetTotalMemory(false);

            var logs = await repo.QueryLogsAsync(result.JobId).ConfigureAwait(false);
            var fileLogs = logs.Where(l => l.SizeBytes.HasValue && l.SizeBytes > 0).ToList();

            var dlMsSum = fileLogs.Sum(l => l.DownloadDurationMs ?? 0);
            var ulMsSum = fileLogs.Sum(l => l.UploadDurationMs ?? 0);
            var verMsSum = fileLogs.Sum(l => l.VerifyDurationMs ?? 0);
            var waitMsSum = fileLogs.Sum(l => l.WaitDurationMs ?? 0);

            var totalBytes = fileSizes.Sum();
            var totalMiB = totalBytes / (1024.0 * 1024.0);
            var elapsedSec = sw.Elapsed.TotalSeconds;

            var comp = await Core.Verification.JobStructureComparisonService
                .CompareAsync(result.JobId, result.Records, destInfo.Id, destClient)
                .ConfigureAwait(false);

            return new V115StageBenchmarkRow(
                Workload: workload,
                Profile: profile,
                ElapsedSeconds: elapsedSec,
                EffectiveMBps: totalMiB / elapsedSec,
                DownloadMBps: dlMsSum > 0 ? totalMiB / (dlMsSum / 1000.0) : 0,
                UploadMBps: ulMsSum > 0 ? totalMiB / (ulMsSum / 1000.0) : 0,
                VerifyMBps: verMsSum > 0 ? totalMiB / (verMsSum / 1000.0) : 0,
                TotalWaitMs: waitMsSum,
                CpuTimeMs: (cpuAfter - cpuBefore).TotalMilliseconds,
                DeltaMemoryMB: Math.Max(0, (memAfter - memBefore) / (1024.0 * 1024.0)),
                PeakTempBytes: qm.PeakUsedBytes,
                ApiRequestCount: server.DriveRequestCount - reqBefore,
                RetryCount: coordinator.TotalRetryCount,
                FailedCount: result.AuditResult!.FailedCount,
                OnHoldCount: result.AuditResult.OnHoldCount,
                DuplicateCount: comp.DuplicateOrExtraCount);
        }
        finally
        {
            if (Directory.Exists(runDir))
            {
                try { Directory.Delete(runDir, recursive: true); } catch { }
            }
        }
    }

    private static string FormatV115MarkdownTable(List<V115StageBenchmarkRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Workload | Profile (DL/UL/Ver) | Elapsed (s) | Effective (MB/s) | Agg DL (MB/s) | Agg UL (MB/s) | Agg Ver (MB/s) | Wait Sum (ms) | CPU (ms) | DeltaMem (MB) | PeakTemp (B) | API Reqs | Retries | Failed | Hold | Dups |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var r in rows)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "| {0} | {1} | {2:F2} | {3:F2} | {4:F2} | {5:F2} | {6:F2} | {7:F1} | {8:F1} | {9:F2} | {10:N0} | {11} | {12} | {13} | {14} | {15} |",
                r.Workload, r.Profile, r.ElapsedSeconds, r.EffectiveMBps,
                r.DownloadMBps, r.UploadMBps, r.VerifyMBps,
                r.TotalWaitMs, r.CpuTimeMs, r.DeltaMemoryMB, r.PeakTempBytes,
                r.ApiRequestCount, r.RetryCount, r.FailedCount, r.OnHoldCount, r.DuplicateCount);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static async Task<BenchmarkRow> RunMockServerBenchmarkAsync(
        string group,
        string label,
        int fileCount,
        long fileSizeBytes,
        int chunkSizeBytes,
        int parallelism,
        int rttMs)
    {
        var runDir = Path.Combine(Path.GetTempPath(), "DriveCopyBench", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        try
        {
            await using var server = new MockGoogleServer { SimulatedRttMs = rttMs };
            server.AddFolder("src-root", "BenchSrc", "root");
            server.AddFolder("dest-parent", "BenchDest", "root");

            var sampleTemplate = new byte[fileSizeBytes];
            new Random(42).NextBytes(sampleTemplate);
            for (var i = 0; i < fileCount; i++)
            {
                var copy = (byte[])sampleTemplate.Clone();
                BitConverter.TryWriteBytes(copy.AsSpan(0, 4), i);
                server.AddFile($"bf-{i:D4}", $"file-{i:D4}.bin", copy, "src-root");
            }

            var secretsDir = Path.Combine(runDir, "secrets");
            var workDir = Path.Combine(runDir, "work");
            var dbPath = Path.Combine(runDir, "bench.db");

            var store = new DpapiSecretStore(secretsDir);
            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), server.OAuthEndpoints);
            var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

            server.NextAuthUserEmail = "src@example.com";
            await oauth.AuthenticateAsync(AccountRole.Source, cfg).ConfigureAwait(false);
            server.NextAuthUserEmail = "dst@example.com";
            await oauth.AuthenticateAsync(AccountRole.Destination, cfg).ConfigureAwait(false);

            var retryCount = 0;
            var retryHandler = new TransientHttpRetryHandler(
                new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                    MaxConnectionsPerServer = 32,
                    EnableMultipleHttp2Connections = true
                },
                new RetryPolicyOptions { MaxRetries = 3 },
                onRetry: (_, _, _) => Interlocked.Increment(ref retryCount));

            using var http = new HttpClient(retryHandler) { Timeout = TimeSpan.FromMinutes(10) };
            var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, http, server.DriveEndpoints, cfg);
            var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, http, server.DriveEndpoints, cfg);

            var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-parent").ConfigureAwait(false);
            var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-root").ConfigureAwait(false);

            var reqBeforeTransfer = server.DriveRequestCount;
            var disk = new TestDiskSpaceProvider(500_000_000_000L, clusterSizeBytes: 4096);
            var qm = new TempQuotaManager(workDir, 20_000_000_000L, disk, safetyMarginBytes: 0);
            var repo = new SqliteJobRepository(dbPath);

            long peakTemp = 0;
            TransferProgressSnapshot? lastSnap = null;
            var progress = new SynchronousProgress<TransferProgressSnapshot>(s =>
            {
                lastSnap = s;
                if (s.QuotaSnapshot.TotalCommittedBytes > peakTemp)
                {
                    peakTemp = s.QuotaSnapshot.TotalCommittedBytes;
                }
            });

            var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: store, repository: repo);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var memBefore = GC.GetTotalMemory(true);
            var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            var sw = Stopwatch.StartNew();

            var result = await engine.ExecuteAndPersistAsync(
                summary,
                destInfo,
                new TransferOptions
                {
                    JobId = $"bench-{Guid.NewGuid():N}"[..14],
                    MaxParallelism = parallelism,
                    UploadChunkSizeBytes = chunkSizeBytes
                },
                progress).ConfigureAwait(false);

            sw.Stop();
            var cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
            var memAfter = GC.GetTotalMemory(false);

            var logs = await repo.QueryLogsAsync(result.JobId).ConfigureAwait(false);
            var fileLogs = logs.Where(l => l.SizeBytes.HasValue && l.SizeBytes > 0).ToList();

            var avgDlBps = fileLogs.Where(l => l.AvgDownloadBps.HasValue).Select(l => l.AvgDownloadBps!.Value).DefaultIfEmpty(0).Average();
            var avgUlBps = fileLogs.Where(l => l.AvgUploadBps.HasValue).Select(l => l.AvgUploadBps!.Value).DefaultIfEmpty(0).Average();
            var totalVerMs = fileLogs.Where(l => l.VerifyDurationMs.HasValue).Sum(l => l.VerifyDurationMs!.Value);

            var totalBytes = fileCount * fileSizeBytes;
            var elapsedSec = sw.Elapsed.TotalSeconds;
            var effectiveMBps = (totalBytes / (1024.0 * 1024.0)) / elapsedSec;
            var successRate = result.AuditResult!.FilesVerified * 100.0 / fileCount;

            return new BenchmarkRow(
                Group: group,
                Label: label,
                ChunkSizeMiB: chunkSizeBytes / (1024 * 1024),
                Parallelism: parallelism,
                ElapsedSeconds: elapsedSec,
                DownloadMBps: lastSnap?.DownloadBytesPerSecond is > 0 ? lastSnap.DownloadBytesPerSecond / (1024.0 * 1024.0) : avgDlBps / (1024.0 * 1024.0),
                UploadMBps: lastSnap?.UploadBytesPerSecond is > 0 ? lastSnap.UploadBytesPerSecond / (1024.0 * 1024.0) : avgUlBps / (1024.0 * 1024.0),
                VerifyDurationMs: totalVerMs,
                EffectiveMBps: effectiveMBps,
                ApiRequestCount: server.DriveRequestCount - reqBeforeTransfer,
                RetryCount: retryCount,
                DeltaMemoryMB: Math.Max(0, (memAfter - memBefore) / (1024.0 * 1024.0)),
                CpuTimeMs: (cpuAfter - cpuBefore).TotalMilliseconds,
                PeakTempBytes: peakTemp,
                VerificationSuccessRatePct: successRate);
        }
        finally
        {
            if (Directory.Exists(runDir))
            {
                try { Directory.Delete(runDir, recursive: true); } catch { }
            }
        }
    }

    private static async Task<BenchmarkRow> RunLegacySerialSmallFilesBaselineAsync(
        int fileCount,
        long fileSizeBytes,
        int rttMs)
    {
        var runDir = Path.Combine(Path.GetTempPath(), "DriveCopyBenchLegacy", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        try
        {
            await using var server = new MockGoogleServer { SimulatedRttMs = rttMs };
            server.AddFolder("src-root", "LegacySrc", "root");
            server.AddFolder("dest-parent", "LegacyDest", "root");

            var sampleTemplate = new byte[fileSizeBytes];
            new Random(42).NextBytes(sampleTemplate);
            for (var i = 0; i < fileCount; i++)
            {
                var copy = (byte[])sampleTemplate.Clone();
                BitConverter.TryWriteBytes(copy.AsSpan(0, 4), i);
                server.AddFile($"lf-{i:D4}", $"file-{i:D4}.bin", copy, "src-root");
            }

            var secretsDir = Path.Combine(runDir, "secrets");
            var workDir = Path.Combine(runDir, "work");
            Directory.CreateDirectory(workDir);

            var store = new DpapiSecretStore(secretsDir);
            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), server.OAuthEndpoints);
            var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");

            server.NextAuthUserEmail = "src@example.com";
            await oauth.AuthenticateAsync(AccountRole.Source, cfg).ConfigureAwait(false);
            server.NextAuthUserEmail = "dst@example.com";
            await oauth.AuthenticateAsync(AccountRole.Destination, cfg).ConfigureAwait(false);

            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var sourceClient = new GoogleDriveApiClient(AccountRole.Source, oauth, http, server.DriveEndpoints, cfg);
            var destClient = new GoogleDriveApiClient(AccountRole.Destination, oauth, http, server.DriveEndpoints, cfg);
            var verifier = new Core.Verification.HashVerificationService();

            var reqBefore = server.DriveRequestCount;
            var memBefore = GC.GetTotalMemory(true);
            var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            var sw = Stopwatch.StartNew();

            // Simulate legacy serial per-file loop (pageSize=200 list + per-file GetFileMetadata + Download + Hash + InitiateUpload + PUT + GetFileMetadata x2 + Verify)
            var items = new List<DriveFileMetadata>();
            string? pageToken = null;
            do
            {
                var page = await sourceClient.ListFilesPageAsync("'src-root' in parents and trashed = false", pageToken, pageSize: 200).ConfigureAwait(false);
                items.AddRange(page.Files);
                pageToken = page.NextPageToken;
            }
            while (!string.IsNullOrEmpty(pageToken));

            var destRoot = await destClient.CreateFolderAsync("LegacySrc", "dest-parent").ConfigureAwait(false);
            var verified = 0;
            double verifyMs = 0;

            foreach (var item in items)
            {
                var before = await sourceClient.GetFileMetadataAsync(item.Id).ConfigureAwait(false);
                var tmpPath = Path.Combine(workDir, $"{item.Id}.tmp");
                await using (var fs = File.Create(tmpPath))
                {
                    await sourceClient.DownloadToStreamAsync(item.Id, fs).ConfigureAwait(false);
                }

                var hashes = await verifier.ComputeFileHashesAsync(tmpPath).ConfigureAwait(false);
                var bytes = await File.ReadAllBytesAsync(tmpPath).ConfigureAwait(false);
                var session = await destClient.InitiateResumableUploadAsync(item.Name, destRoot.Id, item.MimeType, bytes.LongLength).ConfigureAwait(false);
                var up = await destClient.UploadChunkAsync(session, bytes, 0, bytes.LongLength).ConfigureAwait(false);

                var verSw = Stopwatch.StartNew();
                var after = await sourceClient.GetFileMetadataAsync(item.Id).ConfigureAwait(false);
                var destMeta = await destClient.GetFileMetadataAsync(up.CompletedFile!.Id).ConfigureAwait(false);
                var vr = await verifier.VerifyThreePointAsync(before, after, hashes, destMeta).ConfigureAwait(false);
                verSw.Stop();
                verifyMs += verSw.Elapsed.TotalMilliseconds;
                if (vr.IsVerified) verified++;
                File.Delete(tmpPath);
            }

            sw.Stop();
            var cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
            var memAfter = GC.GetTotalMemory(false);

            var totalBytes = fileCount * fileSizeBytes;
            var elapsedSec = sw.Elapsed.TotalSeconds;
            return new BenchmarkRow(
                Group: "WorkloadB_Small500x32KiB_15msRTT",
                Label: "Legacy_Serial_1MiB_P1",
                ChunkSizeMiB: 1,
                Parallelism: 1,
                ElapsedSeconds: elapsedSec,
                DownloadMBps: null,
                UploadMBps: null,
                VerifyDurationMs: verifyMs,
                EffectiveMBps: (totalBytes / (1024.0 * 1024.0)) / elapsedSec,
                ApiRequestCount: server.DriveRequestCount - reqBefore,
                RetryCount: 0,
                DeltaMemoryMB: Math.Max(0, (memAfter - memBefore) / (1024.0 * 1024.0)),
                CpuTimeMs: (cpuAfter - cpuBefore).TotalMilliseconds,
                PeakTempBytes: fileSizeBytes,
                VerificationSuccessRatePct: verified * 100.0 / fileCount);
        }
        finally
        {
            if (Directory.Exists(runDir))
            {
                try { Directory.Delete(runDir, recursive: true); } catch { }
            }
        }
    }

    private static string FormatMarkdownTable(List<BenchmarkRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Group | Scenario | Chunk (MiB) | P | Elapsed (s) | DL (MB/s) | UL (MB/s) | Verify (ms) | Effective (MB/s) | API Reqs | Retries | DeltaMem (MB) | CPU (ms) | PeakTemp (B) | Verified (%) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var r in rows)
        {
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | {4:F2} | {5} | {6} | {7:F1} | {8:F2} | {9} | {10} | {11:F2} | {12:F1} | {13:N0} | {14:F1}% |",
                r.Group,
                r.Label,
                r.ChunkSizeMiB,
                r.Parallelism,
                r.ElapsedSeconds,
                r.DownloadMBps.HasValue ? r.DownloadMBps.Value.ToString("F2", CultureInfo.InvariantCulture) : "-",
                r.UploadMBps.HasValue ? r.UploadMBps.Value.ToString("F2", CultureInfo.InvariantCulture) : "-",
                r.VerifyDurationMs,
                r.EffectiveMBps,
                r.ApiRequestCount,
                r.RetryCount,
                r.DeltaMemoryMB,
                r.CpuTimeMs,
                r.PeakTempBytes,
                r.VerificationSuccessRatePct);
            sb.AppendLine();
        }

        return sb.ToString();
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
}
