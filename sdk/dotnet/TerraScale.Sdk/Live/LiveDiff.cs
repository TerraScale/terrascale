using System.Collections;
using System.Collections.Immutable;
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

internal sealed class LiveItems<TRow>(LiveRow<TRow>[] rows) : IList<TRow>, IReadOnlyList<TRow>
{
    public static LiveItems<TRow> Empty { get; } = new([]);

    public int Count => rows.Length;

    public bool IsReadOnly => true;

    public TRow this[int index]
    {
        get => rows[index].Row;
        set => throw new NotSupportedException();
    }

    public int IndexOf(TRow item)
    {
        for (var i = 0; i < rows.Length; i++)
        {
            if (EqualityComparer<TRow>.Default.Equals(rows[i].Row, item))
            {
                return i;
            }
        }
        return -1;
    }

    public bool Contains(TRow item) => IndexOf(item) >= 0;

    public void CopyTo(TRow[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows.Length, array.Length - arrayIndex, nameof(array));
        for (var i = 0; i < rows.Length; i++)
        {
            array[arrayIndex + i] = rows[i].Row;
        }
    }

    public IEnumerator<TRow> GetEnumerator()
    {
        for (var i = 0; i < rows.Length; i++)
        {
            yield return rows[i].Row;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Add(TRow item) => throw new NotSupportedException();

    public void Clear() => throw new NotSupportedException();

    public void Insert(int index, TRow item) => throw new NotSupportedException();

    public bool Remove(TRow item) => throw new NotSupportedException();

    public void RemoveAt(int index) => throw new NotSupportedException();
}

internal sealed class LiveRowsProjection<TRow, TOp>(LiveOpFactory<TRow, TOp> factory, Func<StoredDocument, LiveConverted<TRow>> convert)
    where TRow : class
{
    private static readonly IReadOnlyList<LiveFieldPatch> NoPatches = [];

    private static readonly ImmutableDictionary<string, TRow> EmptyIndex =
        ImmutableDictionary.Create<string, TRow>(StringComparer.Ordinal, ReferenceEqualityComparer.Instance);

    private LiveRow<TRow>[] _published = [];
    private LiveItems<TRow> _items = LiveItems<TRow>.Empty;
    private ImmutableDictionary<string, TRow> _index = EmptyIndex;
    private IReadOnlyDictionary<string, TRow> _byId = new LiveById<TRow>([], EmptyIndex);
    private long _stamp;
    private bool _exact;

    public LiveProjected<TRow, TOp> Project(LiveRowsSnapshot snapshot) => snapshot.Source switch
    {
        LiveRowsFull full => ProjectFull(full.Rows, full.Exact, snapshot.Patches),
        LiveRowsIncremental incremental => ProjectIncremental(incremental.Journal, snapshot.Patches),
    };

    private LiveProjected<TRow, TOp> ProjectIncremental(
        LiveJournal journal,
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches)
    {
        if (!_exact)
        {
            return ProjectFull(journal.Rows(), true, patches);
        }
        var order = journal.Order;
        var touched = journal.Touched;
        if (touched.Count == 0 && order.Count == _published.Length)
        {
            return new LiveProjected<TRow, TOp>(_items, _byId, [], null);
        }
        string? repositioned = null;
        foreach (var (id, touch) in touched)
        {
            if (touch.Existed && touch.Repositioned && journal.Contains(id))
            {
                if (repositioned is not null)
                {
                    return ProjectFull(journal.Rows(), true, patches);
                }
                repositioned = id;
            }
        }
        var epoch = journal.Epoch;
        var stamp = _stamp;
        var rows = new LiveRow<TRow>[order.Count];
        List<int>? changed = null;
        List<int>? converted = null;
        var repositionedAt = -1;
        for (var i = 0; i < rows.Length; i++)
        {
            var slot = order[i];
            var value = slot.ProjectedStamp == stamp && string.Equals(slot.ProjectedHash, slot.Hash, StringComparison.Ordinal)
                ? slot.Projected as TRow
                : null;
            if (value is null)
            {
                if (!Reusable(slot, epoch, touched) || !_index.TryGetValue(slot.Id, out value))
                {
                    if (convert(slot.Document).Row is not { } fresh)
                    {
                        return ProjectFull(journal.Rows(), true, patches);
                    }
                    value = fresh;
                    (converted ??= []).Add(i);
                }
                slot.Projected = value;
                slot.ProjectedHash = slot.Hash;
                slot.ProjectedStamp = stamp;
            }
            rows[i] = new LiveRow<TRow>(slot.Id, slot.Hash, value);
            if (slot.Epoch == epoch)
            {
                (changed ??= new List<int>(touched.Count)).Add(i);
                if (repositioned is not null && string.Equals(slot.Id, repositioned, StringComparison.Ordinal))
                {
                    repositionedAt = i;
                }
            }
        }
        var moved = repositionedAt < 0 ? -1 : MovedPosition(journal, repositionedAt);
        if (moved >= 0 && order[moved].Epoch != epoch)
        {
            changed ??= [];
            changed.Insert(~changed.BinarySearch(moved), moved);
        }
        var ops = new List<TOp>(touched.Count + 1);
        ImmutableDictionary<string, TRow>.Builder? index = null;
        AppendRemoved(journal, ops, ref index);
        if (changed is not null)
        {
            foreach (var i in changed)
            {
                var slot = order[i];
                var row = rows[i].Row;
                var afterId = i == 0 ? null : order[i - 1].Id;
                touched.TryGetValue(slot.Id, out var touch);
                if (touch is { Existed: false })
                {
                    ops.Add(factory.Inserted(slot.Id, afterId, row));
                    continue;
                }
                if (i == moved)
                {
                    ops.Add(factory.Moved(slot.Id, afterId));
                }
                if (touch is not null && !string.Equals(touch.HashBefore, slot.Hash, StringComparison.Ordinal))
                {
                    ops.Add(factory.Updated(slot.Id, row, patches.TryGetValue(slot.Id, out var rowPatches) ? rowPatches : NoPatches));
                }
            }
        }
        if (converted is not null)
        {
            index ??= _index.ToBuilder();
            foreach (var i in converted)
            {
                index[rows[i].Id] = rows[i].Row;
            }
        }
        return Commit(rows, index?.ToImmutable() ?? _index, null, ops, null, exact: true);
    }

    private static bool Reusable(LiveSlot slot, long epoch, IReadOnlyDictionary<string, LiveTouch> touched) =>
        slot.Epoch != epoch
        || (touched.TryGetValue(slot.Id, out var touch) && touch.Existed && string.Equals(touch.HashBefore, slot.Hash, StringComparison.Ordinal));

    private static bool Retained(IReadOnlyDictionary<string, LiveTouch> touched, string id) =>
        !touched.TryGetValue(id, out var touch) || touch.Existed;

    private void AppendRemoved(LiveJournal journal, List<TOp> ops, ref ImmutableDictionary<string, TRow>.Builder? index)
    {
        List<KeyValuePair<int, string>>? removed = null;
        foreach (var (id, touch) in journal.Touched)
        {
            if (touch.Existed && !journal.Contains(id))
            {
                (removed ??= []).Add(new KeyValuePair<int, string>(PreviousIndex(id), id));
            }
        }
        if (removed is null)
        {
            return;
        }
        if (removed.Count > 1)
        {
            removed.Sort(static (left, right) => left.Key.CompareTo(right.Key));
        }
        index ??= _index.ToBuilder();
        foreach (var (_, id) in removed)
        {
            index.Remove(id);
            ops.Add(factory.Removed(id));
        }
    }

    private int MovedPosition(LiveJournal journal, int position)
    {
        var order = journal.Order;
        var touched = journal.Touched;
        string? current = null;
        for (var i = position - 1; i >= 0; i--)
        {
            if (Retained(touched, order[i].Id))
            {
                current = order[i].Id;
                break;
            }
        }
        var previous = PreviousIndex(order[position].Id);
        if (previous == int.MaxValue)
        {
            return position;
        }
        string? before = null;
        for (var i = previous - 1; i >= 0; i--)
        {
            if (journal.Contains(_published[i].Id))
            {
                before = _published[i].Id;
                break;
            }
        }
        if (string.Equals(before, current, StringComparison.Ordinal))
        {
            return -1;
        }
        if (before is null)
        {
            return position;
        }
        for (var i = position + 1; i < order.Count; i++)
        {
            if (Retained(touched, order[i].Id))
            {
                return string.Equals(order[i].Id, before, StringComparison.Ordinal) ? i : position;
            }
        }
        return position;
    }

    private int PreviousIndex(string id)
    {
        for (var i = 0; i < _published.Length; i++)
        {
            if (string.Equals(_published[i].Id, id, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return int.MaxValue;
    }

    private LiveProjected<TRow, TOp> ProjectFull(
        IReadOnlyList<LiveRow<StoredDocument>> source,
        bool exact,
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches)
    {
        var cache = new Dictionary<string, LiveRow<TRow>>(_published.Length, StringComparer.Ordinal);
        foreach (var row in _published)
        {
            cache[row.Id] = row;
        }
        var rows = new List<LiveRow<TRow>>(source.Count);
        string? conversionError = null;
        foreach (var row in source)
        {
            if (cache.TryGetValue(row.Id, out var cached) && string.Equals(cached.Hash, row.Hash, StringComparison.Ordinal))
            {
                rows.Add(cached);
                continue;
            }
            var converted = convert(row.Row);
            if (converted.Row is { } value)
            {
                rows.Add(new LiveRow<TRow>(row.Id, row.Hash, value));
            }
            else
            {
                conversionError ??= converted.Error;
            }
        }
        var ops = LiveDiff.Compute(_published, rows, patches, factory);
        var index = EmptyIndex.ToBuilder();
        foreach (var row in rows)
        {
            index[row.Id] = row.Row;
        }
        _stamp = LiveProjectionStamp.Next();
        LiveRow<TRow>[] published = [.. rows];
        var unique = index.Count == published.Length;
        return Commit(
            published,
            index.ToImmutable(),
            unique ? null : Ordered(published),
            ops,
            conversionError,
            exact && unique && conversionError is null);
    }

    private static Dictionary<string, TRow> Ordered(LiveRow<TRow>[] rows)
    {
        var byId = new Dictionary<string, TRow>(rows.Length, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            byId[row.Id] = row.Row;
        }
        return byId;
    }

    private LiveProjected<TRow, TOp> Commit(
        LiveRow<TRow>[] rows,
        ImmutableDictionary<string, TRow> index,
        IReadOnlyDictionary<string, TRow>? byId,
        IReadOnlyList<TOp> ops,
        string? conversionError,
        bool exact)
    {
        _published = rows;
        _items = rows.Length == 0 ? LiveItems<TRow>.Empty : new LiveItems<TRow>(rows);
        _index = index;
        _byId = byId ?? new LiveById<TRow>(rows, index);
        _exact = exact;
        return new LiveProjected<TRow, TOp>(_items, _byId, ops, conversionError);
    }
}

internal sealed class LiveFeed<TChange>(Func<TChange> resync)
{
    public const int Capacity = 1024;

    private static readonly BoundedChannelOptions Options = new(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = false,
        SingleWriter = false,
    };

    private readonly Lock _gate = new();
    private readonly List<Channel<TChange>> _subscribers = [];
    private bool _completed;

    public Channel<TChange> Subscribe(IEnumerable<TChange> initial)
    {
        var channel = Channel.CreateBounded<TChange>(Options);
        lock (_gate)
        {
            foreach (var item in initial)
            {
                Offer(channel, item);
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
                Offer(subscriber, change);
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

    private void Offer(Channel<TChange> channel, TChange change)
    {
        if (channel.Writer.TryWrite(change))
        {
            return;
        }
        while (channel.Reader.TryRead(out _))
        {
        }
        channel.Writer.TryWrite(resync());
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
