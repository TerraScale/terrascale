using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace TerraScale;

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

internal enum LiveOverlayKind : byte
{
    Added,
    Updated,
    Removed,
}

internal readonly struct LiveOverlayOp<TRow>(LiveOverlayKind kind, string id, TRow? row, string hash)
{
    public readonly LiveOverlayKind Kind = kind;
    public readonly string Id = id;
    public readonly TRow? Row = row;
    public readonly string Hash = hash;
}

internal sealed class LiveOverlayEpoch<TRow>(LiveRow<TRow>[] baseRows, Dictionary<string, TRow> baseById)
{
    public const int MaxEntries = 64;

    public readonly LiveRow<TRow>[] BaseRows = baseRows;
    public readonly Dictionary<string, TRow> BaseById = baseById;
    public readonly LiveOverlayOp<TRow>[] Entries = new LiveOverlayOp<TRow>[MaxEntries];

    public LiveRow<TRow>[] Materialize(int endIndex, int expectedCount) => MaterializeFrom(BaseRows, 0, endIndex, expectedCount);

    public LiveRow<TRow>[] MaterializeFrom(LiveRow<TRow>[] baseRows, int startIndex, int endIndex, int expectedCount)
    {
        var list = new List<LiveRow<TRow>>(Math.Max(baseRows.Length, expectedCount));
        list.AddRange(baseRows);
        var entries = Entries;
        for (var i = startIndex; i < endIndex; i++)
        {
            ref readonly var entry = ref entries[i];
            switch (entry.Kind)
            {
                case LiveOverlayKind.Added:
                    list.Add(new LiveRow<TRow>(entry.Id, entry.Hash, entry.Row!));
                    break;
                case LiveOverlayKind.Updated:
                    for (var j = 0; j < list.Count; j++)
                    {
                        if (string.Equals(list[j].Id, entry.Id, StringComparison.Ordinal))
                        {
                            list[j] = new LiveRow<TRow>(entry.Id, entry.Hash, entry.Row!);
                            break;
                        }
                    }
                    break;
                case LiveOverlayKind.Removed:
                    for (var j = 0; j < list.Count; j++)
                    {
                        if (string.Equals(list[j].Id, entry.Id, StringComparison.Ordinal))
                        {
                            list.RemoveAt(j);
                            break;
                        }
                    }
                    break;
            }
        }
        return list.ToArray();
    }
}

internal sealed class LiveOverlayById<TRow>(LiveOverlayEpoch<TRow> epoch, int endIndex, ulong bloom, int count)
    : IReadOnlyDictionary<string, TRow>, IDictionary<string, TRow>
{
    private Dictionary<string, TRow>? _materialized;

    public int Count => count;

    public bool IsReadOnly => true;

    public TRow this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
        set => throw new NotSupportedException();
    }

    public IEnumerable<string> Keys => Materialized.Keys;

    public IEnumerable<TRow> Values => Materialized.Values;

    ICollection<string> IDictionary<string, TRow>.Keys => Materialized.Keys;

    ICollection<TRow> IDictionary<string, TRow>.Values => Materialized.Values;

    private Dictionary<string, TRow> Materialized
    {
        get
        {
            if (Volatile.Read(ref _materialized) is { } existing)
            {
                return existing;
            }
            var rows = epoch.Materialize(endIndex, count);
            var dict = new Dictionary<string, TRow>(rows.Length, StringComparer.Ordinal);
            for (var i = 0; i < rows.Length; i++)
            {
                dict[rows[i].Id] = rows[i].Row;
            }
            return Interlocked.CompareExchange(ref _materialized, dict, null) ?? dict;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool ContainsKey(string key) => TryGetValue(key, out _);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out TRow value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (endIndex > 0)
        {
            var h = (uint)StringComparer.Ordinal.GetHashCode(key);
            var mask = (1UL << (int)(h & 63)) | (1UL << (int)((h >> 6) & 63));
            if ((bloom & mask) == mask)
            {
                var entries = epoch.Entries;
                for (var i = endIndex - 1; i >= 0; i--)
                {
                    ref readonly var entry = ref entries[i];
                    if (string.Equals(entry.Id, key, StringComparison.Ordinal))
                    {
                        if (entry.Kind == LiveOverlayKind.Removed)
                        {
                            value = default;
                            return false;
                        }
                        value = entry.Row!;
                        return true;
                    }
                }
            }
        }
        return epoch.BaseById.TryGetValue(key, out value);
    }

    public bool Contains(KeyValuePair<string, TRow> item) =>
        TryGetValue(item.Key, out var value) && EqualityComparer<TRow>.Default.Equals(value, item.Value);

    public void CopyTo(KeyValuePair<string, TRow>[] array, int arrayIndex) => ((ICollection<KeyValuePair<string, TRow>>)Materialized).CopyTo(array, arrayIndex);

    public IEnumerator<KeyValuePair<string, TRow>> GetEnumerator() => Materialized.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Add(string key, TRow value) => throw new NotSupportedException();

    public void Add(KeyValuePair<string, TRow> item) => throw new NotSupportedException();

    public bool Remove(string key) => throw new NotSupportedException();

    public bool Remove(KeyValuePair<string, TRow> item) => throw new NotSupportedException();

    public void Clear() => throw new NotSupportedException();
}

