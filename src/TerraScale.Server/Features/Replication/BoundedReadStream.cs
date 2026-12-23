using TerraScale.Storage;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BoundedReadWithinLimit(long BytesRead);

public readonly record struct BoundedReadOverLimit(long LimitBytes);

public readonly union BoundedReadState(BoundedReadWithinLimit, BoundedReadOverLimit);

public sealed class BoundedReadStream(Stream inner, long maxBytes, TimeSpan idleTimeout, TimeProvider timeProvider) : ForwardReadStream
{
    private long _bytesRead;
    private bool _exceeded;

    public BoundedReadState State => _exceeded ? new BoundedReadOverLimit(maxBytes) : new BoundedReadWithinLimit(_bytesRead);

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
