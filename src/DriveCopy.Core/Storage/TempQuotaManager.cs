using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Storage;

public sealed record TempQuotaSnapshot(
    long MaxQuotaBytes,
    long RealDiskFreeBytes,
    long SafetyMarginBytes,
    long UnmanagedResidualBytes,
    long UsedBytes,
    long ReservedUnusedBytes,
    long TotalCommittedBytes,
    long RemainingAllowanceBytes,
    long PeakUsedBytes = 0,
    long PeakCommittedBytes = 0);

/// <summary>
/// Enforces an absolute byte-level cap on temporary storage (<c>1 GB = 1,000,000,000 bytes</c>),
/// tracking pre-existing/failed residual files, active reservations (R), and written bytes (W)
/// without double-counting, while respecting real disk free space and safety margins.
/// </summary>
public sealed class TempQuotaManager
{
    public const long BytesPerDecimalGigabyte = 1_000_000_000L;
    public const long DefaultSafetyMarginBytes = 64L * 1024 * 1024; // 64 MiB

    private const long DiskCheckIntervalBytes = 4L * 1024 * 1024; // 4 MiB
    private const long SmallFreeSpaceThresholdBytes = 256L * 1024 * 1024; // 256 MiB

    private readonly string _workspaceDirectory;
    private readonly long _maxQuotaBytes;
    private readonly IDiskSpaceProvider _diskSpaceProvider;
    private readonly ITempWorkspaceFileSystem _fileSystem;
    private readonly long _safetyMarginBytes;
    private readonly Lock _sync = new();
    private readonly List<QuotaReservationTicket> _activeTickets = [];
    private readonly List<TaskCompletionSource<bool>> _waiters = [];

    private long _unmanagedResidualBytes;
    private long _activeCommittedBytes;
    private long _activeWrittenBytes;
    private long _lastRealDiskFreeBytes;
    private long _lastDiskFreeCheckTimestamp;
    private long _bytesWrittenSinceDiskCheck;
    private long _peakUsedBytes;
    private long _peakCommittedBytes;

