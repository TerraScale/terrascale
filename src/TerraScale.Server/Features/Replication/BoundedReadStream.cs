namespace TerraScale.Server.Features.Replication;

public readonly record struct BoundedReadWithinLimit(long BytesRead);

public readonly record struct BoundedReadOverLimit(long LimitBytes);

public readonly union BoundedReadState(BoundedReadWithinLimit, BoundedReadOverLimit);

public sealed class BoundedReadStream(Stream inner, long maxBytes, TimeSpan idleTimeout, TimeProvider timeProvider) : Stream
{
    private long _bytesRead;
    private bool _exceeded;

    public long BytesRead => _bytesRead;

    public BoundedReadState State => _exceeded ? new BoundedReadOverLimit(maxBytes) : new BoundedReadWithinLimit(_bytesRead);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer) => _exceeded ? 0 : Counted(inner.Read(buffer));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_exceeded)
        {
            return 0;
        }

        if (idleTimeout == Timeout.InfiniteTimeSpan)
        {
            return Counted(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        }

        using var idle = new CancellationTokenSource(idleTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
        return Counted(await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private int Counted(int read)
    {
        if (read > maxBytes - _bytesRead)
        {
            _exceeded = true;
            return 0;
        }

        _bytesRead += read;
        return read;
    }
}
