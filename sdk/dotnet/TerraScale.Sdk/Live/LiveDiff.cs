using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace TerraScale.Sdk;

internal sealed class LiveOpFactory<TRow, TOp>(
    Func<string, string?, TRow, TOp> inserted,
    Func<string, TRow, IReadOnlyList<LiveFieldPatch>, TOp> updated,
    Func<string, TOp> removed,
    Func<string, string?, TOp> moved)
{
    public TOp Inserted(string id, string? afterId, TRow row) => inserted(id, afterId, row);

    public TOp Updated(string id, TRow row, IReadOnlyList<LiveFieldPatch> patches) => updated(id, row, patches);

    public TOp Removed(string id) => removed(id);

    public TOp Moved(string id, string? afterId) => moved(id, afterId);
}

internal static class LiveDiff
{
    private static readonly IReadOnlyList<LiveFieldPatch> NoPatches = [];

    public static List<TOp> Compute<TRow, TOp>(
        IReadOnlyList<LiveRow<TRow>> previous,
        IReadOnlyList<LiveRow<TRow>> next,
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches,
        LiveOpFactory<TRow, TOp> factory)
    {
        var ops = new List<TOp>();
        var nextIndex = new Dictionary<string, int>(next.Count, StringComparer.Ordinal);
        for (var i = 0; i < next.Count; i++)
        {
            nextIndex[next[i].Id] = i;
        }
        var previousById = new Dictionary<string, LiveRow<TRow>>(previous.Count, StringComparer.Ordinal);
        var kept = new List<int>(previous.Count);
        foreach (var row in previous)
        {
            previousById[row.Id] = row;
            if (nextIndex.TryGetValue(row.Id, out var position))
            {
                kept.Add(position);
            }
            else
            {
                ops.Add(factory.Removed(row.Id));
            }
        }
        var stable = StablePositions(kept);
        for (var i = 0; i < next.Count; i++)
        {
            var row = next[i];
            var afterId = i == 0 ? null : next[i - 1].Id;
            if (!previousById.TryGetValue(row.Id, out var old))
            {
                ops.Add(factory.Inserted(row.Id, afterId, row.Row));
                continue;
            }
            if (!stable.Contains(i))
            {
                ops.Add(factory.Moved(row.Id, afterId));
            }
            if (!string.Equals(old.Hash, row.Hash, StringComparison.Ordinal))
            {
                ops.Add(factory.Updated(row.Id, row.Row, patches.TryGetValue(row.Id, out var rowPatches) ? rowPatches : NoPatches));
            }
        }
        return ops;
    }

    private static HashSet<int> StablePositions(List<int> sequence)
    {
        var tails = new List<int>();
        var parents = new int[sequence.Count];
        for (var i = 0; i < sequence.Count; i++)
        {
            var value = sequence[i];
            var low = 0;
            var high = tails.Count;
            while (low < high)
            {
                var middle = (low + high) >>> 1;
                if (sequence[tails[middle]] < value)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            parents[i] = low > 0 ? tails[low - 1] : -1;
            if (low == tails.Count)
            {
                tails.Add(i);
            }
            else
            {
                tails[low] = i;
            }
        }
        var stable = new HashSet<int>();
        for (var k = tails.Count > 0 ? tails[^1] : -1; k >= 0; k = parents[k])
        {
            stable.Add(sequence[k]);
        }
        return stable;
    }
}

internal readonly record struct LiveConverted<TRow>(TRow? Row, string? Error)
    where TRow : class;

internal sealed record LiveProjected<TRow, TOp>(
    IReadOnlyList<TRow> Items,
    IReadOnlyDictionary<string, TRow> ById,
    IReadOnlyList<TOp> Ops,
    string? ConversionError);

internal sealed class LiveRowsProjection<TRow, TOp>(LiveOpFactory<TRow, TOp> factory, Func<StoredDocument, LiveConverted<TRow>> convert)
    where TRow : class
{
    private IReadOnlyList<LiveRow<TRow>> _rows = [];
    private Dictionary<string, LiveRow<TRow>> _byId = new(StringComparer.Ordinal);

    public LiveProjected<TRow, TOp> Project(LiveRowsSnapshot snapshot)
    {
        var rows = new List<LiveRow<TRow>>(snapshot.Rows.Count);
        var byId = new Dictionary<string, LiveRow<TRow>>(snapshot.Rows.Count, StringComparer.Ordinal);
        string? conversionError = null;
        foreach (var row in snapshot.Rows)
        {
            if (_byId.TryGetValue(row.Id, out var cached) && string.Equals(cached.Hash, row.Hash, StringComparison.Ordinal))
            {
                rows.Add(cached);
                byId[row.Id] = cached;
                continue;
            }
            var converted = convert(row.Row);
            if (converted.Row is { } value)
            {
                var projected = new LiveRow<TRow>(row.Id, row.Hash, value);
                rows.Add(projected);
                byId[row.Id] = projected;
            }
            else
            {
                conversionError ??= converted.Error;
            }
        }
        var ops = LiveDiff.Compute(_rows, rows, snapshot.Patches, factory);
        _rows = rows;
        _byId = byId;
        var items = new TRow[rows.Count];
        var index = new Dictionary<string, TRow>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            items[i] = rows[i].Row;
            index[rows[i].Id] = rows[i].Row;
        }
        return new LiveProjected<TRow, TOp>(items, index, ops, conversionError);
    }
}

internal sealed class LiveFeed<TChange>
{
    private readonly Lock _gate = new();
    private readonly List<Channel<TChange>> _subscribers = [];
    private bool _completed;

    public Channel<TChange> Subscribe(IEnumerable<TChange> initial)
    {
        var channel = Channel.CreateUnbounded<TChange>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        lock (_gate)
        {
            foreach (var item in initial)
            {
                channel.Writer.TryWrite(item);
            }
            if (_completed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                _subscribers.Add(channel);
            }
        }
        return channel;
    }

    public void Write(TChange change)
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(change);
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

    public async IAsyncEnumerable<TChange> ReadAsync(Channel<TChange> channel, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var change in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return change;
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

internal static class LiveEvents
{
    public static void Raise(Action? handlers)
    {
        if (handlers is null)
        {
            return;
        }
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }
}
