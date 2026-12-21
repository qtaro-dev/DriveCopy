using System.Globalization;
using System.Text;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Core.Transfer;
using DriveCopy.Core.Verification;
using Microsoft.Data.Sqlite;

namespace DriveCopy.Core.Persistence;

/// <summary>
/// Transactional SQLite persistence for copy jobs, item states, and audit transfer logs.
/// Secrets (tokens and resumable upload session URIs) are strictly excluded from SQLite and stored
/// separately in DPAPI-encrypted <see cref="ISecretStore"/>.
/// </summary>
public sealed class SqliteJobRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _initialized;

    public SqliteJobRepository(string? databasePath = null)
    {
        DatabasePath = Path.GetFullPath(databasePath ?? GetDefaultDatabasePath());
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
    }

    public string DatabasePath { get; }

    public static string GetDefaultDatabasePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DriveCopy", "drivecopy.db");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var dir = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken, includeWalPragma: true).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE IF NOT EXISTS jobs (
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
                    updated_at_utc TEXT NOT NULL,
                    download_parallelism INTEGER NULL,
                    upload_parallelism INTEGER NULL,
                    verify_parallelism INTEGER NULL
                );

                CREATE TABLE IF NOT EXISTS job_items (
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
                    PRIMARY KEY (job_id, source_id),
                    FOREIGN KEY (job_id) REFERENCES jobs(job_id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS transfer_logs (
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
                    message TEXT NULL,
                    download_started_utc TEXT NULL,
                    download_ended_utc TEXT NULL,
                    download_duration_ms REAL NULL,
                    avg_download_bps REAL NULL,
                    upload_started_utc TEXT NULL,
                    upload_ended_utc TEXT NULL,
                    upload_duration_ms REAL NULL,
                    avg_upload_bps REAL NULL,
                    verify_started_utc TEXT NULL,
                    verify_ended_utc TEXT NULL,
                    verify_duration_ms REAL NULL,
                    total_duration_ms REAL NULL,
                    wait_duration_ms REAL NULL,
                    mime_type TEXT NULL,
                    item_category TEXT NULL,
                    configured_parallelism TEXT NULL,
                    effective_parallelism TEXT NULL,
                    download_wait_ms REAL NULL,
                    upload_wait_ms REAL NULL,
                    verify_wait_ms REAL NULL,
                    avg_verify_bps REAL NULL,
                    throttle_count INTEGER NULL,
                    peak_temp_bytes INTEGER NULL,
                    exclusion_reason TEXT NULL,
                    comparison_status TEXT NULL,
                    FOREIGN KEY (job_id) REFERENCES jobs(job_id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_job_items_job_state ON job_items(job_id, state);
                CREATE INDEX IF NOT EXISTS idx_transfer_logs_job_time ON transfer_logs(job_id, log_id DESC);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await EnsureJobsColumnsMigratedAsync(conn, cancellationToken).ConfigureAwait(false);
            await EnsureTransferLogColumnsMigratedAsync(conn, cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task CreateJobWithItemsAsync(
        PersistedJobRecord job,
        IEnumerable<PersistedJobItemRecord> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(items);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await using (var jobCmd = conn.CreateCommand())
                {
                    jobCmd.Transaction = tx;
                    jobCmd.CommandText =
                        """
                        INSERT INTO jobs (
                            job_id, source_folder_id, source_folder_name, source_folder_path,
                            dest_parent_id, dest_folder_name, dest_folder_path,
                            temp_dir, max_quota_bytes, max_parallelism, oversize_policy, conflict_policy,
                            status, created_at_utc, updated_at_utc,
                            download_parallelism, upload_parallelism, verify_parallelism
                        ) VALUES (
                            $job_id, $src_id, $src_name, $src_path,
                            $dst_id, $dst_name, $dst_path,
                            $temp_dir, $quota, $parallel, $oversize, $conflict,
                            $status, $created, $updated,
                            $dl_parallel, $ul_parallel, $ver_parallel
                        )
                        ON CONFLICT(job_id) DO UPDATE SET
                            status = excluded.status,
                            temp_dir = excluded.temp_dir,
                            max_quota_bytes = excluded.max_quota_bytes,
                            max_parallelism = excluded.max_parallelism,
                            oversize_policy = excluded.oversize_policy,
                            conflict_policy = excluded.conflict_policy,
                            updated_at_utc = excluded.updated_at_utc,
                            download_parallelism = excluded.download_parallelism,
                            upload_parallelism = excluded.upload_parallelism,
                            verify_parallelism = excluded.verify_parallelism;
                        """;
                    jobCmd.Parameters.AddWithValue("$job_id", job.JobId);
                    jobCmd.Parameters.AddWithValue("$src_id", job.SourceFolderId);
                    jobCmd.Parameters.AddWithValue("$src_name", job.SourceFolderName);
                    jobCmd.Parameters.AddWithValue("$src_path", job.SourceFolderPath);
                    jobCmd.Parameters.AddWithValue("$dst_id", job.DestParentId);
                    jobCmd.Parameters.AddWithValue("$dst_name", job.DestFolderName);
                    jobCmd.Parameters.AddWithValue("$dst_path", job.DestFolderPath);
                    jobCmd.Parameters.AddWithValue("$temp_dir", job.TempDir);
                    jobCmd.Parameters.AddWithValue("$quota", job.MaxQuotaBytes);
                    jobCmd.Parameters.AddWithValue("$parallel", job.MaxParallelism);
                    jobCmd.Parameters.AddWithValue("$oversize", (int)job.OversizePolicy);
                    jobCmd.Parameters.AddWithValue("$conflict", (int)job.ConflictPolicy);
                    jobCmd.Parameters.AddWithValue("$status", (int)job.Status);
                    jobCmd.Parameters.AddWithValue("$created", job.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                    jobCmd.Parameters.AddWithValue("$updated", job.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                    jobCmd.Parameters.AddWithValue("$dl_parallel", (object?)job.DownloadParallelism ?? DBNull.Value);
                    jobCmd.Parameters.AddWithValue("$ul_parallel", (object?)job.UploadParallelism ?? DBNull.Value);
                    jobCmd.Parameters.AddWithValue("$ver_parallel", (object?)job.VerifyParallelism ?? DBNull.Value);
                    await jobCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var itemCmd = CreatePreparedUpsertItemCommand(conn, tx))
                {
                    await itemCmd.PrepareAsync(cancellationToken).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        BindUpsertItemParameters(itemCmd, item);
                        await itemCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateJobStatusAsync(
        string jobId,
        JobStatus status,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                UPDATE jobs
                SET status = $status, updated_at_utc = $updated
                WHERE job_id = $job_id;
                """;
            cmd.Parameters.AddWithValue("$status", (int)status);
            cmd.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$job_id", jobId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> MarkSupersededRunningJobsCancelledAsync(
        string sourceFolderId,
        string destParentId,
        string excludeJobId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                UPDATE jobs
                SET status = $cancelled, updated_at_utc = $updated
                WHERE status = $running
                  AND source_folder_id = $src_id
                  AND dest_parent_id = $dst_id
                  AND job_id <> $exclude_job_id;
                """;
            cmd.Parameters.AddWithValue("$cancelled", (int)JobStatus.Cancelled);
            cmd.Parameters.AddWithValue("$running", (int)JobStatus.Running);
            cmd.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$src_id", sourceFolderId);
            cmd.Parameters.AddWithValue("$dst_id", destParentId);
            cmd.Parameters.AddWithValue("$exclude_job_id", excludeJobId);
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetCompletedOrCancelledJobIdsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT job_id
            FROM jobs
            WHERE status IN (3, 5);
            """;

        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    public async Task UpdateItemStateOnlyAsync(
        PersistedJobItemRecord item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await UpsertItemCommandAsync(conn, tx, item, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateItemAndAppendLogAsync(
        PersistedJobItemRecord item,
        TransferLogEntry logEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(logEntry);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await UpsertItemCommandAsync(conn, tx, item, cancellationToken).ConfigureAwait(false);
                await InsertLogCommandAsync(conn, tx, logEntry, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<PersistedJobRecord?> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM jobs WHERE job_id = $job_id LIMIT 1;";
        cmd.Parameters.AddWithValue("$job_id", jobId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    public async Task<PersistedJobRecord?> GetLatestJobAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM jobs ORDER BY updated_at_utc DESC LIMIT 1;";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    public async Task<PersistedJobRecord?> GetLatestResumableJobAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT j.*
            FROM jobs j
            WHERE j.status IN (0, 1, 2, 4, 5)
              AND EXISTS (
                  SELECT 1 FROM job_items i
                  WHERE i.job_id = j.job_id AND i.state IN (0, 1, 3, 5)
              )
            ORDER BY j.updated_at_utc DESC
            LIMIT 1;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    public async Task<HistoricalTransferStats?> GetHistoricalTransferStatsAsync(
        int maxRecentJobs = 5,
        CancellationToken cancellationToken = default)
    {
        if (maxRecentJobs <= 0)
        {
            return null;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT
                j.job_id,
                COALESCE(j.upload_parallelism, j.max_parallelism) AS ref_parallelism,
                j.created_at_utc,
                j.updated_at_utc,
                COALESCE(SUM(CASE WHEN l.outcome_state = 2 AND l.size_bytes > 0 THEN l.size_bytes ELSE 0 END), 0) AS verified_bytes,
                COUNT(CASE WHEN l.outcome_state = 2 AND l.size_bytes > 0 THEN 1 ELSE NULL END) AS verified_items,
                COALESCE(SUM(CASE WHEN l.outcome_state = 2 AND l.total_duration_ms > 0 THEN l.total_duration_ms ELSE 0 END), 0.0) AS sum_duration_ms
            FROM jobs j
            INNER JOIN transfer_logs l ON l.job_id = j.job_id
            WHERE j.status IN (3, 4)
            GROUP BY j.job_id, COALESCE(j.upload_parallelism, j.max_parallelism), j.created_at_utc, j.updated_at_utc
            HAVING verified_bytes > 0
            ORDER BY j.updated_at_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", maxRecentJobs);

        int sampleJobs = 0;
        long totalBytes = 0;
        int totalItems = 0;
        double totalActiveSeconds = 0;
        double weightedParallelismSum = 0;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var maxParallelism = Math.Max(1, reader.GetInt32(reader.GetOrdinal("ref_parallelism")));
            var createdAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at_utc")), CultureInfo.InvariantCulture);
            var updatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("updated_at_utc")), CultureInfo.InvariantCulture);
            var bytes = reader.GetInt64(reader.GetOrdinal("verified_bytes"));
            var items = reader.GetInt32(reader.GetOrdinal("verified_items"));
            var sumDurationMs = reader.GetDouble(reader.GetOrdinal("sum_duration_ms"));

            if (bytes <= 0 || items <= 0)
            {
                continue;
            }

            var wallClockSeconds = (updatedAt - createdAt).TotalSeconds;
            var fallbackSeconds = sumDurationMs > 0 ? (sumDurationMs / 1000.0) / maxParallelism : 0.0;
            var elapsedSeconds = wallClockSeconds > 0.05 ? wallClockSeconds : fallbackSeconds;

            if (elapsedSeconds <= 0 || double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds))
            {
                continue;
            }

            sampleJobs++;
            totalBytes += bytes;
            totalItems += items;
            totalActiveSeconds += elapsedSeconds;
            weightedParallelismSum += maxParallelism * bytes;
        }

        if (sampleJobs == 0 || totalBytes <= 0 || totalActiveSeconds <= 0)
        {
            return null;
        }

        var effectiveBps = totalBytes / totalActiveSeconds;
        if (double.IsNaN(effectiveBps) || double.IsInfinity(effectiveBps) || effectiveBps <= 0)
        {
            return null;
        }

        var refParallelism = Math.Clamp((int)Math.Round(weightedParallelismSum / totalBytes), 1, TransferOptions.MaxAllowedStageParallelism);
        var avgItemSec = totalItems > 0 ? Math.Min(2.0, (totalActiveSeconds / totalItems) * 0.15) : 0.0;
        return new HistoricalTransferStats(
            sampleJobs,
            totalBytes,
            totalItems,
            effectiveBps,
            avgItemSec,
            refParallelism);
    }

    public async Task<IReadOnlyList<PersistedJobItemRecord>> GetJobItemsAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM job_items WHERE job_id = $job_id ORDER BY depth ASC, relative_path ASC, source_id ASC;";
        cmd.Parameters.AddWithValue("$job_id", jobId);

        var items = new List<PersistedJobItemRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(ReadJobItem(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<TransferLogEntry>> QueryLogsAsync(
        string? jobId = null,
        TransferItemState? stateFilter = null,
        string? searchText = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder("SELECT * FROM transfer_logs WHERE 1=1");
        if (!string.IsNullOrWhiteSpace(jobId))
        {
            sql.Append(" AND job_id = $job_id");
            cmd.Parameters.AddWithValue("$job_id", jobId);
        }

        if (stateFilter.HasValue)
        {
            sql.Append(" AND outcome_state = $state");
            cmd.Parameters.AddWithValue("$state", (int)stateFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            sql.Append(
                " AND (file_name LIKE $q OR source_path LIKE $q OR COALESCE(dest_path,'') LIKE $q OR COALESCE(message,'') LIKE $q OR source_id LIKE $q OR COALESCE(dest_id,'') LIKE $q)");
            cmd.Parameters.AddWithValue("$q", $"%{searchText.Trim()}%");
        }

        sql.Append(" ORDER BY log_id DESC;");
        cmd.CommandText = sql.ToString();

        var results = new List<TransferLogEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadLogEntry(reader));
        }

        return results;
    }

    private async Task<SqliteConnection> OpenConfiguredConnectionAsync(
        CancellationToken cancellationToken,
        bool includeWalPragma = false)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var pragma = conn.CreateCommand();
        pragma.CommandText = includeWalPragma
            ? """
              PRAGMA journal_mode=WAL;
              PRAGMA foreign_keys=ON;
              PRAGMA synchronous=NORMAL;
              PRAGMA busy_timeout=5000;
              """
            : """
              PRAGMA foreign_keys=ON;
              PRAGMA synchronous=NORMAL;
              PRAGMA busy_timeout=5000;
              """;
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return conn;
    }

    private static async Task EnsureJobsColumnsMigratedAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA table_info(jobs);";
            await using var reader = await pragmaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingCols.Add(reader.GetString(1));
            }
        }

        (string Column, string SqlType)[] expectedColumns =
        [
            ("download_parallelism", "INTEGER NULL"),
            ("upload_parallelism", "INTEGER NULL"),
            ("verify_parallelism", "INTEGER NULL")
        ];

        foreach (var (col, sqlType) in expectedColumns)
        {
            if (existingCols.Contains(col))
            {
                continue;
            }

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = $"ALTER TABLE jobs ADD COLUMN {col} {sqlType};";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureTransferLogColumnsMigratedAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA table_info(transfer_logs);";
            await using var reader = await pragmaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingCols.Add(reader.GetString(1));
            }
        }

        (string Column, string SqlType)[] expectedColumns =
        [
            ("download_started_utc", "TEXT NULL"),
            ("download_ended_utc", "TEXT NULL"),
            ("download_duration_ms", "REAL NULL"),
            ("avg_download_bps", "REAL NULL"),
            ("upload_started_utc", "TEXT NULL"),
            ("upload_ended_utc", "TEXT NULL"),
            ("upload_duration_ms", "REAL NULL"),
            ("avg_upload_bps", "REAL NULL"),
            ("verify_started_utc", "TEXT NULL"),
            ("verify_ended_utc", "TEXT NULL"),
            ("verify_duration_ms", "REAL NULL"),
            ("total_duration_ms", "REAL NULL"),
            ("wait_duration_ms", "REAL NULL"),
            ("mime_type", "TEXT NULL"),
            ("item_category", "TEXT NULL"),
            ("configured_parallelism", "TEXT NULL"),
            ("effective_parallelism", "TEXT NULL"),
            ("download_wait_ms", "REAL NULL"),
            ("upload_wait_ms", "REAL NULL"),
            ("verify_wait_ms", "REAL NULL"),
            ("avg_verify_bps", "REAL NULL"),
            ("throttle_count", "INTEGER NULL"),
            ("peak_temp_bytes", "INTEGER NULL"),
            ("exclusion_reason", "TEXT NULL"),
            ("comparison_status", "TEXT NULL")
        ];

        foreach (var (col, sqlType) in expectedColumns)
        {
            if (existingCols.Contains(col))
            {
                continue;
            }

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = $"ALTER TABLE transfer_logs ADD COLUMN {col} {sqlType};";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static SqliteCommand CreatePreparedUpsertItemCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO job_items (
                job_id, source_id, source_parent_id, relative_path, name, mime_type,
                kind, depth, source_size, source_modified_utc, source_sha256, source_md5,
                dest_id, dest_name, state, hold_reason, error_message,
                local_sha256, local_md5, remote_checksum, algorithm_used,
                retry_count, temp_file_path, encrypted_upload_session_key, updated_at_utc
            ) VALUES (
                $job_id, $src_id, $src_parent, $rel_path, $name, $mime,
                $kind, $depth, $src_size, $src_mod, $src_sha256, $src_md5,
                $dst_id, $dst_name, $state, $hold, $err,
                $loc_sha256, $loc_md5, $rem_cs, $algo,
                $retry, $tmp_path, $enc_sess_key, $updated
            )
            ON CONFLICT(job_id, source_id) DO UPDATE SET
                dest_id = excluded.dest_id,
                dest_name = excluded.dest_name,
                state = excluded.state,
                hold_reason = excluded.hold_reason,
                error_message = excluded.error_message,
                local_sha256 = excluded.local_sha256,
                local_md5 = excluded.local_md5,
                remote_checksum = excluded.remote_checksum,
                algorithm_used = excluded.algorithm_used,
                retry_count = excluded.retry_count,
                temp_file_path = excluded.temp_file_path,
                encrypted_upload_session_key = excluded.encrypted_upload_session_key,
                updated_at_utc = excluded.updated_at_utc;
            """;

        cmd.Parameters.Add("$job_id", SqliteType.Text);
        cmd.Parameters.Add("$src_id", SqliteType.Text);
        cmd.Parameters.Add("$src_parent", SqliteType.Text);
        cmd.Parameters.Add("$rel_path", SqliteType.Text);
        cmd.Parameters.Add("$name", SqliteType.Text);
        cmd.Parameters.Add("$mime", SqliteType.Text);
        cmd.Parameters.Add("$kind", SqliteType.Integer);
        cmd.Parameters.Add("$depth", SqliteType.Integer);
        cmd.Parameters.Add("$src_size", SqliteType.Integer);
        cmd.Parameters.Add("$src_mod", SqliteType.Text);
        cmd.Parameters.Add("$src_sha256", SqliteType.Text);
        cmd.Parameters.Add("$src_md5", SqliteType.Text);
        cmd.Parameters.Add("$dst_id", SqliteType.Text);
        cmd.Parameters.Add("$dst_name", SqliteType.Text);
        cmd.Parameters.Add("$state", SqliteType.Integer);
        cmd.Parameters.Add("$hold", SqliteType.Text);
        cmd.Parameters.Add("$err", SqliteType.Text);
        cmd.Parameters.Add("$loc_sha256", SqliteType.Text);
        cmd.Parameters.Add("$loc_md5", SqliteType.Text);
        cmd.Parameters.Add("$rem_cs", SqliteType.Text);
        cmd.Parameters.Add("$algo", SqliteType.Integer);
        cmd.Parameters.Add("$retry", SqliteType.Integer);
        cmd.Parameters.Add("$tmp_path", SqliteType.Text);
        cmd.Parameters.Add("$enc_sess_key", SqliteType.Text);
        cmd.Parameters.Add("$updated", SqliteType.Text);
        return cmd;
    }

    private static void BindUpsertItemParameters(SqliteCommand cmd, PersistedJobItemRecord item)
    {
        cmd.Parameters["$job_id"].Value = item.JobId;
        cmd.Parameters["$src_id"].Value = item.SourceId;
        cmd.Parameters["$src_parent"].Value = item.SourceParentId;
        cmd.Parameters["$rel_path"].Value = item.RelativePath;
        cmd.Parameters["$name"].Value = item.Name;
        cmd.Parameters["$mime"].Value = item.MimeType;
        cmd.Parameters["$kind"].Value = (int)item.Kind;
        cmd.Parameters["$depth"].Value = item.Depth;
        cmd.Parameters["$src_size"].Value = (object?)item.SourceSize ?? DBNull.Value;
        cmd.Parameters["$src_mod"].Value = (object?)item.SourceModifiedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value;
        cmd.Parameters["$src_sha256"].Value = (object?)item.SourceSha256 ?? DBNull.Value;
        cmd.Parameters["$src_md5"].Value = (object?)item.SourceMd5 ?? DBNull.Value;
        cmd.Parameters["$dst_id"].Value = (object?)item.DestId ?? DBNull.Value;
        cmd.Parameters["$dst_name"].Value = (object?)item.DestName ?? DBNull.Value;
        cmd.Parameters["$state"].Value = (int)item.State;
        cmd.Parameters["$hold"].Value = RedactOrDbNull(item.HoldReason);
        cmd.Parameters["$err"].Value = RedactOrDbNull(item.ErrorMessage);
        cmd.Parameters["$loc_sha256"].Value = (object?)item.LocalSha256 ?? DBNull.Value;
        cmd.Parameters["$loc_md5"].Value = (object?)item.LocalMd5 ?? DBNull.Value;
        cmd.Parameters["$rem_cs"].Value = (object?)item.RemoteChecksum ?? DBNull.Value;
        cmd.Parameters["$algo"].Value = item.AlgorithmUsed.HasValue ? (int)item.AlgorithmUsed.Value : DBNull.Value;
        cmd.Parameters["$retry"].Value = item.RetryCount;
        cmd.Parameters["$tmp_path"].Value = (object?)item.TempFilePath ?? DBNull.Value;
        cmd.Parameters["$enc_sess_key"].Value = (object?)item.EncryptedUploadSessionKey ?? DBNull.Value;
        cmd.Parameters["$updated"].Value = item.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
    }

    private static async Task UpsertItemCommandAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        PersistedJobItemRecord item,
        CancellationToken cancellationToken)
    {
        await using var cmd = CreatePreparedUpsertItemCommand(conn, tx);
        BindUpsertItemParameters(cmd, item);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertLogCommandAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        TransferLogEntry log,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO transfer_logs (
                job_id, timestamp_utc, source_id, source_path, dest_id, dest_path,
                file_name, size_bytes, checksum_algorithm, checksum_value,
                download_status, upload_status, verify_status,
                retry_count, outcome_state, message,
                download_started_utc, download_ended_utc, download_duration_ms, avg_download_bps,
                upload_started_utc, upload_ended_utc, upload_duration_ms, avg_upload_bps,
                verify_started_utc, verify_ended_utc, verify_duration_ms,
                total_duration_ms, wait_duration_ms,
                mime_type, item_category, configured_parallelism, effective_parallelism,
                download_wait_ms, upload_wait_ms, verify_wait_ms, avg_verify_bps,
                throttle_count, peak_temp_bytes, exclusion_reason, comparison_status
            ) VALUES (
                $job_id, $ts, $src_id, $src_path, $dst_id, $dst_path,
                $file_name, $size, $cs_algo, $cs_val,
                $dl, $ul, $ver,
                $retry, $outcome, $msg,
                $dl_start, $dl_end, $dl_ms, $dl_bps,
                $ul_start, $ul_end, $ul_ms, $ul_bps,
                $ver_start, $ver_end, $ver_ms,
                $tot_ms, $wait_ms,
                $mime, $cat, $cfg_par, $eff_par,
                $dl_wait, $ul_wait, $ver_wait, $ver_bps,
                $throttle, $peak_tmp, $excl, $comp
            );
            """;

        cmd.Parameters.AddWithValue("$job_id", log.JobId);
        cmd.Parameters.AddWithValue("$ts", log.TimestampUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$src_id", log.SourceId);
        cmd.Parameters.AddWithValue("$src_path", log.SourcePath);
        cmd.Parameters.AddWithValue("$dst_id", (object?)log.DestId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dst_path", (object?)log.DestPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$file_name", log.FileName);
        cmd.Parameters.AddWithValue("$size", (object?)log.SizeBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cs_algo", (object?)log.ChecksumAlgorithm ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cs_val", (object?)log.ChecksumValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dl", log.DownloadStatus);
        cmd.Parameters.AddWithValue("$ul", log.UploadStatus);
        cmd.Parameters.AddWithValue("$ver", log.VerifyStatus);
        cmd.Parameters.AddWithValue("$retry", log.RetryCount);
        cmd.Parameters.AddWithValue("$outcome", (int)log.OutcomeState);
        cmd.Parameters.AddWithValue("$msg", RedactOrDbNull(log.Message));
        cmd.Parameters.AddWithValue("$dl_start", (object?)log.DownloadStartedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dl_end", (object?)log.DownloadEndedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dl_ms", (object?)log.DownloadDurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dl_bps", (object?)log.AvgDownloadBps ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ul_start", (object?)log.UploadStartedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ul_end", (object?)log.UploadEndedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ul_ms", (object?)log.UploadDurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ul_bps", (object?)log.AvgUploadBps ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver_start", (object?)log.VerifyStartedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver_end", (object?)log.VerifyEndedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver_ms", (object?)log.VerifyDurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tot_ms", (object?)log.TotalDurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wait_ms", (object?)log.WaitDurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mime", (object?)log.MimeType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cat", (object?)log.ItemCategory ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cfg_par", (object?)log.ConfiguredParallelism ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$eff_par", (object?)log.EffectiveParallelism ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dl_wait", (object?)log.DownloadWaitMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ul_wait", (object?)log.UploadWaitMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver_wait", (object?)log.VerifyWaitMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver_bps", (object?)log.AvgVerifyBps ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$throttle", (object?)log.ThrottleCount ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$peak_tmp", (object?)log.PeakTempBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$excl", RedactOrDbNull(log.ExclusionReason));
        cmd.Parameters.AddWithValue("$comp", RedactOrDbNull(log.ComparisonStatus));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static object RedactOrDbNull(string? raw)
    {
        var redacted = SecretRedactor.Redact(raw);
        return string.IsNullOrEmpty(redacted) ? DBNull.Value : redacted;
    }

    private static PersistedJobRecord ReadJob(SqliteDataReader r) =>
        new(
            JobId: r.GetString(r.GetOrdinal("job_id")),
            SourceFolderId: r.GetString(r.GetOrdinal("source_folder_id")),
            SourceFolderName: r.GetString(r.GetOrdinal("source_folder_name")),
            SourceFolderPath: r.GetString(r.GetOrdinal("source_folder_path")),
            DestParentId: r.GetString(r.GetOrdinal("dest_parent_id")),
            DestFolderName: r.GetString(r.GetOrdinal("dest_folder_name")),
            DestFolderPath: r.GetString(r.GetOrdinal("dest_folder_path")),
            TempDir: r.GetString(r.GetOrdinal("temp_dir")),
            MaxQuotaBytes: r.GetInt64(r.GetOrdinal("max_quota_bytes")),
            MaxParallelism: r.GetInt32(r.GetOrdinal("max_parallelism")),
            OversizePolicy: (OversizeFilePolicy)r.GetInt32(r.GetOrdinal("oversize_policy")),
            ConflictPolicy: (DestinationConflictPolicy)r.GetInt32(r.GetOrdinal("conflict_policy")),
            Status: (JobStatus)r.GetInt32(r.GetOrdinal("status")),
            CreatedAtUtc: DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created_at_utc")), CultureInfo.InvariantCulture),
            UpdatedAtUtc: DateTimeOffset.Parse(r.GetString(r.GetOrdinal("updated_at_utc")), CultureInfo.InvariantCulture),
            DownloadParallelism: GetNullableInt32(r, "download_parallelism"),
            UploadParallelism: GetNullableInt32(r, "upload_parallelism"),
            VerifyParallelism: GetNullableInt32(r, "verify_parallelism"));

    private static PersistedJobItemRecord ReadJobItem(SqliteDataReader r)
    {
        var modOrdinal = r.GetOrdinal("source_modified_utc");
        var sizeOrdinal = r.GetOrdinal("source_size");
        var algoOrdinal = r.GetOrdinal("algorithm_used");

        return new PersistedJobItemRecord(
            JobId: r.GetString(r.GetOrdinal("job_id")),
            SourceId: r.GetString(r.GetOrdinal("source_id")),
            SourceParentId: r.GetString(r.GetOrdinal("source_parent_id")),
            RelativePath: r.GetString(r.GetOrdinal("relative_path")),
            Name: r.GetString(r.GetOrdinal("name")),
            MimeType: r.GetString(r.GetOrdinal("mime_type")),
            Kind: (ItemTransferKind)r.GetInt32(r.GetOrdinal("kind")),
            Depth: r.GetInt32(r.GetOrdinal("depth")),
            SourceSize: r.IsDBNull(sizeOrdinal) ? null : r.GetInt64(sizeOrdinal),
            SourceModifiedUtc: r.IsDBNull(modOrdinal) ? null : DateTimeOffset.Parse(r.GetString(modOrdinal), CultureInfo.InvariantCulture),
            SourceSha256: GetNullableString(r, "source_sha256"),
            SourceMd5: GetNullableString(r, "source_md5"),
            DestId: GetNullableString(r, "dest_id"),
            DestName: GetNullableString(r, "dest_name"),
            State: (TransferItemState)r.GetInt32(r.GetOrdinal("state")),
            HoldReason: GetNullableString(r, "hold_reason"),
            ErrorMessage: GetNullableString(r, "error_message"),
            LocalSha256: GetNullableString(r, "local_sha256"),
            LocalMd5: GetNullableString(r, "local_md5"),
            RemoteChecksum: GetNullableString(r, "remote_checksum"),
            AlgorithmUsed: r.IsDBNull(algoOrdinal) ? null : (ChecksumAlgorithm)r.GetInt32(algoOrdinal),
            RetryCount: r.GetInt32(r.GetOrdinal("retry_count")),
            TempFilePath: GetNullableString(r, "temp_file_path"),
            EncryptedUploadSessionKey: GetNullableString(r, "encrypted_upload_session_key"),
            UpdatedAtUtc: DateTimeOffset.Parse(r.GetString(r.GetOrdinal("updated_at_utc")), CultureInfo.InvariantCulture));
    }

    private static TransferLogEntry ReadLogEntry(SqliteDataReader r)
    {
        var sizeOrdinal = r.GetOrdinal("size_bytes");
        return new TransferLogEntry(
            LogId: r.GetInt64(r.GetOrdinal("log_id")),
            JobId: r.GetString(r.GetOrdinal("job_id")),
            TimestampUtc: DateTimeOffset.Parse(r.GetString(r.GetOrdinal("timestamp_utc")), CultureInfo.InvariantCulture),
            SourceId: r.GetString(r.GetOrdinal("source_id")),
            SourcePath: r.GetString(r.GetOrdinal("source_path")),
            DestId: GetNullableString(r, "dest_id"),
            DestPath: GetNullableString(r, "dest_path"),
            FileName: r.GetString(r.GetOrdinal("file_name")),
            SizeBytes: r.IsDBNull(sizeOrdinal) ? null : r.GetInt64(sizeOrdinal),
            ChecksumAlgorithm: GetNullableString(r, "checksum_algorithm"),
            ChecksumValue: GetNullableString(r, "checksum_value"),
            DownloadStatus: r.GetString(r.GetOrdinal("download_status")),
            UploadStatus: r.GetString(r.GetOrdinal("upload_status")),
            VerifyStatus: r.GetString(r.GetOrdinal("verify_status")),
            RetryCount: r.GetInt32(r.GetOrdinal("retry_count")),
            OutcomeState: (TransferItemState)r.GetInt32(r.GetOrdinal("outcome_state")),
            Message: GetNullableString(r, "message"),
            DownloadStartedUtc: GetNullableDateTimeOffset(r, "download_started_utc"),
            DownloadEndedUtc: GetNullableDateTimeOffset(r, "download_ended_utc"),
            DownloadDurationMs: GetNullableDouble(r, "download_duration_ms"),
            AvgDownloadBps: GetNullableDouble(r, "avg_download_bps"),
            UploadStartedUtc: GetNullableDateTimeOffset(r, "upload_started_utc"),
            UploadEndedUtc: GetNullableDateTimeOffset(r, "upload_ended_utc"),
            UploadDurationMs: GetNullableDouble(r, "upload_duration_ms"),
            AvgUploadBps: GetNullableDouble(r, "avg_upload_bps"),
            VerifyStartedUtc: GetNullableDateTimeOffset(r, "verify_started_utc"),
            VerifyEndedUtc: GetNullableDateTimeOffset(r, "verify_ended_utc"),
            VerifyDurationMs: GetNullableDouble(r, "verify_duration_ms"),
            TotalDurationMs: GetNullableDouble(r, "total_duration_ms"),
            WaitDurationMs: GetNullableDouble(r, "wait_duration_ms"),
            MimeType: GetNullableString(r, "mime_type"),
            ItemCategory: GetNullableString(r, "item_category"),
            ConfiguredParallelism: GetNullableString(r, "configured_parallelism"),
            EffectiveParallelism: GetNullableString(r, "effective_parallelism"),
            DownloadWaitMs: GetNullableDouble(r, "download_wait_ms"),
            UploadWaitMs: GetNullableDouble(r, "upload_wait_ms"),
            VerifyWaitMs: GetNullableDouble(r, "verify_wait_ms"),
            AvgVerifyBps: GetNullableDouble(r, "avg_verify_bps"),
            ThrottleCount: GetNullableInt32(r, "throttle_count"),
            PeakTempBytes: GetNullableInt64(r, "peak_temp_bytes"),
            ExclusionReason: GetNullableString(r, "exclusion_reason"),
            ComparisonStatus: GetNullableString(r, "comparison_status"));
    }

    private static int? GetNullableInt32(SqliteDataReader r, string column)
    {
        var ord = r.GetOrdinal(column);
        return r.IsDBNull(ord) ? null : r.GetInt32(ord);
    }

    private static long? GetNullableInt64(SqliteDataReader r, string column)
    {
        var ord = r.GetOrdinal(column);
        return r.IsDBNull(ord) ? null : r.GetInt64(ord);
    }

    private static DateTimeOffset? GetNullableDateTimeOffset(SqliteDataReader r, string column)
    {
        var ord = r.GetOrdinal(column);
        return r.IsDBNull(ord) ? null : DateTimeOffset.Parse(r.GetString(ord), CultureInfo.InvariantCulture);
    }

    private static double? GetNullableDouble(SqliteDataReader r, string column)
    {
        var ord = r.GetOrdinal(column);
        return r.IsDBNull(ord) ? null : r.GetDouble(ord);
    }

    private static string? GetNullableString(SqliteDataReader r, string column)
    {
        var ord = r.GetOrdinal(column);
        return r.IsDBNull(ord) ? null : r.GetString(ord);
    }
}
