using System.Buffers;
using System.Security.Cryptography;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Verification;

public enum ChecksumAlgorithm
{
    Sha256 = 0,
    Md5 = 1,
    StreamSha256 = 2
}

public sealed record ComputedHashes(long ByteCount, string Sha256Hex, string Md5Hex);

public sealed record VerificationResult(
    bool IsVerified,
    ChecksumAlgorithm AlgorithmUsed,
    string? ExpectedChecksum,
    string? ActualChecksum,
    long ExpectedSize,
    long ActualSize,
    string Message,
    bool SourceModified = false);

public interface IHashingWriteStream : IAsyncDisposable, IDisposable
{
    Stream Stream { get; }
    ComputedHashes GetComputedHashes();
}

public interface IHashVerificationService
{
    IHashingWriteStream CreateHashingWriteStream(Stream inner, bool leaveOpen = false);
    Task<ComputedHashes> ComputeHashesAsync(Stream stream, CancellationToken cancellationToken = default);
    Task<ComputedHashes> ComputeFileHashesAsync(string filePath, CancellationToken cancellationToken = default);
    Task<VerificationResult> VerifyThreePointAsync(
        DriveFileMetadata sourceBefore,
        DriveFileMetadata sourceAfter,
        ComputedHashes localHashes,
        DriveFileMetadata? destinationMeta,
        Func<string, Stream, CancellationToken, Task>? streamSourceToSinkAsync = null,
        Func<string, Stream, CancellationToken, Task>? streamDestinationToSinkAsync = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Computes SHA-256 and MD5 hashes in a single constant-memory streaming pass and performs
/// strict 3-point verification (source, local temp file, destination) with source-modification detection.
/// </summary>
public sealed class HashVerificationService : IHashVerificationService
{
    private const int BufferSize = 262_144; // 256 KiB constant memory buffer

    public IHashingWriteStream CreateHashingWriteStream(Stream inner, bool leaveOpen = false) =>
        new HashingWriteStream(inner, leaveOpen);

    public async Task<ComputedHashes> ComputeHashesAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long totalBytes = 0;
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha256.AppendData(buffer, 0, bytesRead);
                md5.AppendData(buffer, 0, bytesRead);
                totalBytes += bytesRead;
            }

            var sha256Hex = Convert.ToHexStringLower(sha256.GetHashAndReset());
            var md5Hex = Convert.ToHexStringLower(md5.GetHashAndReset());
            return new ComputedHashes(totalBytes, sha256Hex, md5Hex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<ComputedHashes> ComputeFileHashesAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await ComputeHashesAsync(fs, cancellationToken).ConfigureAwait(false);
    }

    public static (ChecksumAlgorithm Algorithm, string? Checksum) SelectBestDriveChecksum(DriveFileMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        if (!string.IsNullOrWhiteSpace(metadata.Sha256Checksum))
        {
            return (ChecksumAlgorithm.Sha256, metadata.Sha256Checksum.Trim().ToLowerInvariant());
        }

        if (!string.IsNullOrWhiteSpace(metadata.Md5Checksum))
        {
            return (ChecksumAlgorithm.Md5, metadata.Md5Checksum.Trim().ToLowerInvariant());
        }

        return (ChecksumAlgorithm.StreamSha256, null);
    }

    public static bool HasSourceChanged(DriveFileMetadata before, DriveFileMetadata current)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(current);

        if (before.Size != current.Size)
        {
            return true;
        }

        if (before.ModifiedTime != current.ModifiedTime)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(before.Sha256Checksum) &&
            !string.IsNullOrWhiteSpace(current.Sha256Checksum) &&
            !string.Equals(before.Sha256Checksum, current.Sha256Checksum, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(before.Md5Checksum) &&
            !string.IsNullOrWhiteSpace(current.Md5Checksum) &&
            !string.Equals(before.Md5Checksum, current.Md5Checksum, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public async Task<VerificationResult> VerifyThreePointAsync(
        DriveFileMetadata sourceBefore,
        DriveFileMetadata sourceAfter,
        ComputedHashes localHashes,
        DriveFileMetadata? destinationMeta,
        Func<string, Stream, CancellationToken, Task>? streamSourceToSinkAsync = null,
        Func<string, Stream, CancellationToken, Task>? streamDestinationToSinkAsync = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceBefore);
        ArgumentNullException.ThrowIfNull(sourceAfter);
        ArgumentNullException.ThrowIfNull(localHashes);

        // 1. Detect source modification during transfer
        if (HasSourceChanged(sourceBefore, sourceAfter))
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: ChecksumAlgorithm.Sha256,
                ExpectedChecksum: null,
                ActualChecksum: localHashes.Sha256Hex,
                ExpectedSize: sourceBefore.Size ?? -1,
                ActualSize: localHashes.ByteCount,
                Message: CoreStrings.VerificationSourceModified,
                SourceModified: true);
        }

        if (!sourceBefore.Size.HasValue)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: ChecksumAlgorithm.Sha256,
                ExpectedChecksum: null,
                ActualChecksum: localHashes.Sha256Hex,
                ExpectedSize: -1,
                ActualSize: localHashes.ByteCount,
                Message: CoreStrings.VerificationMissingSize);
        }

        var expectedSize = sourceBefore.Size.Value;

        // 2. Verify local temp file size matches source
        if (localHashes.ByteCount != expectedSize)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: ChecksumAlgorithm.Sha256,
                ExpectedChecksum: null,
                ActualChecksum: localHashes.Sha256Hex,
                ExpectedSize: expectedSize,
                ActualSize: localHashes.ByteCount,
                Message: CoreStrings.Format(CoreStrings.VerificationSizeMismatch, expectedSize, localHashes.ByteCount));
        }

        // 3. Verify Source <-> Local Temp checksum
        var (sourceAlgo, sourceChecksum) = SelectBestDriveChecksum(sourceAfter);
        if (sourceChecksum is not null)
        {
            var localExpectedForSource = sourceAlgo == ChecksumAlgorithm.Sha256
                ? localHashes.Sha256Hex
                : localHashes.Md5Hex;

            if (!string.Equals(sourceChecksum, localExpectedForSource, StringComparison.OrdinalIgnoreCase))
            {
                return new VerificationResult(
                    IsVerified: false,
                    AlgorithmUsed: sourceAlgo,
                    ExpectedChecksum: sourceChecksum,
                    ActualChecksum: localExpectedForSource,
                    ExpectedSize: expectedSize,
                    ActualSize: localHashes.ByteCount,
                    Message: CoreStrings.Format(
                        CoreStrings.VerificationHashMismatch,
                        FormatAlgorithmLabel(sourceAlgo),
                        sourceChecksum,
                        localExpectedForSource));
            }
        }
        else
        {
            // Drive provided neither SHA-256 nor MD5 on source: stream source directly into IncrementalHash(SHA256) without writing to disk
            if (streamSourceToSinkAsync is null)
            {
                return new VerificationResult(
                    IsVerified: false,
                    AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
                    ExpectedChecksum: null,
                    ActualChecksum: localHashes.Sha256Hex,
                    ExpectedSize: expectedSize,
                    ActualSize: localHashes.ByteCount,
                    Message: CoreStrings.Format(
                        CoreStrings.VerificationHashMismatch,
                        FormatAlgorithmLabel(ChecksumAlgorithm.StreamSha256),
                        "N/A",
                        localHashes.Sha256Hex));
            }

            var streamedSource = await StreamAndComputeSha256Async(
                sink => streamSourceToSinkAsync(sourceAfter.Id, sink, cancellationToken)).ConfigureAwait(false);

            if (streamedSource.ByteCount != expectedSize)
            {
                return new VerificationResult(
                    IsVerified: false,
                    AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
                    ExpectedChecksum: null,
                    ActualChecksum: localHashes.Sha256Hex,
                    ExpectedSize: expectedSize,
                    ActualSize: streamedSource.ByteCount,
                    Message: CoreStrings.Format(CoreStrings.VerificationSizeMismatch, expectedSize, streamedSource.ByteCount));
            }

            if (!string.Equals(streamedSource.Sha256Hex, localHashes.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                return new VerificationResult(
                    IsVerified: false,
                    AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
                    ExpectedChecksum: streamedSource.Sha256Hex,
                    ActualChecksum: localHashes.Sha256Hex,
                    ExpectedSize: expectedSize,
                    ActualSize: localHashes.ByteCount,
                    Message: CoreStrings.Format(
                        CoreStrings.VerificationHashMismatch,
                        FormatAlgorithmLabel(ChecksumAlgorithm.StreamSha256),
                        streamedSource.Sha256Hex,
                        localHashes.Sha256Hex));
            }
        }

        // 4. Verify Destination metadata exists and matches size & checksum
        if (destinationMeta is null)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: sourceAlgo,
                ExpectedChecksum: localHashes.Sha256Hex,
                ActualChecksum: null,
                ExpectedSize: expectedSize,
                ActualSize: 0,
                Message: CoreStrings.VerificationDestinationMissing);
        }

        if (!destinationMeta.Size.HasValue)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: sourceAlgo,
                ExpectedChecksum: localHashes.Sha256Hex,
                ActualChecksum: null,
                ExpectedSize: expectedSize,
                ActualSize: 0,
                Message: CoreStrings.VerificationMissingSize);
        }

        if (destinationMeta.Size.Value != expectedSize)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: sourceAlgo,
                ExpectedChecksum: localHashes.Sha256Hex,
                ActualChecksum: null,
                ExpectedSize: expectedSize,
                ActualSize: destinationMeta.Size.Value,
                Message: CoreStrings.Format(CoreStrings.VerificationSizeMismatch, expectedSize, destinationMeta.Size.Value));
        }

        var destSha256 = string.IsNullOrWhiteSpace(destinationMeta.Sha256Checksum)
            ? null
            : destinationMeta.Sha256Checksum.Trim().ToLowerInvariant();
        var destMd5 = string.IsNullOrWhiteSpace(destinationMeta.Md5Checksum)
            ? null
            : destinationMeta.Md5Checksum.Trim().ToLowerInvariant();

        if (destSha256 is not null || destMd5 is not null)
        {
            if (destSha256 is not null &&
                !string.Equals(localHashes.Sha256Hex, destSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new VerificationResult(
                    IsVerified: false,
                    AlgorithmUsed: ChecksumAlgorithm.Sha256,
                    ExpectedChecksum: localHashes.Sha256Hex,
                    ActualChecksum: destSha256,
                    ExpectedSize: expectedSize,
                    ActualSize: destinationMeta.Size.Value,
                    Message: CoreStrings.Format(
                        CoreStrings.VerificationHashMismatch,
                        FormatAlgorithmLabel(ChecksumAlgorithm.Sha256),
                        localHashes.Sha256Hex,
                        destSha256));
            }

            if (destMd5 is not null &&
                !string.Equals(localHashes.Md5Hex, destMd5, StringComparison.OrdinalIgnoreCase))
            {
                return new VerificationResult(
                    IsVerified: false,
                    AlgorithmUsed: ChecksumAlgorithm.Md5,
                    ExpectedChecksum: localHashes.Md5Hex,
                    ActualChecksum: destMd5,
                    ExpectedSize: expectedSize,
                    ActualSize: destinationMeta.Size.Value,
                    Message: CoreStrings.Format(
                        CoreStrings.VerificationHashMismatch,
                        FormatAlgorithmLabel(ChecksumAlgorithm.Md5),
                        localHashes.Md5Hex,
                        destMd5));
            }

            ChecksumAlgorithm finalAlgo;
            string expectedChecksum;
            string actualChecksum;

            if (sourceAlgo == ChecksumAlgorithm.Sha256 && destSha256 is not null)
            {
                finalAlgo = ChecksumAlgorithm.Sha256;
                expectedChecksum = localHashes.Sha256Hex;
                actualChecksum = destSha256;
            }
            else if (sourceAlgo == ChecksumAlgorithm.StreamSha256 && destSha256 is not null)
            {
                finalAlgo = ChecksumAlgorithm.StreamSha256;
                expectedChecksum = localHashes.Sha256Hex;
                actualChecksum = destSha256;
            }
            else if (destMd5 is not null)
            {
                finalAlgo = ChecksumAlgorithm.Md5;
                expectedChecksum = localHashes.Md5Hex;
                actualChecksum = destMd5;
            }
            else
            {
                // Source provided only MD5 while destination provided only SHA-256 (verified both against localHashes)
                finalAlgo = ChecksumAlgorithm.Sha256;
                expectedChecksum = localHashes.Sha256Hex;
                actualChecksum = destSha256!;
            }

            return new VerificationResult(
                IsVerified: true,
                AlgorithmUsed: finalAlgo,
                ExpectedChecksum: expectedChecksum,
                ActualChecksum: actualChecksum,
                ExpectedSize: expectedSize,
                ActualSize: destinationMeta.Size.Value,
                Message: CoreStrings.VerificationPassed);
        }

        // Destination lacks Drive checksum: stream destination directly into IncrementalHash(SHA256) with zero disk writes
        if (streamDestinationToSinkAsync is null)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
                ExpectedChecksum: localHashes.Sha256Hex,
                ActualChecksum: null,
                ExpectedSize: expectedSize,
                ActualSize: destinationMeta.Size.Value,
                Message: CoreStrings.Format(
                    CoreStrings.VerificationHashMismatch,
                    FormatAlgorithmLabel(ChecksumAlgorithm.StreamSha256),
                    localHashes.Sha256Hex,
                    "N/A"));
        }

        var streamedDest = await StreamAndComputeSha256Async(
            sink => streamDestinationToSinkAsync(destinationMeta.Id, sink, cancellationToken)).ConfigureAwait(false);

        if (streamedDest.ByteCount != expectedSize)
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
                ExpectedChecksum: localHashes.Sha256Hex,
                ActualChecksum: streamedDest.Sha256Hex,
                ExpectedSize: expectedSize,
                ActualSize: streamedDest.ByteCount,
                Message: CoreStrings.Format(CoreStrings.VerificationSizeMismatch, expectedSize, streamedDest.ByteCount));
        }

        if (!string.Equals(localHashes.Sha256Hex, streamedDest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            return new VerificationResult(
                IsVerified: false,
                AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
                ExpectedChecksum: localHashes.Sha256Hex,
                ActualChecksum: streamedDest.Sha256Hex,
                ExpectedSize: expectedSize,
                ActualSize: streamedDest.ByteCount,
                Message: CoreStrings.Format(
                    CoreStrings.VerificationHashMismatch,
                    FormatAlgorithmLabel(ChecksumAlgorithm.StreamSha256),
                    localHashes.Sha256Hex,
                    streamedDest.Sha256Hex));
        }

        return new VerificationResult(
            IsVerified: true,
            AlgorithmUsed: ChecksumAlgorithm.StreamSha256,
            ExpectedChecksum: localHashes.Sha256Hex,
            ActualChecksum: streamedDest.Sha256Hex,
            ExpectedSize: expectedSize,
            ActualSize: streamedDest.ByteCount,
            Message: CoreStrings.VerificationPassed);
    }

    public static async Task<(long ByteCount, string Sha256Hex)> StreamAndComputeSha256Async(
        Func<Stream, Task> writeToSinkAsync)
    {
        ArgumentNullException.ThrowIfNull(writeToSinkAsync);

        await using var hashSink = new IncrementalSha256SinkStream();
        await writeToSinkAsync(hashSink).ConfigureAwait(false);
        return (hashSink.BytesWritten, hashSink.GetFinalSha256Hex());
    }

    private static string FormatAlgorithmLabel(ChecksumAlgorithm algorithm) => algorithm switch
    {
        ChecksumAlgorithm.Sha256 => "SHA-256",
        ChecksumAlgorithm.Md5 => "MD5",
        ChecksumAlgorithm.StreamSha256 => "SHA-256 (Stream)",
        _ => algorithm.ToString()
    };

    private sealed class IncrementalSha256SinkStream : Stream
    {
        private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _bytesWritten;

        public long BytesWritten => _bytesWritten;

        public string GetFinalSha256Hex() => Convert.ToHexStringLower(_sha256.GetHashAndReset());

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _bytesWritten;
        public override long Position
        {
            get => _bytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _sha256.AppendData(buffer, offset, count);
            _bytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _sha256.AppendData(buffer);
            _bytesWritten += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sha256.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Wraps a writable destination stream (such as <c>QuotaEnforcingStream</c>) and computes SHA-256 and MD5
/// simultaneously in a single streaming pass during download, avoiding a full second disk read pass.
/// </summary>
public sealed class HashingWriteStream : Stream, IHashingWriteStream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
    private long _bytesWritten;
    private ComputedHashes? _finalizedHashes;

    public Stream Stream => this;

    public HashingWriteStream(Stream inner, bool leaveOpen = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (!inner.CanWrite)
        {
            throw new ArgumentException("Inner stream must be writable.", nameof(inner));
        }

        _leaveOpen = leaveOpen;
    }

    public long BytesWritten => _bytesWritten;

    public ComputedHashes GetComputedHashes()
    {
        if (_finalizedHashes is not null)
        {
            return _finalizedHashes;
        }

        _finalizedHashes = new ComputedHashes(
            _bytesWritten,
            Convert.ToHexStringLower(_sha256.GetHashAndReset()),
            Convert.ToHexStringLower(_md5.GetHashAndReset()));
        return _finalizedHashes;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _bytesWritten;
    public override long Position
    {
        get => _bytesWritten;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
        _sha256.AppendData(buffer, offset, count);
        _md5.AppendData(buffer, offset, count);
        _bytesWritten += count;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _inner.Write(buffer);
        _sha256.AppendData(buffer);
        _md5.AppendData(buffer);
        _bytesWritten += buffer.Length;
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        _sha256.AppendData(buffer, offset, count);
        _md5.AppendData(buffer, offset, count);
        _bytesWritten += count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _sha256.AppendData(buffer.Span);
        _md5.AppendData(buffer.Span);
        _bytesWritten += buffer.Length;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sha256.Dispose();
            _md5.Dispose();
            if (!_leaveOpen)
            {
                _inner.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        _sha256.Dispose();
        _md5.Dispose();
        if (!_leaveOpen)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
