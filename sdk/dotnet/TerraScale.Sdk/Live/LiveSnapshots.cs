using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace TerraScale.Sdk;

internal sealed class LiveSnapshotSignal
{
    private static readonly BoundedChannelOptions Options = new(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    };

    private readonly Lock _gate = new();
    private readonly List<Channel<bool>> _subscribers = [];
    private bool _completed;

    public void Notify()
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(true);
            }
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryComplete();
            }
            _subscribers.Clear();
        }
    }

    public async IAsyncEnumerable<TResult> ReadAsync<TResult>(
        Func<TResult> current,
        Func<TResult, TResult, bool> unchanged,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TResult : class
    {
        var channel = Channel.CreateBounded<bool>(Options);
        channel.Writer.TryWrite(true);
        lock (_gate)
        {
            if (_completed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                _subscribers.Add(channel);
            }
        }
        try
        {
            TResult? last = null;
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out _))
                {
                }
                var snapshot = current();
                if (last is not null && (ReferenceEquals(snapshot, last) || unchanged(last, snapshot)))
                {
                    continue;
                }
                last = snapshot;
                yield return snapshot;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(channel);
            }
            channel.Writer.TryComplete();
        }
    }
}

internal static class LiveSnapshotComparer
{
    public static bool Unchanged<TItem>(
        IReadOnlyList<TItem> previousItems,
        IReadOnlyList<TItem> currentItems,
        (long? Total, LiveStatus Status, LiveWatermark? Watermark, LiveError? Error) previous,
        (long? Total, LiveStatus Status, LiveWatermark? Watermark, LiveError? Error) current)
        where TItem : class
    {
        if (previous.Total != current.Total
            || previous.Status != current.Status
            || !Equals(previous.Error, current.Error)
            || !ReferenceEquals(previous.Watermark, current.Watermark)
            || previousItems.Count != currentItems.Count)
        {
            return false;
        }
        if (ReferenceEquals(previousItems, currentItems))
        {
            return true;
        }
        for (var index = 0; index < currentItems.Count; index++)
        {
            if (!ReferenceEquals(previousItems[index], currentItems[index]))
            {
                return false;
            }
        }
        return true;
    }
}
