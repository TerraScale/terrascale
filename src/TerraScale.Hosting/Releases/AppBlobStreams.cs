using System.IO.Compression;

namespace TerraScale.Hosting;

public sealed class BoundedReadStream(Stream inner, long maxBytes, bool leaveOpen = true) : Stream
{
    private long _bytesRead;

    public long BytesRead => _bytesRead;
    public bool Exceeded { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (Exceeded || buffer.IsEmpty)
        {
            return 0;
        }

        var remaining = maxBytes - _bytesRead;
        var limit = remaining < buffer.Length ? (int)Math.Min(buffer.Length, remaining + 1) : buffer.Length;
        var read = inner.Read(buffer[..limit]);
        return RecordRead(read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Exceeded || buffer.IsEmpty)
        {
            return 0;
        }

        var remaining = maxBytes - _bytesRead;
        var limit = remaining < buffer.Length ? (int)Math.Min(buffer.Length, remaining + 1) : buffer.Length;
        var read = await inner.ReadAsync(buffer[..limit], cancellationToken).ConfigureAwait(false);
        return RecordRead(read);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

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

    private int RecordRead(int read)
    {
        if (read <= 0)
        {
            return 0;
        }

        if (_bytesRead + read > maxBytes)
        {
            Exceeded = true;
            return 0;
        }

        _bytesRead += read;
        return read;
    }
}

public sealed class BoundedGzipStream : Stream
{
    private readonly BoundedReadStream _encoded;
    private readonly GZipStream _gzip;
    private readonly long _maxDecodedBytes;
    private readonly bool _leaveOpen;
    private readonly Stream _source;
    private long _decodedBytes;

    public BoundedGzipStream(Stream source, long maxDecodedBytes, long maxEncodedBytes, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _maxDecodedBytes = maxDecodedBytes;
        _leaveOpen = leaveOpen;
        _encoded = new BoundedReadStream(source, maxEncodedBytes, leaveOpen: true);
        _gzip = new GZipStream(_encoded, CompressionMode.Decompress, leaveOpen: true);
    }

    public long DecodedBytes => _decodedBytes;
    public long EncodedBytes => _encoded.BytesRead;
    public bool DecodedExceeded { get; private set; }
    public bool EncodedExceeded => _encoded.Exceeded;
    public bool InvalidData { get; private set; }
    public bool AnyExceeded => DecodedExceeded || EncodedExceeded;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _decodedBytes;
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (DecodedExceeded || EncodedExceeded || InvalidData || buffer.IsEmpty)
        {
            return 0;
        }

        try
        {
            var remaining = _maxDecodedBytes - _decodedBytes;
            var limit = remaining < buffer.Length ? (int)Math.Min(buffer.Length, remaining + 1) : buffer.Length;
            var read = _gzip.Read(buffer[..limit]);
            if (_encoded.Exceeded)
            {
                return 0;
            }
            return RecordRead(read);
        }
        catch (InvalidDataException)
        {
            if (!_encoded.Exceeded)
            {
                InvalidData = true;
            }
            return 0;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (DecodedExceeded || EncodedExceeded || InvalidData || buffer.IsEmpty)
        {
            return 0;
        }

        try
        {
            var remaining = _maxDecodedBytes - _decodedBytes;
            var limit = remaining < buffer.Length ? (int)Math.Min(buffer.Length, remaining + 1) : buffer.Length;
            var read = await _gzip.ReadAsync(buffer[..limit], cancellationToken).ConfigureAwait(false);
            if (_encoded.Exceeded)
            {
                return 0;
            }
            return RecordRead(read);
        }
        catch (InvalidDataException)
        {
            if (!_encoded.Exceeded)
            {
                InvalidData = true;
            }
            return 0;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gzip.Dispose();
            _encoded.Dispose();
            if (!_leaveOpen)
            {
                _source.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _gzip.DisposeAsync().ConfigureAwait(false);
        await _encoded.DisposeAsync().ConfigureAwait(false);
        if (!_leaveOpen)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private int RecordRead(int read)
    {
        if (read <= 0)
        {
            return 0;
        }

        if (_decodedBytes + read > _maxDecodedBytes)
        {
            DecodedExceeded = true;
            return 0;
        }

        _decodedBytes += read;
        return read;
    }
}
