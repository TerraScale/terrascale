using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace TerraScale.Server.Features.Replication;

internal interface IReplicationQueueItem
{
    long EstimatedBytes { get; }
}

internal sealed class ReplicationQueue<T>(int capacity, long maxQueuedBytes) where T : IReplicationQueueItem
{
    private readonly Channel<T> _pending = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private long _queuedBytes;

    public bool TryEnqueue(T item)
    {
        if (!TryReserveBytes(item.EstimatedBytes))
        {
            return false;
        }

        if (_pending.Writer.TryWrite(item))
        {
            return true;
        }

        ReleaseBytes(item.EstimatedBytes);
        return false;
    }

    public ValueTask<bool> WaitForWorkAsync(CancellationToken cancellationToken) =>
        _pending.Reader.WaitToReadAsync(cancellationToken);

    public bool TryDequeue([MaybeNullWhen(false)] out T item)
    {
        if (!_pending.Reader.TryRead(out item))
        {
            return false;
        }

        ReleaseBytes(item.EstimatedBytes);
        return true;
    }

    public void Complete() => _pending.Writer.TryComplete();

    private bool TryReserveBytes(long bytes)
    {
        while (true)
        {
            var current = Volatile.Read(ref _queuedBytes);
            if (current > 0 && current + bytes > maxQueuedBytes)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _queuedBytes, current + bytes, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseBytes(long bytes)
    {
        var remaining = Interlocked.Add(ref _queuedBytes, -bytes);
        if (remaining < 0)
        {
            Interlocked.CompareExchange(ref _queuedBytes, 0, remaining);
        }
    }
}
