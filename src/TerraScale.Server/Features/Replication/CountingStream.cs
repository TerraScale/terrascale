namespace TerraScale.Server.Features.Replication;

public sealed class CountingStream(Stream inner) : Stream
{
    private Stream _inner = inner;
    private long _bytesRead;
    private long _bytesWritten;

    public long BytesRead => Volatile.Read(ref _bytesRead);

    public long BytesWritten => Volatile.Read(ref _bytesWritten);

    internal void Reset(Stream? inner)
    {
        _inner = inner!;
        Volatile.Write(ref _bytesRead, 0);
        Volatile.Write(ref _bytesWritten, 0);
    }

    public override bool CanRead => _inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => _inner.CanWrite;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => Counted(_inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Counted(_inner.Read(buffer));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var vt = _inner.ReadAsync(buffer, cancellationToken);
        if (vt.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(Counted(vt.Result));
        }

        return ReadSlowAsync(vt);
    }

    private async ValueTask<int> ReadSlowAsync(ValueTask<int> vt) => Counted(await vt);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
        if (count > 0)
        {
            Volatile.Write(ref _bytesWritten, _bytesWritten + count);
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _inner.Write(buffer);
        if (buffer.Length > 0)
        {
            Volatile.Write(ref _bytesWritten, _bytesWritten + buffer.Length);
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var vt = _inner.WriteAsync(buffer, cancellationToken);
        if (vt.IsCompletedSuccessfully)
        {
            vt.GetAwaiter().GetResult();
            if (buffer.Length > 0)
            {
                Volatile.Write(ref _bytesWritten, _bytesWritten + buffer.Length);
            }

            return ValueTask.CompletedTask;
        }

        return WriteSlowAsync(vt, buffer.Length);
    }

    private async ValueTask WriteSlowAsync(ValueTask vt, int count)
    {
        await vt;
        if (count > 0)
        {
            Volatile.Write(ref _bytesWritten, _bytesWritten + count);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private int Counted(int read)
    {
        if (read > 0)
        {
            Volatile.Write(ref _bytesRead, _bytesRead + read);
        }

        return read;
    }
}