    public TempQuotaManager(
        string workspaceDirectory,
        long maxQuotaBytes,
        IDiskSpaceProvider? diskSpaceProvider = null,
        long safetyMarginBytes = DefaultSafetyMarginBytes,
        ITempWorkspaceFileSystem? fileSystem = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceDirectory))
        {
            throw new ArgumentException("Workspace directory must not be empty.", nameof(workspaceDirectory));
        }

        if (maxQuotaBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQuotaBytes), CoreStrings.TempQuotaInvalidLimit);
        }

        if (safetyMarginBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(safetyMarginBytes));
        }

        _workspaceDirectory = Path.GetFullPath(workspaceDirectory);
        _fileSystem = fileSystem ?? PhysicalTempWorkspaceFileSystem.Instance;
        _fileSystem.EnsureDirectory(_workspaceDirectory);

        _maxQuotaBytes = maxQuotaBytes;
        _diskSpaceProvider = diskSpaceProvider ?? new WindowsDiskSpaceProvider();
        _safetyMarginBytes = safetyMarginBytes;

        lock (_sync)
        {
            RefreshUnmanagedResidualLocked();
            RefreshDiskFreeLocked();
            UpdatePeaksLocked();
        }
    }

    public string WorkspaceDirectory => _workspaceDirectory;
    public long MaxQuotaBytes => _maxQuotaBytes;
    public long SafetyMarginBytes => _safetyMarginBytes;
    public long PeakUsedBytes { get { lock (_sync) { return _peakUsedBytes; } } }
    public long PeakCommittedBytes { get { lock (_sync) { return _peakCommittedBytes; } } }

    public static long GigabytesToBytes(double gigabytes)
    {
        if (gigabytes <= 0 || double.IsNaN(gigabytes) || double.IsInfinity(gigabytes))
        {
            throw new ArgumentOutOfRangeException(nameof(gigabytes), CoreStrings.TempQuotaInvalidLimit);
        }

        return (long)Math.Round(gigabytes * BytesPerDecimalGigabyte, MidpointRounding.AwayFromZero);
    }

    public TempQuotaSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            RefreshUnmanagedResidualLocked();
            RefreshDiskFreeLocked();
            return BuildSnapshotLocked();
        }
    }

    public Task<QuotaReservationTicket> ReserveAsync(
        string jobId,
        string itemId,
        long requestedBytes,
        int? partIndex = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (requestedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedBytes));
        }

        lock (_sync)
        {
            return Task.FromResult(ReserveLocked(jobId, itemId, requestedBytes, partIndex));
        }
    }

    public async Task<QuotaReservationTicket> WaitAndReserveAsync(
        string jobId,
        string itemId,
        long requestedBytes,
        int? partIndex = null,
        CancellationToken cancellationToken = default)
    {
        if (requestedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedBytes));
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<bool>? waiter = null;

            lock (_sync)
            {
                RefreshUnmanagedResidualLocked();
                RefreshDiskFreeLocked();
                var snap = BuildSnapshotLocked();

                // Already over cap: never allow new writes
                if (snap.TotalCommittedBytes > _maxQuotaBytes)
                {
                    throw new TempQuotaExceededException(
                        CoreStrings.Format(CoreStrings.TempQuotaAlreadyOverCap, snap.TotalCommittedBytes, _maxQuotaBytes),
                        requestedBytes,
                        0);
                }

                // Permanent impossibility checks (cannot be solved by waiting for active tickets)
                if (snap.UnmanagedResidualBytes + requestedBytes > _maxQuotaBytes)
                {
                    throw new TempQuotaExceededException(
                        CoreStrings.Format(CoreStrings.TempQuotaExceeded, requestedBytes, snap.RemainingAllowanceBytes),
                        requestedBytes,
                        snap.RemainingAllowanceBytes);
                }

                if (snap.RealDiskFreeBytes - _safetyMarginBytes < requestedBytes)
                {
                    throw new TempQuotaExceededException(
                        CoreStrings.Format(CoreStrings.TempQuotaDiskSpaceDrop, snap.RealDiskFreeBytes, _safetyMarginBytes),
                        requestedBytes,
                        snap.RemainingAllowanceBytes,
                        isDiskSpaceConstraint: true);
                }

                if (snap.TotalCommittedBytes + requestedBytes <= _maxQuotaBytes &&
                    snap.ReservedUnusedBytes + requestedBytes <= snap.RealDiskFreeBytes - _safetyMarginBytes)
                {
                    return ReserveLocked(jobId, itemId, requestedBytes, partIndex);
                }

                if (_activeTickets.Count == 0)
                {
                    throw new TempQuotaExceededException(
                        CoreStrings.Format(CoreStrings.TempQuotaExceeded, requestedBytes, snap.RemainingAllowanceBytes),
                        requestedBytes,
                        snap.RemainingAllowanceBytes);
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(waiter);
            }

            try
            {
                await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_sync)
                {
                    _waiters.Remove(waiter);
                }

                throw;
            }
        }
    }

    public QuotaEnforcingStream OpenQuotaEnforcingWriteStream(QuotaReservationTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (!ReferenceEquals(ticket.Owner, this))
        {
            throw new InvalidOperationException("Reservation ticket does not belong to this TempQuotaManager.");
        }

        lock (_sync)
        {
            if (ticket.IsDisposed)
            {
                throw new ObjectDisposedException(nameof(QuotaReservationTicket));
            }
        }

        var writeStream = _fileSystem.OpenWriteStream(ticket.TempFilePath);
        return new QuotaEnforcingStream(this, ticket, writeStream);
    }

    public Stream OpenReadStream(string tempFilePath) => _fileSystem.OpenReadStream(tempFilePath);

    public bool FileExists(string tempFilePath) => _fileSystem.FileExists(tempFilePath);

    public long GetFileLength(string tempFilePath) => _fileSystem.GetFileLength(tempFilePath);

    public QuotaReservationTicket? TryAcquireExistingTempFile(string existingTempFilePath, long expectedSize)
    {
        if (string.IsNullOrWhiteSpace(existingTempFilePath) || expectedSize < 0)
        {
            return null;
        }

        lock (_sync)
        {
            var fullPath = Path.GetFullPath(existingTempFilePath);
            var fileName = Path.GetFileName(fullPath);
            if (!fullPath.StartsWith(_workspaceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !fileName.StartsWith("dc_", StringComparison.Ordinal) ||
                !fileName.EndsWith(".tmp", StringComparison.Ordinal) ||
                !_fileSystem.FileExists(fullPath))
            {
                return null;
            }

            if (_activeTickets.Any(t => string.Equals(t.TempFilePath, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var actualLen = _fileSystem.GetFileLength(fullPath);
            if (actualLen != expectedSize)
            {
                return null;
            }

            var ticket = new QuotaReservationTicket(this, fullPath, expectedSize)
            {
                BytesWritten = expectedSize
            };
            _activeTickets.Add(ticket);
            _activeCommittedBytes += expectedSize;
            _activeWrittenBytes += expectedSize;
            _unmanagedResidualBytes = Math.Max(0, _unmanagedResidualBytes - AlignToCluster(actualLen, _diskSpaceProvider.ClusterSizeBytes));
            UpdatePeaksLocked();
            return ticket;
        }
    }

    public void DeleteOwnedTempFileIfExists(string? ownedTempFilePath)
    {
        if (string.IsNullOrWhiteSpace(ownedTempFilePath))
        {
            return;
        }

        lock (_sync)
        {
            var fullPath = Path.GetFullPath(ownedTempFilePath);
            var fileName = Path.GetFileName(fullPath);
            if (fullPath.StartsWith(_workspaceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                fileName.StartsWith("dc_", StringComparison.Ordinal) &&
                fileName.EndsWith(".tmp", StringComparison.Ordinal) &&
                !_activeTickets.Any(t => string.Equals(t.TempFilePath, fullPath, StringComparison.OrdinalIgnoreCase)) &&
                _fileSystem.FileExists(fullPath))
            {
                var len = _fileSystem.GetFileLength(fullPath);
                _fileSystem.DeleteFile(fullPath);
                _unmanagedResidualBytes = Math.Max(0, _unmanagedResidualBytes - AlignToCluster(len, _diskSpaceProvider.ClusterSizeBytes));
                NotifyWaitersLocked();
            }
        }
    }

    public int CleanupJobTempFiles(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return 0;
        }

        return CleanupTempFilesForJobIds([jobId]);
    }

    public int CleanupTempFilesForJobIds(IEnumerable<string> jobIds)
    {
        ArgumentNullException.ThrowIfNull(jobIds);

        var prefixes = jobIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => $"dc_{SanitizeToken(id)}_")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (prefixes.Length == 0)
        {
            return 0;
        }

        lock (_sync)
        {
            var activePaths = new HashSet<string>(
                _activeTickets.Select(t => t.TempFilePath),
                StringComparer.OrdinalIgnoreCase);
            var deleted = 0;

            foreach (var (full, _) in _fileSystem.EnumerateFiles(_workspaceDirectory))
            {
                var fullPath = Path.GetFullPath(full);
                if (activePaths.Contains(fullPath))
                {
                    continue;
                }

                if (!fullPath.StartsWith(_workspaceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fileName = Path.GetFileName(fullPath);
                if (!fileName.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    continue;
                }

                if (prefixes.Any(prefix => fileName.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    _fileSystem.DeleteFile(fullPath);
                    deleted++;
                }
            }

            if (deleted > 0)
            {
                RefreshUnmanagedResidualLocked();
                NotifyWaitersLocked();
            }

            return deleted;
        }
    }

    public string BuildSafeTempFilePath(string jobId, string itemId, int? partIndex = null)
    {
        var safeJob = SanitizeToken(jobId);
        var safeItem = SanitizeToken(itemId);
        var partSuffix = partIndex.HasValue ? $"_part{partIndex.Value}" : string.Empty;
        var fileName = $"dc_{safeJob}_{safeItem}{partSuffix}.tmp";
        var fullPath = Path.GetFullPath(Path.Combine(_workspaceDirectory, fileName));

        if (!fullPath.StartsWith(_workspaceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Computed temp path escaped workspace directory.");
        }

        return fullPath;
    }

    internal void ValidateAndRecordWrite(QuotaReservationTicket ticket, int byteCount)
    {
        if (byteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }

        if (byteCount == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (ticket.IsDisposed)
            {
                throw new ObjectDisposedException(nameof(QuotaReservationTicket));
            }

            if (ticket.BytesWritten + byteCount > ticket.ReservedBytes)
            {
                throw new TempQuotaExceededException(
                    CoreStrings.Format(
                        CoreStrings.TempQuotaUnexpectedGrowth,
                        ticket.ReservedBytes,
                        ticket.BytesWritten + byteCount),
                    byteCount,
                    Math.Max(0, ticket.ReservedBytes - ticket.BytesWritten));
            }

            var totalCommitted = _unmanagedResidualBytes + _activeCommittedBytes;
            if (totalCommitted > _maxQuotaBytes)
            {
                throw new TempQuotaExceededException(
                    CoreStrings.Format(CoreStrings.TempQuotaExceeded, byteCount, 0),
                    byteCount,
                    0);
            }

            _bytesWrittenSinceDiskCheck += byteCount;
            var freeAboveMargin = _lastRealDiskFreeBytes - _safetyMarginBytes;
            var mustCheckDiskNow =
                _bytesWrittenSinceDiskCheck >= DiskCheckIntervalBytes ||
                Stopwatch.GetElapsedTime(_lastDiskFreeCheckTimestamp).TotalMilliseconds >= 250 ||
                freeAboveMargin < SmallFreeSpaceThresholdBytes ||
                freeAboveMargin < ticket.ReservedBytes * 2;

            if (mustCheckDiskNow)
            {
                RefreshDiskFreeLocked();
            }

            if (_lastRealDiskFreeBytes - byteCount < _safetyMarginBytes)
            {
                throw new TempQuotaExceededException(
                    CoreStrings.Format(CoreStrings.TempQuotaDiskSpaceDrop, _lastRealDiskFreeBytes, _safetyMarginBytes),
                    byteCount,
                    Math.Max(0, _lastRealDiskFreeBytes - _safetyMarginBytes),
                    isDiskSpaceConstraint: true);
            }

            ticket.BytesWritten += byteCount;
            _activeWrittenBytes += byteCount;
            UpdatePeaksLocked();
        }
    }

    internal void ReleaseTicket(QuotaReservationTicket ticket, bool deleteOwnedFile)
    {
        lock (_sync)
        {
            if (ticket.IsDisposed)
            {
                return;
            }

            ticket.IsDisposed = true;
            _activeTickets.Remove(ticket);
            _activeCommittedBytes = Math.Max(0, _activeCommittedBytes - ticket.ReservedBytes);
            _activeWrittenBytes = Math.Max(0, _activeWrittenBytes - ticket.BytesWritten);

            if (deleteOwnedFile)
            {
                if (_fileSystem.FileExists(ticket.TempFilePath))
                {
                    // Safety: only delete files that match DriveCopy's owned temp prefix inside workspaceDirectory
                    var fileName = Path.GetFileName(ticket.TempFilePath);
                    var fullPath = Path.GetFullPath(ticket.TempFilePath);
                    if (fullPath.StartsWith(_workspaceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                        fileName.StartsWith("dc_", StringComparison.Ordinal) &&
                        fileName.EndsWith(".tmp", StringComparison.Ordinal))
                    {
                        _fileSystem.DeleteFile(fullPath);
                    }
                }
            }
            else if (_fileSystem.FileExists(ticket.TempFilePath))
            {
                var len = _fileSystem.GetFileLength(ticket.TempFilePath);
                _unmanagedResidualBytes += AlignToCluster(len, _diskSpaceProvider.ClusterSizeBytes);
            }

            NotifyWaitersLocked();
        }
    }

    private QuotaReservationTicket ReserveLocked(string jobId, string itemId, long requestedBytes, int? partIndex)
    {
        RefreshUnmanagedResidualLocked();
        RefreshDiskFreeLocked();
        var snap = BuildSnapshotLocked();

        if (snap.TotalCommittedBytes > _maxQuotaBytes)
        {
            throw new TempQuotaExceededException(
                CoreStrings.Format(CoreStrings.TempQuotaAlreadyOverCap, snap.TotalCommittedBytes, _maxQuotaBytes),
                requestedBytes,
                0);
        }

        if (snap.TotalCommittedBytes + requestedBytes > _maxQuotaBytes)
        {
            throw new TempQuotaExceededException(
                CoreStrings.Format(CoreStrings.TempQuotaExceeded, requestedBytes, snap.RemainingAllowanceBytes),
                requestedBytes,
                snap.RemainingAllowanceBytes);
        }

        if (snap.ReservedUnusedBytes + requestedBytes > snap.RealDiskFreeBytes - _safetyMarginBytes)
        {
            throw new TempQuotaExceededException(
                CoreStrings.Format(CoreStrings.TempQuotaDiskSpaceDrop, snap.RealDiskFreeBytes, _safetyMarginBytes),
                requestedBytes,
                snap.RemainingAllowanceBytes,
                isDiskSpaceConstraint: true);
        }

        var path = BuildSafeTempFilePath(jobId, itemId, partIndex);

        if (_activeTickets.Any(t => string.Equals(t.TempFilePath, path, StringComparison.OrdinalIgnoreCase)))
        {
            path = BuildSafeTempFilePath(jobId, $"{itemId}_{Guid.NewGuid():N}", partIndex);
        }

        // If an unmanaged residual file with the exact same path already exists, overwriting it replaces it
        // rather than keeping both, so re-compute residual excluding this path once added.
        var ticket = new QuotaReservationTicket(this, path, requestedBytes);
        _activeTickets.Add(ticket);
        _activeCommittedBytes += requestedBytes;
        RefreshUnmanagedResidualLocked();
        UpdatePeaksLocked();
        return ticket;
    }

    private void RefreshUnmanagedResidualLocked()
    {
        var activePaths = new HashSet<string>(
            _activeTickets.Select(t => t.TempFilePath),
            StringComparer.OrdinalIgnoreCase);

        var clusterSize = _diskSpaceProvider.ClusterSizeBytes;
        long unmanagedResidual = 0;

        foreach (var (full, len) in _fileSystem.EnumerateFiles(_workspaceDirectory))
        {
            if (activePaths.Contains(full))
            {
                continue;
            }

            unmanagedResidual += AlignToCluster(len, clusterSize);
        }

        _unmanagedResidualBytes = unmanagedResidual;
    }

    private void RefreshDiskFreeLocked()
    {
        _lastRealDiskFreeBytes = _diskSpaceProvider.GetAvailableFreeBytes(_workspaceDirectory);
        _lastDiskFreeCheckTimestamp = Stopwatch.GetTimestamp();
        _bytesWrittenSinceDiskCheck = 0;
    }

    private void UpdatePeaksLocked()
    {
        var usedBytes = _unmanagedResidualBytes + _activeWrittenBytes;
        var totalCommitted = _unmanagedResidualBytes + _activeCommittedBytes;
        if (usedBytes > _peakUsedBytes)
        {
            _peakUsedBytes = usedBytes;
        }

        if (totalCommitted > _peakCommittedBytes)
        {
            _peakCommittedBytes = totalCommitted;
        }
    }

    private TempQuotaSnapshot BuildSnapshotLocked()
    {
        UpdatePeaksLocked();
        var usedBytes = _unmanagedResidualBytes + _activeWrittenBytes;
        var activeReservedUnused = Math.Max(0, _activeCommittedBytes - _activeWrittenBytes);
        var totalCommitted = _unmanagedResidualBytes + _activeCommittedBytes;

        var quotaRemaining = Math.Max(0, _maxQuotaBytes - totalCommitted);
        var diskRemaining = Math.Max(0, (_lastRealDiskFreeBytes - _safetyMarginBytes) - activeReservedUnused);
        var remainingAllowance = Math.Min(quotaRemaining, diskRemaining);

        return new TempQuotaSnapshot(
            MaxQuotaBytes: _maxQuotaBytes,
            RealDiskFreeBytes: _lastRealDiskFreeBytes,
            SafetyMarginBytes: _safetyMarginBytes,
            UnmanagedResidualBytes: _unmanagedResidualBytes,
            UsedBytes: usedBytes,
            ReservedUnusedBytes: activeReservedUnused,
            TotalCommittedBytes: totalCommitted,
            RemainingAllowanceBytes: remainingAllowance,
            PeakUsedBytes: _peakUsedBytes,
            PeakCommittedBytes: _peakCommittedBytes);
    }

    private void NotifyWaitersLocked()
    {
        if (_waiters.Count == 0)
        {
            return;
        }

        foreach (var waiter in _waiters)
        {
            waiter.TrySetResult(true);
        }

        _waiters.Clear();
    }

    private static long AlignToCluster(long length, long clusterSize)
    {
        if (length <= 0)
        {
            return 0;
        }

        if (clusterSize <= 1)
        {
            return length;
        }

        return ((length + clusterSize - 1) / clusterSize) * clusterSize;
    }

    private static string SanitizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "empty";
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];
        var sb = new StringBuilder(16);
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_')
            {
                sb.Append(ch);
                if (sb.Length >= 20)
                {
                    break;
                }
            }
        }

        return sb.Length > 0 ? $"{sb}_{hash}" : hash;
    }
}

public sealed class QuotaReservationTicket : IDisposable, IAsyncDisposable
{
    internal QuotaReservationTicket(TempQuotaManager owner, string tempFilePath, long reservedBytes)
    {
        Owner = owner;
        TempFilePath = tempFilePath;
        ReservedBytes = reservedBytes;
    }

    internal TempQuotaManager Owner { get; }
    public string TempFilePath { get; }
    public long ReservedBytes { get; }
    public long BytesWritten { get; internal set; }
    public bool IsDisposed { get; internal set; }

    /// <summary>
    /// Deletes the job-owned temp file ONLY after verification and result persistence succeed,
    /// then releases the reservation slot.
    /// </summary>
    public void MarkVerifiedAndDelete() => Owner.ReleaseTicket(this, deleteOwnedFile: true);

    /// <summary>
    /// Releases the active reservation without deleting the file (failed/cancelled files stay on disk
    /// and remain counted in UnmanagedResidualBytes for reuse/retry).
    /// </summary>
    public void Dispose() => Owner.ReleaseTicket(this, deleteOwnedFile: false);

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Stream wrapper that checks quota and live disk space before every write operation.
/// </summary>
public sealed class QuotaEnforcingStream : Stream
{
    private readonly TempQuotaManager _manager;
    private readonly QuotaReservationTicket _ticket;
    private readonly Stream _inner;

    internal QuotaEnforcingStream(TempQuotaManager manager, QuotaReservationTicket ticket, Stream inner)
    {
        _manager = manager;
        _ticket = ticket;
        _inner = inner;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        _manager.ValidateAndRecordWrite(_ticket, count);
        _inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _manager.ValidateAndRecordWrite(_ticket, buffer.Length);
        _inner.Write(buffer);
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        _manager.ValidateAndRecordWrite(_ticket, count);
        await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _manager.ValidateAndRecordWrite(_ticket, buffer.Length);
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
