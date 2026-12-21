using System.Buffers;
using System.Net;

namespace DriveCopy.Core.Drive;

/// <summary>
/// Zero-copy retriable <see cref="HttpContent"/> that streams a byte slice <c>[offset, offset + length)</c>
/// directly from a seekable stream factory in 256 KiB buffers and reports incremental upload progress.
/// </summary>
public sealed class StreamSliceHttpContent : HttpContent, IRetriableHttpContent
{
    private const int CopyBufferSize = 262_144; // 256 KiB

    private readonly Func<Stream> _openStreamFunc;
    private readonly long _offset;
    private readonly int _length;
    private readonly IProgress<long>? _bytesSentProgress;

    public StreamSliceHttpContent(
        Func<Stream> openStreamFunc,
        long offset,
        int length,
        IProgress<long>? bytesSentProgress = null)
    {
        _openStreamFunc = openStreamFunc ?? throw new ArgumentNullException(nameof(openStreamFunc));
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        _offset = offset;
        _length = length;
        _bytesSentProgress = bytesSentProgress;
    }

    public HttpContent CreateRetryContent()
    {
        var clone = new StreamSliceHttpContent(_openStreamFunc, _offset, _length, _bytesSentProgress);
        foreach (var header in Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);

    protected override async Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context,
        CancellationToken cancellationToken)
    {
        if (_length == 0)
        {
            _bytesSentProgress?.Report(0);
            return;
        }

        await using var source = _openStreamFunc();
        if (source.CanSeek && source.Position != _offset)
        {
            source.Seek(_offset, SeekOrigin.Begin);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            var remaining = _length;
            long sent = 0;
            while (remaining > 0)
            {
                var toRead = Math.Min(CopyBufferSize, remaining);
                var read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF reading upload slice at offset {_offset + sent}.");
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
                sent += read;
                _bytesSentProgress?.Report(sent);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    protected override void SerializeToStream(
        Stream stream,
        TransportContext? context,
        CancellationToken cancellationToken)
    {
        if (_length == 0)
        {
            _bytesSentProgress?.Report(0);
            return;
        }

        using var source = _openStreamFunc();
        if (source.CanSeek && source.Position != _offset)
        {
            source.Seek(_offset, SeekOrigin.Begin);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            var remaining = _length;
            long sent = 0;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = Math.Min(CopyBufferSize, remaining);
                var read = source.Read(buffer, 0, toRead);
                if (read == 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF reading upload slice at offset {_offset + sent}.");
                }

                stream.Write(buffer, 0, read);
                remaining -= read;
                sent += read;
                _bytesSentProgress?.Report(sent);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
