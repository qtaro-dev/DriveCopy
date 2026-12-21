using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using DriveCopy.App;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.App.Views;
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
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace DriveCopy.Tests;

public sealed class V115ParallelAndCompletenessTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyV115Tests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _server = null!;

    public V115ParallelAndCompletenessTests(ITestOutputHelper output)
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
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(5, 5, 5)]
    [InlineData(10, 10, 10)]
    [InlineData(5, 10, 3)]
    public async Task ThreeStagePipeline_RunsStagesIndependently_AndNeverDeletesTempBeforeVerifyAndCommit(
        int dlParallel,
        int ulParallel,
        int verParallel)
    {
        var workDir = Path.Combine(_tempDir, $"pipe-{dlParallel}-{ulParallel}-{verParallel}");
        var dbPath = Path.Combine(_tempDir, $"pipe-{dlParallel}-{ulParallel}-{verParallel}.db");
        var secretsDir = Path.Combine(_tempDir, $"sec-{dlParallel}-{ulParallel}-{verParallel}");

        var disk = new TestDiskSpaceProvider(100_000_000_000L, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 10_000_000_000L, disk, safetyMarginBytes: 0);
        var repo = new SqliteJobRepository(dbPath);
        var store = new DpapiSecretStore(secretsDir);

        var fileCount = 24;
        var client = new InstrumentedStageDriveClient(
            fileCount: fileCount,
            fileSizeBytes: 32_768,
            dlDelayMs: 12,
            ulDelayMs: 12,
            verDelayMs: 35,
            onVerifyCheckTempFiles: () =>
            {
                // During active verification, temp files in workDir must not all be prematurely wiped before commit
                Assert.True(Directory.Exists(workDir));
            });

        var summary = await new DriveTreeScanner().ScanAsync(client, "src-root");
        var destInfo = new ResolvedFolderInfo(
            "dest-root",
            "Dest",
            "Dest",
            new DriveFileMetadata { Id = "dest-root", Name = "Dest", MimeType = DriveFileMetadata.FolderMimeType });

        var engine = new TransferEngine(client, client, qm, secretStore: store, repository: repo);
        var snapshots = new ConcurrentQueue<TransferProgressSnapshot>();
        var progress = new SynchronousProgress<TransferProgressSnapshot>(s => snapshots.Enqueue(s));

        var result = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions
            {
                JobId = $"job-{dlParallel}-{ulParallel}-{verParallel}",
                MaxParallelism = ulParallel,
                DownloadParallelism = dlParallel,
                UploadParallelism = ulParallel,
                VerifyParallelism = verParallel
            },
            progress);

        Assert.True(result.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, result.AuditResult!.Outcome);
        Assert.Equal(fileCount, result.AuditResult.FilesVerified);
        Assert.Equal(0, qm.GetSnapshot().UsedBytes);
        Assert.Empty(Directory.GetFiles(workDir, "dc_*.tmp"));

        Assert.InRange(client.MaxConcurrentDownloads, 2, dlParallel);
        Assert.InRange(client.MaxConcurrentUploads, 2, ulParallel);
        Assert.InRange(client.MaxConcurrentVerifies, 2, verParallel);
        Assert.True(client.MaxConcurrentVerifies <= verParallel);

        var logs = await repo.QueryLogsAsync(result.JobId);
        Assert.Equal(fileCount + 1, logs.Count);
        Assert.All(logs.Where(l => l.SizeBytes > 0), l =>
        {
            Assert.Equal($"{dlParallel}/{ulParallel}/{verParallel}", l.ConfiguredParallelism);
            Assert.NotNull(l.DownloadWaitMs);
            Assert.NotNull(l.UploadWaitMs);
            Assert.NotNull(l.VerifyWaitMs);
            Assert.NotNull(l.PeakTempBytes);
        });
    }

    [Fact]
    public async Task SettingsPersistence_BackwardCompatibility_AndLegacyDbMigration_WorkCleanly()
    {
        var settingsPath = Path.Combine(_tempDir, "ui-settings.json");
        var svc = new AppSettingsService(settingsPath);

        // 1. Default values (System, 5, 5, 5)
        var initial = svc.Load();
        Assert.Equal(AppThemeMode.System, initial.ThemeMode);
        Assert.Equal(5, initial.DownloadParallelism);
        Assert.Equal(5, initial.UploadParallelism);
        Assert.Equal(5, initial.VerifyParallelism);

        // 2. Save & reload custom values
        svc.Save(new AppUiSettings(AppThemeMode.Dark, 4, 8, 3));
        var reloaded = svc.Load();
        Assert.Equal(AppThemeMode.Dark, reloaded.ThemeMode);
        Assert.Equal(4, reloaded.DownloadParallelism);
        Assert.Equal(8, reloaded.UploadParallelism);
        Assert.Equal(3, reloaded.VerifyParallelism);

        // 3. ThemeService.SetThemeMode preserves parallelism settings
        var themeSvc = new ThemeService(svc, new FixedSystemThemeDetector(false), applyToWpfApplication: false);
        themeSvc.Initialize();
        themeSvc.SetThemeMode(AppThemeMode.Light);
        var afterThemeChange = svc.Load();
        Assert.Equal(AppThemeMode.Light, afterThemeChange.ThemeMode);
        Assert.Equal(4, afterThemeChange.DownloadParallelism);
        Assert.Equal(8, afterThemeChange.UploadParallelism);
        Assert.Equal(3, afterThemeChange.VerifyParallelism);

        // 4. Legacy ui-settings.json without parallelism keys auto-fills 5/5/5
        await File.WriteAllTextAsync(settingsPath, "{\"ThemeMode\":\"Dark\"}", Encoding.UTF8);
        var migratedSettings = svc.Load();
        Assert.Equal(AppThemeMode.Dark, migratedSettings.ThemeMode);
        Assert.Equal(5, migratedSettings.DownloadParallelism);
        Assert.Equal(5, migratedSettings.UploadParallelism);
        Assert.Equal(5, migratedSettings.VerifyParallelism);

        // 5. Legacy SQLite DB (v1.1.3/v1.1.4 schema without download_parallelism / v1.1.5 log columns) migrates cleanly
        var legacyDbPath = Path.Combine(_tempDir, "legacy.db");
        await using (var conn = new SqliteConnection($"Data Source={legacyDbPath};Pooling=False"))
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
                    job_id TEXT NOT NULL, source_id TEXT NOT NULL, source_parent_id TEXT NOT NULL,
                    relative_path TEXT NOT NULL, name TEXT NOT NULL, mime_type TEXT NOT NULL,
                    kind INTEGER NOT NULL, depth INTEGER NOT NULL, source_size INTEGER NULL,
                    source_modified_utc TEXT NULL, source_sha256 TEXT NULL, source_md5 TEXT NULL,
                    dest_id TEXT NULL, dest_name TEXT NULL, state INTEGER NOT NULL,
                    hold_reason TEXT NULL, error_message TEXT NULL, local_sha256 TEXT NULL,
                    local_md5 TEXT NULL, remote_checksum TEXT NULL, algorithm_used INTEGER NULL,
                    retry_count INTEGER NOT NULL, temp_file_path TEXT NULL,
                    encrypted_upload_session_key TEXT NULL, updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (job_id, source_id)
                );
                CREATE TABLE transfer_logs (
                    log_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    job_id TEXT NOT NULL, timestamp_utc TEXT NOT NULL, source_id TEXT NOT NULL,
                    source_path TEXT NOT NULL, dest_id TEXT NULL, dest_path TEXT NULL,
                    file_name TEXT NOT NULL, size_bytes INTEGER NULL, checksum_algorithm TEXT NULL,
                    checksum_value TEXT NULL, download_status TEXT NOT NULL, upload_status TEXT NOT NULL,
                    verify_status TEXT NOT NULL, retry_count INTEGER NOT NULL,
                    outcome_state INTEGER NOT NULL, message TEXT NULL
                );
                INSERT INTO jobs VALUES ('old-job','src','OldSrc','/OldSrc','dst','OldDst','/OldDst','C:\\temp',1000000000,3,0,0,2,'2026-01-01T00:00:00+00:00','2026-01-01T00:01:00+00:00');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var repo = new SqliteJobRepository(legacyDbPath);
        await repo.InitializeAsync();
        var oldJob = await repo.GetJobAsync("old-job");
        Assert.NotNull(oldJob);
        Assert.Null(oldJob!.DownloadParallelism);
        Assert.Equal(3, oldJob.EffectiveDownloadParallelism);
        Assert.Equal(3, oldJob.EffectiveUploadParallelism);
        Assert.Equal(3, oldJob.EffectiveVerifyParallelism);
    }

    [Fact]
    public async Task Parallel10_UnderStrictTempQuota_ZeroDeadlock_AndOrphanCleanupPreservesResumableAndUserFiles()
    {
        _server.AddFolder("src-strict", "Strict10", "root");
        for (var i = 0; i < 16; i++)
        {
            var data = new byte[200_000];
            new Random(1000 + i).NextBytes(data);
            _server.AddFile($"st-{i:D2}", $"strict_{i:D2}.bin", data, "src-strict");
        }

        _server.AddFolder("dest-strict", "DestStrict", "root");

        var secretsDir = Path.Combine(_tempDir, "sec-strict");
        var workDir = Path.Combine(_tempDir, "work-strict");
        var dbPath = Path.Combine(_tempDir, "db-strict.db");
        Directory.CreateDirectory(workDir);

        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-strict");
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dest-strict");

        var repo = new SqliteJobRepository(dbPath);
        var store = new DpapiSecretStore(secretsDir);

        // Seed completed job, cancelled job, and resumable Running job in DB + orphan files on disk
        var now = DateTimeOffset.UtcNow;
        await repo.CreateJobWithItemsAsync(
            new PersistedJobRecord("completed-job-1", "s1", "S1", "/S1", "d1", "D1", "/D1", workDir, 750_000, 5, OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.CompletedVerified, now.AddMinutes(-10), now.AddMinutes(-9)),
            []);
        await repo.CreateJobWithItemsAsync(
            new PersistedJobRecord("cancelled-job-2", "s2", "S2", "/S2", "d2", "D2", "/D2", workDir, 750_000, 5, OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.Cancelled, now.AddMinutes(-8), now.AddMinutes(-7)),
            []);
        await repo.CreateJobWithItemsAsync(
            new PersistedJobRecord("resumable-job-3", "s3", "S3", "/S3", "d3", "D3", "/D3", workDir, 750_000, 5, OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.Running, now.AddMinutes(-6), now.AddMinutes(-5)),
            []);

        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var qmHelper = new TempQuotaManager(workDir, 750_000, disk, safetyMarginBytes: 0);

        var orphanCompletedTmp = qmHelper.BuildSafeTempFilePath("completed-job-1", "old-item");
        var orphanCancelledTmp = qmHelper.BuildSafeTempFilePath("cancelled-job-2", "can-item");
        var resumableTmp = qmHelper.BuildSafeTempFilePath("resumable-job-3", "res-item");
        var externalUserFile = Path.Combine(workDir, "user_important_note.txt");

        await File.WriteAllBytesAsync(orphanCompletedTmp, new byte[28_672]);
        await File.WriteAllBytesAsync(orphanCancelledTmp, new byte[12_345]);
        await File.WriteAllBytesAsync(resumableTmp, new byte[4_096]);
        await File.WriteAllTextAsync(externalUserFile, "keep-me");

        // Cleanup ONLY completed/cancelled job temps before running 10/10/10 strict quota job
        var terminalIds = await repo.GetCompletedOrCancelledJobIdsAsync();
        var cleaned = qmHelper.CleanupTempFilesForJobIds(terminalIds);
        Assert.Equal(2, cleaned);
        Assert.False(File.Exists(orphanCompletedTmp));
        Assert.False(File.Exists(orphanCancelledTmp));
        Assert.True(File.Exists(resumableTmp));
        Assert.True(File.Exists(externalUserFile));

        // Remove resumable/user files from strict workspace for exact 750KB quota run check, or keep cap large enough for resumable+3 files
        // Quota 750,000 allows 3 x 200KB + 4,096 residual + user_important_note.txt without deadlocking!
        var qmStrict = new TempQuotaManager(workDir, 750_000, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, qmStrict, secretStore: store, repository: repo);

        var result = await engine.ExecuteAndPersistAsync(
            summary,
            destInfo,
            new TransferOptions
            {
                JobId = "job-strict-10",
                MaxParallelism = 10,
                DownloadParallelism = 10,
                UploadParallelism = 10,
                VerifyParallelism = 10
            });

        Assert.True(result.IsFullyVerified);
        Assert.Equal(16, result.AuditResult!.FilesVerified);
        Assert.True(qmStrict.PeakCommittedBytes <= 750_000, $"PeakCommittedBytes {qmStrict.PeakCommittedBytes} exceeded 750,000");
        Assert.Equal(0, Directory.GetFiles(workDir, $"dc_*").Count(p => Path.GetFileName(p).Contains("strict", StringComparison.OrdinalIgnoreCase)));
        Assert.True(File.Exists(resumableTmp));
        Assert.True(File.Exists(externalUserFile));
    }

    [Fact]
    public async Task ChecksumAlgorithmAndValueLength_AlwaysConsistentAcrossSqliteCsvAndComparison()
    {
        var verifier = new HashVerificationService();

        var dataA = Encoding.UTF8.GetBytes("md5-only-source-both-dest-payload");
        var hashesA = new ComputedHashes(
            dataA.Length,
            Convert.ToHexStringLower(SHA256.HashData(dataA)),
            Convert.ToHexStringLower(MD5.HashData(dataA)));

        // Case 1: Source has MD5 only; Destination has BOTH SHA-256 and MD5 -> must verify both and report Md5 with 32-char MD5 value!
        var srcMetaA = new DriveFileMetadata { Id = "sA", Name = "a.bin", Size = dataA.Length, Md5Checksum = hashesA.Md5Hex };
        var dstMetaA = new DriveFileMetadata { Id = "dA", Name = "a.bin", Size = dataA.Length, Sha256Checksum = hashesA.Sha256Hex, Md5Checksum = hashesA.Md5Hex };
        var resA = await verifier.VerifyThreePointAsync(srcMetaA, srcMetaA, hashesA, dstMetaA);

        Assert.True(resA.IsVerified);
        Assert.Equal(ChecksumAlgorithm.Md5, resA.AlgorithmUsed);
        Assert.Equal(32, resA.ExpectedChecksum!.Length);
        Assert.Equal(32, resA.ActualChecksum!.Length);
        Assert.Equal(hashesA.Md5Hex, resA.ActualChecksum);

        // Case 2: Source has MD5 only; Destination has SHA-256 only -> must NOT return Md5 with 64-char SHA-256!
        var dstMetaB = new DriveFileMetadata { Id = "dB", Name = "b.bin", Size = dataA.Length, Sha256Checksum = hashesA.Sha256Hex };
        var resB = await verifier.VerifyThreePointAsync(srcMetaA, srcMetaA, hashesA, dstMetaB);

        Assert.True(resB.IsVerified);
        Assert.Equal(ChecksumAlgorithm.Sha256, resB.AlgorithmUsed);
        Assert.Equal(64, resB.ExpectedChecksum!.Length);
        Assert.Equal(64, resB.ActualChecksum!.Length);
        Assert.Equal(hashesA.Sha256Hex, resB.ActualChecksum);

        // End-to-end persistence + 40-column CSV + Comparison check when source omits SHA-256 (MD5 only)
        _server.AddFolder("src-cs", "ChecksumRoot", "root");
        _server.AddFile("cs-md5", "md5only.bin", dataA, "src-cs", omitSha256: true, omitMd5: false);
        _server.AddFile("cs-sha", "shaboth.bin", dataA, "src-cs", omitSha256: false, omitMd5: false);
        _server.AddFolder("dst-cs", "DestCs", "root");

        var secretsDir = Path.Combine(_tempDir, "sec-cs");
        var workDir = Path.Combine(_tempDir, "work-cs");
        var dbPath = Path.Combine(_tempDir, "db-cs.db");
        var csvPath = Path.Combine(_tempDir, "logs-cs.csv");

        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-cs");
        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dst-cs");

        var repo = new SqliteJobRepository(dbPath);
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 100_000_000L, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(sourceClient, destClient, qm, repository: repo);

        var run = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { JobId = "job-cs" });
        Assert.True(run.IsFullyVerified);

        var logs = await repo.QueryLogsAsync("job-cs");
        var md5Log = Assert.Single(logs, l => l.FileName == "md5only.bin");
        Assert.Equal("Md5", md5Log.ChecksumAlgorithm);
        Assert.Equal(32, md5Log.ChecksumValue!.Length);

        var shaLog = Assert.Single(logs, l => l.FileName == "shaboth.bin");
        Assert.Equal("Sha256", shaLog.ChecksumAlgorithm);
        Assert.Equal(64, shaLog.ChecksumValue!.Length);

        await CsvLogExporter.ExportAsync(csvPath, logs);
        var csvLines = await File.ReadAllLinesAsync(csvPath, Encoding.UTF8);
        Assert.Contains("MimeType,ItemCategory,ConfiguredParallelism,EffectiveParallelism,DownloadWaitMs,UploadWaitMs,VerifyWaitMs,AvgVerifyBps,ThrottleCount,PeakTempBytes,ExclusionReason,ComparisonStatus", csvLines[0]);
        var headerCols = csvLines[0].Split(',');
        Assert.Equal(40, headerCols.Length);

        var comp = await JobStructureComparisonService.CompareAsync("job-cs", run.Records, "dst-cs", destClient);
        var md5Comp = Assert.Single(comp.Entries, e => e.SourceName == "md5only.bin");
        Assert.Equal("Md5", md5Comp.ChecksumMethod);
        Assert.Equal(32, md5Comp.DestChecksum!.Length);
    }

    [Fact]
    public async Task ScanCompleteness_All8Categories_Child403CapturedAsScanFailed_AndSupportsAllDrivesSent()
    {
        _server.AddFolder("src-scan", "AllCategoriesRoot", "root");
        _server.AddFolder("sub-ok", "SubOk", "src-scan");
        _server.AddFolder("sub-fail403", "SubForbidden", "src-scan");

        _server.AddFile("f-ok-1", "doc.bin", [1, 2, 3, 4], "src-scan");
        _server.AddFile("f-ok-2", "photo.jpg", [5, 6, 7], "sub-ok");
        _server.AddGoogleDoc("f-gdoc", "SpecDoc", "src-scan");
        _server.AddShortcut("f-short", "ShortcutRef", "f-ok-1", "src-scan");
        _server.AddFile("f-special", "MyMap", [], "src-scan", mimeType: "application/vnd.google-earth.kmz");
        _server.AddRestrictedFile("f-nodl", "Restricted.pdf", [9, 9], "src-scan");
        _server.AddUnknownSizeFile("f-nosize", "UnknownSize.dat", "src-scan");

        _server.AddFolder("dst-scan", "DestScan", "root");

        // Wrap source client so listing 'sub-fail403' throws 403 insufficientPermissions (non-transient)
        var secretsDir = Path.Combine(_tempDir, "sec-scan");
        var (_, _, innerSource, destClient) = await CreateClientsAsync(secretsDir);
        var failingSource = new ChildForbiddenDriveClient(innerSource, "sub-fail403");

        var summary = await new DriveTreeScanner().ScanAsync(failingSource, "src-scan");

        // Check supportsAllDrives parameters in MockGoogleServer request log
        var reqLog = _server.GetRequestLog();
        Assert.Contains(reqLog, r => r.Contains("supportsAllDrives=true", StringComparison.Ordinal));
        Assert.Contains(reqLog, r => r.Contains("includeItemsFromAllDrives=true", StringComparison.Ordinal));

        var breakdown = summary.EffectiveBreakdown;
        Assert.Equal(2, breakdown.FolderCount); // root + sub-ok (sub-fail403 converted to ScanFailed)
        Assert.Equal(1, breakdown.SubfolderCount);
        Assert.Equal(2, breakdown.BinaryFileCount);
        Assert.Equal(1, breakdown.GoogleWorkspaceCount);
        Assert.Equal(1, breakdown.ShortcutCount);
        Assert.Equal(1, breakdown.DownloadRestrictedCount);
        Assert.Equal(1, breakdown.UnknownSizeCount);
        Assert.Equal(1, breakdown.OtherSpecialCount);
        Assert.Equal(1, breakdown.ScanFailedCount);
        Assert.Equal(5, breakdown.OnHoldCount);
        Assert.Equal(6, breakdown.UnsupportedCount);

        var workDir = Path.Combine(_tempDir, "work-scan");
        var dbPath = Path.Combine(_tempDir, "db-scan.db");
        var csvPath = Path.Combine(_tempDir, "scan-logs.csv");
        var repo = new SqliteJobRepository(dbPath);
        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 100_000_000L, disk, safetyMarginBytes: 0);
        var engine = new TransferEngine(failingSource, destClient, qm, repository: repo);

        var destInfo = await new DriveFolderResolver().ResolveFolderAsync(destClient, "dst-scan");
        var run = await engine.ExecuteAndPersistAsync(summary, destInfo, new TransferOptions { JobId = "job-scan-8cat" });

        // Must NEVER report CompleteSuccess when ScanFailed / OnHold items exist
        Assert.False(run.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompletedWithFailures, run.AuditResult!.Outcome);
        Assert.Equal(1, run.AuditResult.FailedCount);
        Assert.Equal(5, run.AuditResult.OnHoldCount);

        var logs = await repo.QueryLogsAsync("job-scan-8cat");
        Assert.Equal(summary.Items.Count, logs.Count);
        Assert.Contains(logs, l => l.SourceId == "sub-fail403" && l.OutcomeState == TransferItemState.Failed && !string.IsNullOrWhiteSpace(l.Message));
        Assert.Contains(logs, l => l.SourceId == "f-special" && l.MimeType == "application/vnd.google-earth.kmz" && !string.IsNullOrWhiteSpace(l.ExclusionReason));

        await CsvLogExporter.ExportAsync(csvPath, logs);
        var csvText = await File.ReadAllTextAsync(csvPath, Encoding.UTF8);
        Assert.Contains("application/vnd.google-earth.kmz", csvText);
        Assert.Contains("SubForbidden", csvText);
    }

    [Fact]
    public async Task ReadOnlyStructureComparison_DetectsAllDiscrepancies_IncludingDuplicateRoot_AndExportsSafeCsv()
    {
        _server.AddFolder("src-comp", "CompareRoot", "root");
        _server.AddFile("c-match", "same.bin", [1, 2, 3, 4], "src-comp");
        _server.AddFile("c-dupname-1", "dup.txt", [10, 20], "src-comp");
        _server.AddFile("c-dupname-2", "dup.txt", [30, 40], "src-comp");
        _server.AddFile("c-rename", "=formula+conflict.txt", [50, 60], "src-comp");
        _server.AddFile("c-missing", "missing.bin", [70, 80], "src-comp");
        _server.AddFile("c-failed", "failed.bin", [90, 91], "src-comp");
        _server.AddFile("c-mismatch", "mismatch.bin", [1, 2, 3, 4], "src-comp");
        _server.AddGoogleDoc("c-hold", "IgnoredDoc", "src-comp");

        _server.AddFolder("dst-comp", "DestComp", "root");

        // Pre-populate destination root AND a duplicate root with same appProperties
        const string jobId = "job-comp";
        var dstJobRoot1 = _server.AddFolder("dst-r1", "CompareRoot", "dst-comp");
        dstJobRoot1.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "src-comp" };
        var dstJobRoot2 = _server.AddFolder("dst-r2", "CompareRoot (Dup)", "dst-comp");
        dstJobRoot2.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "src-comp" };

        var dMatch = _server.AddFile("d-match", "same.bin", [1, 2, 3, 4], "dst-r1");
        dMatch.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "c-match" };

        var dDup1 = _server.AddFile("d-dup1", "dup.txt", [10, 20], "dst-r1");
        dDup1.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "c-dupname-1" };
        var dDup2 = _server.AddFile("d-dup2", "dup.txt", [30, 40], "dst-r1");
        dDup2.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "c-dupname-2" };

        var dRename = _server.AddFile("d-ren", "=formula+conflict (DriveCopy_crenam).txt", [50, 60], "dst-r1");
        dRename.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "c-rename" };

        var dMis = _server.AddFile("d-mis", "mismatch.bin", [9, 9, 9, 9, 9], "dst-r1");
        dMis.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "c-mismatch" };

        var dExtra = _server.AddFile("d-extra", "stray.bin", [1, 1], "dst-r1");

        var secretsDir = Path.Combine(_tempDir, "sec-comp");
        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);
        var summary = await new DriveTreeScanner().ScanAsync(sourceClient, "src-comp");

        var records = summary.Items.Select(i => new TransferItemRecord
        {
            Item = i,
            DestinationId = i.Metadata.Id switch
            {
                "src-comp" => "dst-r1",
                "c-match" => "d-match",
                "c-dupname-1" => "d-dup1",
                "c-dupname-2" => "d-dup2",
                "c-rename" => "d-ren",
                "c-mismatch" => "d-mis",
                _ => null
            },
            DestinationName = i.Metadata.Id == "c-rename" ? dRename.Name : i.Metadata.Name,
            State = i.IsHold ? TransferItemState.OnHold : (i.Metadata.Id == "c-failed" ? TransferItemState.Failed : (i.Metadata.Id == "c-missing" ? TransferItemState.Cancelled : TransferItemState.Verified)),
            HoldReason = i.HoldReason
        }).ToList();

        var reqBefore = _server.GetRequestLog().Count;
        var report = await JobStructureComparisonService.CompareAsync(jobId, records, "dst-comp", destClient);
        var compareReqs = _server.GetRequestLog().Skip(reqBefore).ToList();

        // Strictly read-only HTTP requests (GET only)
        Assert.NotEmpty(compareReqs);
        Assert.All(compareReqs, r => Assert.StartsWith("GET ", r, StringComparison.Ordinal));

        Assert.False(report.IsStructureFullyMatched);
        Assert.Equal(3, report.MatchedCount); // c-match, c-dupname-1, c-dupname-2
        Assert.Equal(1, report.RenamedCount); // c-rename
        Assert.Equal(1, report.MissingCount); // c-missing
        Assert.Equal(1, report.FailedCount); // c-failed
        Assert.Equal(1, report.MismatchCount); // c-mismatch
        Assert.Equal(1, report.ExcludedCount); // c-hold
        Assert.True(report.DuplicateOrExtraCount >= 2); // duplicate root + d-extra

        var csvPath = Path.Combine(_tempDir, "comparison.csv");
        await ComparisonCsvExporter.ExportAsync(csvPath, report);
        var bytes = await File.ReadAllBytesAsync(csvPath);
        // UTF-8 BOM check
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = Encoding.UTF8.GetString(bytes);
        // CSV formula injection neutralized ('=...)
        Assert.Contains("'=formula+conflict.txt", text);
    }

    [Fact]
    public async Task ApiThrottling_AdaptsConcurrencyDownAndRecovers_AndInlineUncertainUploadRecoversWithoutDuplicate()
    {
        // Part A: AdaptiveConcurrencyController + 429 Retry-After burst under 10/10/10
        _server.AddFolder("src-429", "ThrottleRoot", "root");
        for (var i = 0; i < 16; i++)
        {
            _server.AddFile($"t429-{i:D2}", $"f_{i:D2}.bin", new byte[16_384], "src-429");
        }

        _server.AddFolder("dst-429", "Dest429", "root");

        var secretsDirA = Path.Combine(_tempDir, "sec-429");
        var storeA = new DpapiSecretStore(secretsDirA);
        var oauthA = new GoogleOAuthService(storeA, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfgA = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");
        _server.NextAuthUserEmail = "src@example.com";
        await oauthA.AuthenticateAsync(AccountRole.Source, cfgA);
        _server.NextAuthUserEmail = "dst@example.com";
        await oauthA.AuthenticateAsync(AccountRole.Destination, cfgA);

        var sharedCoordinator = new SharedRateLimitCoordinator();
        using var httpA = GoogleDriveApiClient.CreateDefaultHttpClient(
            new RetryPolicyOptions { MaxRetries = 5, BaseDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(50) },
            sharedCoordinator);
        var srcA = new GoogleDriveApiClient(AccountRole.Source, oauthA, httpA, _server.DriveEndpoints, cfgA);
        var dstA = new GoogleDriveApiClient(AccountRole.Destination, oauthA, httpA, _server.DriveEndpoints, cfgA);

        var summaryA = await new DriveTreeScanner().ScanAsync(srcA, "src-429");
        var destInfoA = await new DriveFolderResolver().ResolveFolderAsync(dstA, "dst-429");

        // Enqueue 4 x 429 rate-limit failures during upload phase
        for (var i = 0; i < 4; i++)
        {
            _server.EnqueueFailure(new MockGoogleServer.InjectedHttpFailure(
                HttpStatusCode.TooManyRequests,
                "rateLimitExceeded",
                RetryAfterDelta: TimeSpan.FromMilliseconds(25),
                PathPrefix: "/upload/"));
        }

        var workDirA = Path.Combine(_tempDir, "work-429");
        var dbPathA = Path.Combine(_tempDir, "db-429.db");
        var repoA = new SqliteJobRepository(dbPathA);
        var diskA = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var qmA = new TempQuotaManager(workDirA, 100_000_000L, diskA, safetyMarginBytes: 0);

        using var controller = new AdaptiveConcurrencyController(10, 10, 10, sharedCoordinator);
        var engineA = new TransferEngine(srcA, dstA, qmA, repository: repoA, concurrencyController: controller);

        var sawThrottleInSnapshot = false;
        var progressA = new SynchronousProgress<TransferProgressSnapshot>(s =>
        {
            if (s.IsRateLimitThrottling || s.ThrottleEventCount > 0)
            {
                sawThrottleInSnapshot = true;
            }
        });

        var runA = await engineA.ExecuteAndPersistAsync(
            summaryA,
            destInfoA,
            new TransferOptions
            {
                JobId = "job-429",
                MaxParallelism = 10,
                DownloadParallelism = 10,
                UploadParallelism = 10,
                VerifyParallelism = 10
            },
            progressA);

        Assert.True(runA.IsFullyVerified);
        Assert.True(sawThrottleInSnapshot || controller.ThrottleEventCount > 0);
        Assert.True(controller.ThrottleEventCount >= 4);
        // Should recover back toward 10 after consecutive successes
        Assert.True(controller.EffectiveUploadLimit >= 2);

        // Part B: Inline Uncertain Upload Recovery (EnableInlineUncertainUploadRecovery = true)
        _server.AddFolder("src-unc", "InlineRecoverRoot", "root");
        var uncPayload = new byte[48_000];
        new Random(77).NextBytes(uncPayload);
        _server.AddFile("u-inline", "inline_recover.bin", uncPayload, "src-unc");
        _server.AddFolder("dst-unc", "DestUnc", "root");

        var secretsDirB = Path.Combine(_tempDir, "sec-unc-inline");
        var (_, _, srcB, dstB) = await CreateClientsAsync(secretsDirB, maxRetries: 0);
        var summaryB = await new DriveTreeScanner().ScanAsync(srcB, "src-unc");
        var destInfoB = await new DriveFolderResolver().ResolveFolderAsync(dstB, "dst-unc");

        var qmB = new TempQuotaManager(Path.Combine(_tempDir, "work-unc-inline"), 50_000_000L, diskA, safetyMarginBytes: 0);
        var repoB = new SqliteJobRepository(Path.Combine(_tempDir, "db-unc-inline.db"));
        var engineB = new TransferEngine(srcB, dstB, qmB, secretStore: new DpapiSecretStore(secretsDirB), repository: repoB);

        _server.DropFinalUploadResponseAfterCommitOnce = true;
        var runB = await engineB.ExecuteAndPersistAsync(
            summaryB,
            destInfoB,
            new TransferOptions { JobId = "job-unc-inline", EnableInlineUncertainUploadRecovery = true });

        Assert.True(runB.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, runB.AuditResult!.Outcome);
        var destCopies = _server.GetAllStoredFiles().Where(f => f.Name == "inline_recover.bin" && f.Id.StartsWith("dest-file-", StringComparison.Ordinal)).ToList();
        Assert.Single(destCopies);
        Assert.Equal(uncPayload, destCopies[0].Content);
    }

    [Fact]
    public async Task NineStateCrashRecovery_RestoresAndCompletesAllStates_WithZeroDuplicatesAndCleanTemp()
    {
        const string jobId = "job-9state-crash";
        _server.AddFolder("src-9", "NineStateRoot", "root");
        _server.AddFolder("src-9-sub", "Sub9", "src-9");
        _server.AddFolder("dst-9", "Dest9", "root");

        var dstRoot = _server.AddFolder("dst-9-root", "NineStateRoot", "dst-9");
        dstRoot.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "src-9" };
        var dstSub = _server.AddFolder("dst-9-sub", "Sub9", "dst-9-root");
        dstSub.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "src-9-sub" };

        var workDir = Path.Combine(_tempDir, "work-9state");
        Directory.CreateDirectory(workDir);
        var secretsDir = Path.Combine(_tempDir, "sec-9state");
        var dbPath = Path.Combine(_tempDir, "db-9state.db");

        var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
        var qm = new TempQuotaManager(workDir, 100_000_000L, disk, safetyMarginBytes: 0);
        var secretStore = new DpapiSecretStore(secretsDir);
        var repo = new SqliteJobRepository(dbPath);
        var (_, _, sourceClient, destClient) = await CreateClientsAsync(secretsDir);

        // 7 file scenarios covering all interrupted binary states + 2 verified folders = 9 distinct recovery states
        var payloads = Enumerable.Range(0, 7).Select(i =>
        {
            var b = new byte[32_768 + i * 1024];
            new Random(900 + i).NextBytes(b);
            return b;
        }).ToArray();

        for (var i = 0; i < 7; i++)
        {
            _server.AddFile($"s9-f{i}", $"state_{i}.bin", payloads[i], i % 2 == 0 ? "src-9" : "src-9-sub");
        }

        // State A: Already verified destination file (must not duplicate)
        var dVerified = _server.AddFile("d9-verified", "state_0.bin", payloads[0], "dst-9-root");
        dVerified.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "s9-f0" };

        // State B: Uploaded to server before crash (State=InProgress in DB, pending verify)
        var dPreUploaded = _server.AddFile("d9-preup", "state_1.bin", payloads[1], "dst-9-sub");
        dPreUploaded.AppProperties = new Dictionary<string, string> { ["dc_job"] = jobId, ["dc_src"] = "s9-f1" };

        // State C: Partial .tmp (12 KB mismatch) on disk for s9-f2 -> must delete and re-download
        var partialTmpPath = qm.BuildSafeTempFilePath(jobId, "s9-f2");
        await File.WriteAllBytesAsync(partialTmpPath, new byte[12_000]);

        // State D: Complete valid .tmp on disk for s9-f3 -> must reuse without re-download
        var validTmpPath = qm.BuildSafeTempFilePath(jobId, "s9-f3");
        await File.WriteAllBytesAsync(validTmpPath, payloads[3]);

        // State E: Partial upload session URI saved in DPAPI secret for s9-f4 (committed 0 bytes or partial)
        var sessionUri = await destClient.InitiateResumableUploadAsync(
            "state_4.bin",
            "dst-9-root",
            "application/octet-stream",
            payloads[4].Length,
            DriveAppPropertiesHelper.CreateForFile(jobId, "s9-f4", _server.GetStoredFile("s9-f4")!.ModifiedTime));
        var sessionKey = TransferEngine.BuildUploadSessionSecretKey(jobId, "s9-f4");
        await secretStore.SaveSecretAsync(sessionKey, sessionUri.AbsoluteUri);
        var validTmp4 = qm.BuildSafeTempFilePath(jobId, "s9-f4");
        await File.WriteAllBytesAsync(validTmp4, payloads[4]);

        // State F: Failed retryable item s9-f5
        // State G: Pending item s9-f6

        var now = DateTimeOffset.UtcNow;
        var items = new List<PersistedJobItemRecord>
        {
            MakeItem(jobId, "src-9", "root", "NineStateRoot", "NineStateRoot", DriveFileMetadata.FolderMimeType, ItemTransferKind.Folder, 0, null, null, null, null, "dst-9-root", "NineStateRoot", TransferItemState.Verified, null, null, now),
            MakeItem(jobId, "src-9-sub", "src-9", "NineStateRoot/Sub9", "Sub9", DriveFileMetadata.FolderMimeType, ItemTransferKind.Folder, 1, null, null, null, null, "dst-9-sub", "Sub9", TransferItemState.Verified, null, null, now)
        };

        for (var i = 0; i < 7; i++)
        {
            var meta = _server.GetStoredFile($"s9-f{i}")!;
            var sha = Convert.ToHexStringLower(SHA256.HashData(payloads[i]));
            var md5 = Convert.ToHexStringLower(MD5.HashData(payloads[i]));
            var parentId = i % 2 == 0 ? "src-9" : "src-9-sub";
            var relPath = i % 2 == 0 ? $"NineStateRoot/state_{i}.bin" : $"NineStateRoot/Sub9/state_{i}.bin";

            var state = i switch
            {
                0 => TransferItemState.Verified,
                5 => TransferItemState.Failed,
                6 => TransferItemState.Pending,
                _ => TransferItemState.InProgress
            };

            string? destId = i == 0 ? "d9-verified" : null;
            string? tmpPath = i switch
            {
                2 => partialTmpPath,
                3 => validTmpPath,
                4 => validTmp4,
                _ => null
            };
            string? sessKey = i == 4 ? sessionKey : null;

            items.Add(MakeItem(jobId, $"s9-f{i}", parentId, relPath, $"state_{i}.bin", "application/octet-stream", ItemTransferKind.BinaryFile, i % 2 == 0 ? 1 : 2, payloads[i].Length, meta.ModifiedTime, sha, md5, destId, $"state_{i}.bin", state, tmpPath, sessKey, now));
        }

        await repo.CreateJobWithItemsAsync(
            new PersistedJobRecord(jobId, "src-9", "NineStateRoot", "NineStateRoot", "dst-9", "Dest9", "Dest9", workDir, 100_000_000L, 5, OversizeFilePolicy.Hold, DestinationConflictPolicy.CreateDistinctName, JobStatus.Running, now.AddMinutes(-3), now, 5, 5, 5),
            items);

        var reqBefore = _server.GetRequestLog().Count;
        var engine = new TransferEngine(sourceClient, destClient, qm, secretStore: secretStore, repository: repo);
        var resumed = await engine.ResumeJobAsync(jobId);
        var reqAfter = _server.GetRequestLog().Skip(reqBefore).ToList();

        Assert.True(resumed.IsFullyVerified);
        Assert.Equal(JobCompletionOutcome.CompleteSuccess, resumed.AuditResult!.Outcome);
        Assert.Equal(2, resumed.AuditResult.FoldersVerified);
        Assert.Equal(7, resumed.AuditResult.FilesVerified);

        // Zero folder creations & zero re-downloads of valid temp files s9-f3, s9-f4 (only verify/download of s9-f2, s9-f5, s9-f6)
        Assert.DoesNotContain(reqAfter, r => r.StartsWith("POST /drive/v3/files", StringComparison.Ordinal));
        Assert.DoesNotContain(reqAfter, r => r.Contains("/drive/v3/files/s9-f3?alt=media", StringComparison.Ordinal));
        Assert.DoesNotContain(reqAfter, r => r.Contains("/drive/v3/files/s9-f4?alt=media", StringComparison.Ordinal));
        Assert.False(await secretStore.ExistsAsync(sessionKey));
        Assert.Empty(Directory.GetFiles(workDir, "*.tmp"));
    }

    private static PersistedJobItemRecord MakeItem(
        string jobId, string srcId, string parentId, string relPath, string name, string mime, ItemTransferKind kind,
        int depth, long? size, DateTimeOffset? mod, string? sha, string? md5, string? destId, string? destName,
        TransferItemState state, string? tmpPath, string? sessKey, DateTimeOffset now) =>
        new(jobId, srcId, parentId, relPath, name, mime, kind, depth, size, mod, sha, md5, destId, destName, state,
            null, null, sha, md5, sha, kind == ItemTransferKind.BinaryFile ? ChecksumAlgorithm.Sha256 : null, 0, tmpPath, sessKey, now);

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

    private sealed class ChildForbiddenDriveClient(IGoogleDriveClient inner, string forbiddenFolderId) : IGoogleDriveClient
    {
        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken ct = default) => inner.GetAboutAsync(ct);
        public Task<DriveFileMetadata> GetFileMetadataAsync(string id, CancellationToken ct = default) => inner.GetFileMetadataAsync(id, ct);
        public Task<DriveFileListPage> ListFilesPageAsync(string q, string? t = null, int s = 100, CancellationToken ct = default)
        {
            if (q.Contains($"'{forbiddenFolderId}'", StringComparison.Ordinal))
            {
                throw new DriveApiException("Forbidden child folder", HttpStatusCode.Forbidden, "insufficientPermissions", isPermanent: true);
            }

            return inner.ListFilesPageAsync(q, t, s, ct);
        }

        public Task<DriveFileMetadata> CreateFolderAsync(string n, string p, IReadOnlyDictionary<string, string>? a = null, CancellationToken ct = default) => inner.CreateFolderAsync(n, p, a, ct);
        public Task DownloadToStreamAsync(string id, Stream d, long? rs = null, long? re = null, IProgress<long>? p = null, CancellationToken ct = default) => inner.DownloadToStreamAsync(id, d, rs, re, p, ct);
        public Task<Uri> InitiateResumableUploadAsync(string n, string p, string m, long ts, IReadOnlyDictionary<string, string>? a = null, CancellationToken ct = default) => inner.InitiateResumableUploadAsync(n, p, m, ts, a, ct);
        public Task<ResumableUploadStatus> UploadChunkAsync(Uri u, ReadOnlyMemory<byte> c, long o, long ts, CancellationToken ct = default) => inner.UploadChunkAsync(u, c, o, ts, ct);
        public Task<ResumableUploadStatus> UploadChunkStreamAsync(Uri u, Func<Stream> f, long o, int l, long ts, IProgress<long>? p = null, CancellationToken ct = default) => inner.UploadChunkStreamAsync(u, f, o, l, ts, p, ct);
        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri u, long ts, CancellationToken ct = default) => inner.QueryUploadSessionAsync(u, ts, ct);
    }

    private sealed class InstrumentedStageDriveClient : IGoogleDriveClient
    {
        private readonly Dictionary<string, DriveFileMetadata> _sourceFiles = new();
        private readonly ConcurrentDictionary<string, DriveFileMetadata> _destFiles = new();
        private readonly byte[] _templateBytes;
        private readonly string _sha256;
        private readonly string _md5;
        private readonly int _dlDelayMs;
        private readonly int _ulDelayMs;
        private readonly int _verDelayMs;
        private readonly Action? _onVerifyCheckTempFiles;

        private int _activeDl;
        private int _maxDl;
        private int _activeUl;
        private int _maxUl;
        private int _activeVer;
        private int _maxVer;
        private int _destCounter;

        public int MaxConcurrentDownloads => _maxDl;
        public int MaxConcurrentUploads => _maxUl;
        public int MaxConcurrentVerifies => _maxVer;

        public InstrumentedStageDriveClient(
            int fileCount,
            int fileSizeBytes,
            int dlDelayMs,
            int ulDelayMs,
            int verDelayMs,
            Action? onVerifyCheckTempFiles = null)
        {
            _dlDelayMs = dlDelayMs;
            _ulDelayMs = ulDelayMs;
            _verDelayMs = verDelayMs;
            _onVerifyCheckTempFiles = onVerifyCheckTempFiles;

            _templateBytes = new byte[fileSizeBytes];
            new Random(42).NextBytes(_templateBytes);
            _sha256 = Convert.ToHexStringLower(SHA256.HashData(_templateBytes));
            _md5 = Convert.ToHexStringLower(MD5.HashData(_templateBytes));

            for (var i = 0; i < fileCount; i++)
            {
                var id = $"inst-f-{i:D3}";
                _sourceFiles[id] = new DriveFileMetadata
                {
                    Id = id,
                    Name = $"file_{i:D3}.bin",
                    MimeType = "application/octet-stream",
                    Parents = ["src-root"],
                    Size = fileSizeBytes,
                    Sha256Checksum = _sha256,
                    Md5Checksum = _md5,
                    ModifiedTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    Capabilities = new DriveCapabilities(true, true)
                };
            }
        }

        public Task<DriveAboutInfo> GetAboutAsync(CancellationToken ct = default) => Task.FromResult(new DriveAboutInfo("Inst", "inst@example.com"));

        public async Task<DriveFileMetadata> GetFileMetadataAsync(string fileId, CancellationToken ct = default)
        {
            if (fileId == "src-root")
            {
                return new DriveFileMetadata { Id = "src-root", Name = "InstRoot", MimeType = DriveFileMetadata.FolderMimeType, Parents = [] };
            }

            if (fileId == "dest-root")
            {
                return new DriveFileMetadata { Id = "dest-root", Name = "Dest", MimeType = DriveFileMetadata.FolderMimeType, Parents = [] };
            }

            if (_sourceFiles.TryGetValue(fileId, out var src))
            {
                return src;
            }

            if (_destFiles.TryGetValue(fileId, out var dst))
            {
                var cur = Interlocked.Increment(ref _activeVer);
                UpdateMax(ref _maxVer, cur);
                try
                {
                    _onVerifyCheckTempFiles?.Invoke();
                    await Task.Delay(_verDelayMs, ct).ConfigureAwait(false);
                    return dst;
                }
                finally
                {
                    Interlocked.Decrement(ref _activeVer);
                }
            }

            throw new DriveApiException("Not found", HttpStatusCode.NotFound);
        }

        public Task<DriveFileListPage> ListFilesPageAsync(string q, string? t = null, int s = 100, CancellationToken ct = default)
        {
            if (q.Contains("'src-root' in parents", StringComparison.Ordinal))
            {
                return Task.FromResult(new DriveFileListPage(_sourceFiles.Values.ToList(), null));
            }

            return Task.FromResult(new DriveFileListPage([], null));
        }

        public Task<DriveFileMetadata> CreateFolderAsync(string n, string p, IReadOnlyDictionary<string, string>? a = null, CancellationToken ct = default) =>
            Task.FromResult(new DriveFileMetadata { Id = $"dest-dir-{Interlocked.Increment(ref _destCounter)}", Name = n, MimeType = DriveFileMetadata.FolderMimeType, Parents = [p], AppProperties = a });

        public async Task DownloadToStreamAsync(string fileId, Stream destination, long? rs = null, long? re = null, IProgress<long>? p = null, CancellationToken ct = default)
        {
            var cur = Interlocked.Increment(ref _activeDl);
            UpdateMax(ref _maxDl, cur);
            try
            {
                await Task.Delay(_dlDelayMs, ct).ConfigureAwait(false);
                await destination.WriteAsync(_templateBytes, ct).ConfigureAwait(false);
                p?.Report(_templateBytes.Length);
            }
            finally
            {
                Interlocked.Decrement(ref _activeDl);
            }
        }

        public Task<Uri> InitiateResumableUploadAsync(string n, string p, string m, long ts, IReadOnlyDictionary<string, string>? a = null, CancellationToken ct = default)
        {
            var id = Interlocked.Increment(ref _destCounter);
            return Task.FromResult(new Uri($"http://127.0.0.1/inst/upload/{id}?name={Uri.EscapeDataString(n)}&parent={Uri.EscapeDataString(p)}"));
        }

        public Task<ResumableUploadStatus> UploadChunkAsync(Uri u, ReadOnlyMemory<byte> c, long o, long ts, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async Task<ResumableUploadStatus> UploadChunkStreamAsync(Uri sessionUri, Func<Stream> openStreamFunc, long offset, int length, long totalSize, IProgress<long>? bytesSentProgress = null, CancellationToken ct = default)
        {
            var cur = Interlocked.Increment(ref _activeUl);
            UpdateMax(ref _maxUl, cur);
            try
            {
                await Task.Delay(_ulDelayMs, ct).ConfigureAwait(false);
                await using var s = openStreamFunc();
                var buf = new byte[length];
                s.Seek(offset, SeekOrigin.Begin);
                _ = await s.ReadAsync(buf, ct).ConfigureAwait(false);
                bytesSentProgress?.Report(length);

                var destId = $"inst-dst-{Interlocked.Increment(ref _destCounter)}";
                // Omit checksum on 200 OK return so Stage 3 explicitly invokes GetFileMetadataAsync(destId) for verifiable Stage 3 concurrency measurement
                var partialMeta = new DriveFileMetadata { Id = destId, Name = "uploaded.bin", MimeType = "application/octet-stream" };
                _destFiles[destId] = new DriveFileMetadata
                {
                    Id = destId,
                    Name = "uploaded.bin",
                    MimeType = "application/octet-stream",
                    Size = totalSize,
                    Sha256Checksum = _sha256,
                    Md5Checksum = _md5
                };
                return new ResumableUploadStatus(true, totalSize, partialMeta);
            }
            finally
            {
                Interlocked.Decrement(ref _activeUl);
            }
        }

        public Task<ResumableUploadStatus> QueryUploadSessionAsync(Uri u, long ts, CancellationToken ct = default) =>
            throw new NotSupportedException();

        private static void UpdateMax(ref int target, int candidate)
        {
            int cur;
            do
            {
                cur = Volatile.Read(ref target);
                if (candidate <= cur) return;
            }
            while (Interlocked.CompareExchange(ref target, candidate, cur) != cur);
        }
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

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

[Collection("WpfApplication")]
public sealed class V115WpfUiAndThemeTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyV115WpfTests", Guid.NewGuid().ToString("N"));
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
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveWpf10_10_10_WithLiveThemeSwitching_NeverThrowsCrossThread_AndCompletesCleanly()
    {
        _server.AddFolder("src-wpf10", "Wpf10Root", "root");
        for (var i = 0; i < 80; i++)
        {
            _server.AddFile($"w10-{i:D3}", $"pic_{i:D3}.jpg", Encoding.UTF8.GetBytes($"wpf10-{i:D4}"), "src-wpf10");
        }

        _server.AddFolder("dst-wpf10", "DestWpf10", "root");

        await RunAsyncInSharedSta(async uiDispatcher =>
        {
            var settingsSvc = new AppSettingsService(Path.Combine(_tempDir, "wpf10-ui.json"));
            var themeSvc = new ThemeService(settingsSvc, new FixedThemeDetector(false));
            themeSvc.Initialize();

            var store = new DpapiSecretStore(Path.Combine(_tempDir, "sec-wpf10"));
            var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
            var dialog = new StubDialogService { ConfigToReturn = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret") };
            var disk = new TestDiskSpaceProvider(50_000_000_000L, clusterSizeBytes: 1);
            var repo = new SqliteJobRepository(Path.Combine(_tempDir, "db-wpf10.db"));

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
                uiDispatcher: uiDispatcher,
                settingsService: settingsSvc);

            vm.TempFolderPath = Path.Combine(_tempDir, "work-wpf10");
            vm.MaxQuotaGbText = "1";
            vm.DownloadParallelismText = "10";
            vm.UploadParallelismText = "10";
            vm.VerifyParallelismText = "10";

            await ((AsyncRelayCommand)vm.ConfigureOAuthCommand).ExecuteAsync();
            _server.NextAuthUserEmail = "src@example.com";
            await ((AsyncRelayCommand)vm.AuthenticateSourceCommand).ExecuteAsync();
            _server.NextAuthUserEmail = "dst@example.com";
            await ((AsyncRelayCommand)vm.AuthenticateDestCommand).ExecuteAsync();

            var window = new MainWindow(vm, autoInitialize: false)
            {
                ShowActivated = false,
                Width = 1040,
                Height = 760
            };

            var crossThreadErrors = new ConcurrentQueue<string>();
            _ = CollectionViewSource.GetDefaultView(vm.ActiveTransfers);
            ((INotifyCollectionChanged)vm.ActiveTransfers).CollectionChanged += (_, args) =>
            {
                if (!uiDispatcher.CheckAccess())
                {
                    crossThreadErrors.Enqueue($"CollectionChanged off UI thread: {args.Action}");
                }
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                PumpDispatcher();

                vm.SourceFolderInput = "src-wpf10";
                await ((AsyncRelayCommand)vm.ResolveSourceFolderCommand).ExecuteAsync();
                vm.DestFolderInput = "dst-wpf10";
                await ((AsyncRelayCommand)vm.ResolveDestFolderCommand).ExecuteAsync();

                await ((AsyncRelayCommand)vm.ScanCommand).ExecuteAsync();

                var runTask = ((AsyncRelayCommand)vm.StartCommand).ExecuteAsync();
                await Task.Delay(30);
                vm.SetDarkThemeCommand.Execute(null);
                await Task.Delay(30);
                vm.SetLightThemeCommand.Execute(null);
                await runTask;
                PumpDispatcher();

                Assert.Empty(crossThreadErrors);
                Assert.Equal(100.0, vm.OverallProgressPercent);
                Assert.Equal("81", vm.VerifiedCountText);
                Assert.Equal("0 B", vm.TempUsedText);
                Assert.Empty(vm.ActiveTransfers);

                // Verify CompareStructureCommand opens StructureComparisonWindow cleanly
                Assert.True(vm.CompareStructureCommand.CanExecute(null));
                await ((AsyncRelayCommand)vm.CompareStructureCommand).ExecuteAsync();
                Assert.NotNull(dialog.LastComparisonVm);
                Assert.True(dialog.LastComparisonVm!.Report.IsStructureFullyMatched);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public async Task MainWindow_PreStartConfirmWindow_StructureComparisonWindow_RenderCleanlyInLightAndDark()
    {
        await RunAsyncInSharedSta(uiDispatcher =>
        {
            var settingsSvc = new AppSettingsService(Path.Combine(_tempDir, "render-ui.json"));
            var themeSvc = new ThemeService(settingsSvc, new FixedThemeDetector(false));
            themeSvc.Initialize();

            foreach (var dark in new[] { false, true })
            {
                themeSvc.SetThemeMode(dark ? AppThemeMode.Dark : AppThemeMode.Light);
                var expectedBg = dark ? Color.FromRgb(0x18, 0x1B, 0x20) : Color.FromRgb(0xF3, 0xF6, 0xFA);

                var store = new DpapiSecretStore(Path.Combine(_tempDir, $"sec-render-{dark}"));
                var vm = new MainViewModel(
                    store,
                    new GoogleOAuthService(store),
                    new StubDialogService(),
                    new TestDiskSpaceProvider(50_000_000_000L),
                    _server.DriveEndpoints,
                    new HttpClient(),
                    new SqliteJobRepository(Path.Combine(_tempDir, $"db-render-{dark}.db")),
                    themeSvc,
                    new AppInfoProvider(typeof(MainViewModel).Assembly),
                    uiDispatcher: uiDispatcher,
                    settingsService: settingsSvc);

                foreach (var w in new double[] { 860, 1040 })
                {
                    var mainWin = new MainWindow(vm, autoInitialize: false) { ShowActivated = false, Width = w, Height = 760 };
                    mainWin.Show();
                    mainWin.UpdateLayout();
                    PumpDispatcher();
                    Assert.Equal(expectedBg, ((SolidColorBrush)mainWin.Background).Color);
                    mainWin.Close();
                    PumpDispatcher();
                }

                var preWin = new PreStartConfirmWindow(new PreStartConfirmViewModel(
                    "src@example.com", "dst@example.com", "Src", "Dst", "Dst/Src", "1/2/0", "1 MB", "20 GB",
                    new DurationEstimateResult(true, TimeSpan.FromMinutes(45), true),
                    "ダウンロード 5 / アップロード 10 / ベリファイ 3"))
                { ShowActivated = false };
                preWin.Show();
                preWin.UpdateLayout();
                PumpDispatcher();
                Assert.Equal(expectedBg, ((SolidColorBrush)preWin.Background).Color);
                preWin.Close();
                PumpDispatcher();

                var compReport = new StructureComparisonReport("j1", DateTimeOffset.UtcNow, 1, 1, 100, 0, 0, 1, 1, 100, 2, 0, 0, 0, 0, 0, 0, []);
                var compWin = new StructureComparisonWindow(new StructureComparisonViewModel(new StubDialogService(), compReport))
                { ShowActivated = false };
                compWin.Show();
                compWin.UpdateLayout();
                PumpDispatcher();
                Assert.Equal(expectedBg, ((SolidColorBrush)compWin.Background).Color);
                compWin.Close();
                PumpDispatcher();
            }

            return Task.CompletedTask;
        });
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
                { IsBackground = true };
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

    private sealed class FixedThemeDetector(bool isDark) : ISystemThemeDetector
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
        public StructureComparisonViewModel? LastComparisonVm { get; private set; }
        public void ShowError(string message) { }
        public void ShowInfo(string message) { }
        public void ShowWarning(string message) { }
        public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig) => ConfigToReturn;
        public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) => null;
        public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel) => true;
        public void ShowLogViewerDialog(LogViewerViewModel viewModel) { }
        public void ShowStructureComparisonDialog(StructureComparisonViewModel viewModel) => LastComparisonVm = viewModel;
        public void ShowUserManualDialog(UserManualViewModel viewModel) { }
        public void ShowAboutDialog(AboutViewModel viewModel) { }
        public string? SelectLocalFolder(string? initialPath) => null;
        public string? SelectOpenFile(string filter) => null;
        public string? SelectSaveFile(string filter, string defaultFileName) => null;
    }
}