internal sealed class LiveOverlayItems<TRow>(LiveOverlayEpoch<TRow> epoch, LiveRow<TRow>[] baseRows, int startIndex, int endIndex, int count) : IList<TRow>, IReadOnlyList<TRow>
{
    private LiveRow<TRow>[]? _rows;

    public int Count => count;

    public bool IsReadOnly => true;

    private LiveRow<TRow>[] Rows => Volatile.Read(ref _rows) ?? Interlocked.CompareExchange(ref _rows, epoch.MaterializeFrom(baseRows, startIndex, endIndex, count), null) ?? _rows!;

    public TRow this[int index]
    {
        get => Rows[index].Row;
        set => throw new NotSupportedException();
    }

    public int IndexOf(TRow item)
    {
        var rows = Rows;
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
        var rows = Rows;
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
        var rows = Rows;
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

internal sealed class LiveRowsProjection<TRow, TOp>(LiveOpFactory<TRow, TOp> factory, Func<LiveSlot, LiveConverted<TRow>> convert)
    where TRow : class
{
    private LiveRow<TRow>[] _published = [];
    private LiveItems<TRow> _items = LiveItems<TRow>.Empty;
    private Dictionary<string, TRow> _liveMap = new(StringComparer.Ordinal);
    private LiveOverlayEpoch<TRow>? _overlay;
    private LiveRow<TRow>[] _overlayBaseRows = [];
    private int _overlayItemsStart;
    private int _overlayIndex;
    private ulong _overlayBloom;
    private IReadOnlyDictionary<string, TRow> _byId = new Dictionary<string, TRow>(StringComparer.Ordinal);
    private long _stamp;
    private bool _exact;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public LiveProjected<TRow, TOp> Project(LiveRowsSnapshot snapshot, bool buildOps) => snapshot.Source switch
    {
        LiveRowsFull full => ProjectFull(full.Rows, snapshot.Patches),
        LiveRowsIncremental incremental => ProjectIncremental(incremental.Journal, snapshot.Patches, buildOps),
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private LiveProjected<TRow, TOp> ProjectIncremental(
        LiveJournal journal,
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches,
        bool buildOps)
    {
        if (!_exact)
        {
            return ProjectFull(journal.Rows(), patches);
        }
        var order = journal.Order;
        var touched = journal.Touched;
        if (touched.Count == 0 && order.Count == _liveMap.Count)
        {
            return new LiveProjected<TRow, TOp>(_items, _byId, [], null);
        }
        if (!buildOps && _overlay is { } overlay)
        {
            var stamp = _stamp;
            var hasMove = false;
            var allPureMoves = true;
            foreach (var (id, touch) in touched)
            {
                if (touch.Existed && touch.Repositioned && journal.Contains(id))
                {
                    hasMove = true;
                    if (touch.Slot is not { } s || !string.Equals(touch.HashBefore, s.Hash, StringComparison.Ordinal))
                    {
                        allPureMoves = false;
                        break;
                    }
                }
                else
                {
                    allPureMoves = false;
                }
            }
            if (hasMove && allPureMoves && order.Count == _liveMap.Count)
            {
                var movedRows = new LiveRow<TRow>[order.Count];
                var valid = true;
                for (var i = 0; i < movedRows.Length; i++)
                {
                    var slot = order[i];
                    if (slot.ProjectedStamp == stamp && string.Equals(slot.ProjectedHash, slot.Hash, StringComparison.Ordinal) && slot.Projected is TRow projected)
                    {
                        movedRows[i] = new LiveRow<TRow>(slot.Id, slot.Hash, projected);
                    }
                    else if (_liveMap.TryGetValue(slot.Id, out var existing))
                    {
                        movedRows[i] = new LiveRow<TRow>(slot.Id, slot.Hash, existing);
                    }
                    else
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid)
                {
                    _overlayBaseRows = movedRows;
                    _overlayItemsStart = _overlayIndex;
                    _items = new LiveItems<TRow>(movedRows);
                    return new LiveProjected<TRow, TOp>(_items, _byId, [], null);
                }
            }
            if (!hasMove && _overlayIndex + touched.Count <= LiveOverlayEpoch<TRow>.MaxEntries)
            {
                var idx = _overlayIndex;
                var bloom = _overlayBloom;
                var ok = true;
                var entries = overlay.Entries;
                foreach (var (id, touch) in touched)
                {
                    if (!journal.Contains(id))
                    {
                        if (touch.Existed)
                        {
                            entries[idx++] = new LiveOverlayOp<TRow>(LiveOverlayKind.Removed, id, null, string.Empty);
                            var rh = (uint)StringComparer.Ordinal.GetHashCode(id);
                            bloom |= (1UL << (int)(rh & 63)) | (1UL << (int)((rh >> 6) & 63));
                            _liveMap.Remove(id);
                        }
                        continue;
                    }
                    if (touch.Slot is not { } slot)
                    {
                        ok = false;
                        break;
                    }
                    if (touch.Existed && string.Equals(touch.HashBefore, slot.Hash, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var converted = convert(slot);
                    if (converted.Row is not { } fresh)
                    {
                        ok = false;
                        break;
                    }
                    slot.Projected = fresh;
                    slot.ProjectedHash = slot.Hash;
                    slot.ProjectedStamp = stamp;
                    var kind = touch.Existed ? LiveOverlayKind.Updated : LiveOverlayKind.Added;
                    entries[idx++] = new LiveOverlayOp<TRow>(kind, slot.Id, fresh, slot.Hash);
                    var sh = (uint)StringComparer.Ordinal.GetHashCode(slot.Id);
                    bloom |= (1UL << (int)(sh & 63)) | (1UL << (int)((sh >> 6) & 63));
                    _liveMap[slot.Id] = fresh;
                }
                if (ok)
                {
                    _overlayIndex = idx;
                    _overlayBloom = bloom;
                    var snapshotCount = order.Count;
                    var byId = new LiveOverlayById<TRow>(overlay, idx, bloom, snapshotCount);
                    var items = new LiveOverlayItems<TRow>(overlay, _overlayBaseRows, _overlayItemsStart, idx, snapshotCount);
                    _byId = byId;
                    return new LiveProjected<TRow, TOp>(items, byId, [], null);
                }
            }
        }
        return ProjectIncrementalFull(journal, patches, buildOps);
    }

    private LiveProjected<TRow, TOp> ProjectIncrementalFull(
        LiveJournal journal,
        IReadOnlyDictionary<string, IReadOnlyList<LiveFieldPatch>> patches,
        bool buildOps)
    {
        var order = journal.Order;
        var touched = journal.Touched;
        var epoch = journal.Epoch;
        var stamp = _stamp;
        var rows = new LiveRow<TRow>[order.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            var slot = order[i];
            var value = slot.ProjectedStamp == stamp && string.Equals(slot.ProjectedHash, slot.Hash, StringComparison.Ordinal)
                ? slot.Projected as TRow
                : null;
            if (value is null)
            {
                if (!Reusable(slot, epoch, touched) || !_liveMap.TryGetValue(slot.Id, out value))
                {
                    if (convert(slot).Row is not { } fresh)
                    {
                        return ProjectFull(journal.Rows(), patches);
                    }
                    value = fresh;
                }
                slot.Projected = value;
                slot.ProjectedHash = slot.Hash;
                slot.ProjectedStamp = stamp;
            }
            rows[i] = new LiveRow<TRow>(slot.Id, slot.Hash, value);
        }
        var ops = buildOps ? LiveDiff.Compute(_published, rows, patches, factory) : [];
        var map = new Dictionary<string, TRow>(rows.Length, StringComparer.Ordinal);
        for (var i = 0; i < rows.Length; i++)
        {
            map[rows[i].Id] = rows[i].Row;
        }
        return Commit(rows, map, ops, null, exact: map.Count == rows.Length);
    }

    private static bool Reusable(LiveSlot slot, long epoch, IReadOnlyDictionary<string, LiveTouch> touched) =>
        slot.Epoch != epoch
        || (touched.TryGetValue(slot.Id, out var touch) && touch.Existed && string.Equals(touch.HashBefore, slot.Hash, StringComparison.Ordinal));

    private LiveProjected<TRow, TOp> ProjectFull(
        IReadOnlyList<LiveRow<StoredDocument>> source,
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
            var slot = new LiveSlot(row.Id, row.Hash, row.Row);
            var converted = convert(slot);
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
        var map = new Dictionary<string, TRow>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            map[row.Id] = row.Row;
        }
        _stamp = LiveProjectionStamp.Next();
        LiveRow<TRow>[] published = [.. rows];
        return Commit(published, map, ops, conversionError, map.Count == published.Length && conversionError is null);
    }

    private LiveProjected<TRow, TOp> Commit(
        LiveRow<TRow>[] rows,
        Dictionary<string, TRow> map,
        IReadOnlyList<TOp> ops,
        string? conversionError,
        bool exact)
    {
        _published = rows;
        _items = rows.Length == 0 ? LiveItems<TRow>.Empty : new LiveItems<TRow>(rows);
        _liveMap = map;
        if (exact)
        {
            var baseCopy = new Dictionary<string, TRow>(map, StringComparer.Ordinal);
            var overlay = new LiveOverlayEpoch<TRow>(rows, baseCopy);
            _overlay = overlay;
            _overlayBaseRows = rows;
            _overlayItemsStart = 0;
            _overlayIndex = 0;
            _overlayBloom = 0;
            _byId = baseCopy;
        }
        else
        {
            _overlay = null;
            _overlayBaseRows = [];
            _overlayItemsStart = 0;
            _overlayIndex = 0;
            _overlayBloom = 0;
            _byId = new Dictionary<string, TRow>(map, StringComparer.Ordinal);
        }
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
    private int _subscriberCount;
    private bool _completed;

    public bool HasSubscribers => Volatile.Read(ref _subscriberCount) > 0;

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
                Volatile.Write(ref _subscriberCount, _subscribers.Count);
            }
        }
        return channel;
    }

    public void Write(TChange change)
    {
        if (!HasSubscribers)
        {
            return;
        }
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
            Volatile.Write(ref _subscriberCount, 0);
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
                Volatile.Write(ref _subscriberCount, _subscribers.Count);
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
