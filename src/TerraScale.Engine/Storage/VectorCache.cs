using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct VectorCacheUsage(int Fields, int EmptyFields, long Bytes);

internal readonly record struct VectorCacheKey(string DatabaseKey, string Collection, string Field);

internal readonly record struct RowStamp(ulong A, ulong B, ulong C, uint D, int Length)
{
    private const int Capacity = 28;

    public static bool TryRead(ReadOnlySpan<byte> text, out RowStamp stamp)
    {
        if (text.Length is 0 or > Capacity)
        {
            stamp = default;
            return false;
        }

        Span<byte> padded = stackalloc byte[Capacity];
        padded.Clear();
        text.CopyTo(padded);
        stamp = new RowStamp(
            BitConverter.ToUInt64(padded), BitConverter.ToUInt64(padded[8..]), BitConverter.ToUInt64(padded[16..]),
            BitConverter.ToUInt32(padded[24..]), text.Length);
        return true;
    }
}

internal sealed class VectorRow(string id, RowStamp stamp, long sequence, bool isArray, int encodedBytes, double[]? unit)
{
    private const int FixedBytes = 240;

    private int _scan;

    public string Id { get; } = id;
    public RowStamp Stamp { get; } = stamp;
    public long Sequence { get; } = sequence;
    public bool IsArray { get; } = isArray;
    public int EncodedBytes { get; } = encodedBytes;
    public double[]? Unit { get; } = unit;
    public long Weight => FixedBytes + (Id.Length * 2) + ((Unit?.Length ?? 0) * sizeof(double));

    public static VectorRow WithoutArray(string id, RowStamp stamp, long sequence) => new(id, stamp, sequence, isArray: false, 0, null);

    public void MarkSeen(int scan) => Volatile.Write(ref _scan, scan);

    public bool WasSeen(int scan) => Volatile.Read(ref _scan) == scan;
}

internal sealed record VectorSnapshot(long WriteEpoch, VectorRow[] Rows);

internal readonly record struct VectorFilterKey(string Sql, object Value)
{
    public long Weight(int count) => 192L + (2L * (Sql.Length + ((Value as string)?.Length ?? 0))) + (count * IntPtr.Size);
}

internal readonly record struct VectorSource(DbLeaseSlot Slot, int SchemaVersion, long RestoreEpoch)
{
    public static VectorSource Of(DbLeaseSlot slot) => new(slot, slot.SchemaVersion, slot.RestoreEpoch);

    public bool IsCurrent => Slot.State == HotState.Hot && Slot.SchemaVersion == SchemaVersion && Slot.RestoreEpoch == RestoreEpoch;
}

internal sealed class VectorFieldCache(VectorCache owner, VectorCacheKey key, VectorSource source, CompiledCollection compiled)
{
    public const long FixedBytes = 4096;
    public const int MaxFilteredRows = 4096;
    private const int MaxFilters = 8;

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, VectorRow> _rows = new(concurrencyLevel: 1, capacity: 0, Utf8KeyComparer.Instance);
    private long _sequence;
    private int _scans;
    private long _bytes;
    private bool _retired;
    private bool _holdsArrays;
    private VectorSnapshot? _snapshot;
    private List<(VectorFilterKey Filter, VectorSnapshot Snapshot)>? _filtered;
    private int[]? _recentFilters;
    private int _nextFilter;
    private long _filteredBytes;
    private long _lastUsed;

    public VectorCacheKey Key { get; } = key;
    public VectorSource Source { get; } = source;
    public VectorFieldShelf? Shelf { get; set; }
    public LinkedListNode<VectorFieldCache>? Place { get; set; }
    public long PlacedAt { get; set; }
    public bool IsEmpty => _rows.IsEmpty;
    public bool IsRetired => Volatile.Read(ref _retired);
    public long Bytes => Interlocked.Read(ref _bytes);
    public long LastUsed => Interlocked.Read(ref _lastUsed);
    public long Sequence { get { lock (_gate) { return _sequence; } } }

    public bool IsCurrent =>
        Source.IsCurrent && Source.Slot.Catalog is { } catalog
        && catalog.TryGetCollection(Key.Collection, out var current) && ReferenceEquals(current, compiled);

    public bool Serves(in VectorSource current, CompiledCollection collection) => Source == current && ReferenceEquals(compiled, collection);

    public void Touch(long timestamp) => Interlocked.Exchange(ref _lastUsed, timestamp);

    public int NextScan() => Interlocked.Increment(ref _scans);

    public VectorSnapshot? SnapshotAt(long writeEpoch) =>
        Volatile.Read(ref _snapshot) is { } snapshot && snapshot.WriteEpoch == writeEpoch ? snapshot : null;

    public VectorSnapshot? FilteredSnapshotAt(VectorFilterKey filter, long writeEpoch, out bool capture)
    {
        capture = false;
        lock (_gate)
        {
            if (_retired || Source.Slot.WriteEpoch != writeEpoch || !IsCurrent) { return null; }
            if (_filtered is { Count: > 0 } entries)
            {
                if (entries[0].Snapshot.WriteEpoch != writeEpoch) { ClearFilteredLocked(); }
                for (var i = entries.Count - 1; i >= 0; i--)
                {
                    var entry = entries[i];
                    if (entry.Filter != filter) { continue; }
                    if (i != entries.Count - 1)
                    {
                        entries.RemoveAt(i);
                        entries.Add(entry);
                    }

                    return entry.Snapshot;
                }
            }

            var recent = _recentFilters ??= new int[MaxFilters * 2];
            var hash = filter.GetHashCode() | 1;
            capture = recent.AsSpan().Contains(hash);
            recent[_nextFilter] = hash;
            _nextFilter = (_nextFilter + 1) % recent.Length;
            return null;
        }
    }

    public void PublishFiltered(VectorFilterKey filter, long sequence, VectorSnapshot snapshot)
    {
        var weight = filter.Weight(snapshot.Rows.Length);
        if (!owner.TryReserve(this, weight)) { return; }
        lock (_gate)
        {
            if (_retired || _sequence != sequence || Source.Slot.WriteEpoch != snapshot.WriteEpoch || !IsCurrent)
            {
                owner.Release(weight);
                return;
            }

            foreach (var row in snapshot.Rows)
            {
                if (!_rows.TryGetValue(row.Id, out var current) || !ReferenceEquals(current, row))
                {
                    owner.Release(weight);
                    return;
                }
            }

            var entries = _filtered ??= new(MaxFilters);
            if (entries.Count > 0 && entries[0].Snapshot.WriteEpoch != snapshot.WriteEpoch) { ClearFilteredLocked(); }
            foreach (var entry in entries)
            {
                if (entry.Filter == filter)
                {
                    owner.Release(weight);
                    return;
                }
            }

            if (entries.Count == MaxFilters)
            {
                var oldest = entries[0];
                entries.RemoveAt(0);
                var removed = oldest.Filter.Weight(oldest.Snapshot.Rows.Length);
                _filteredBytes -= removed;
                _bytes -= removed;
                owner.Release(removed);
            }

            entries.Add((filter, snapshot));
            _filteredBytes += weight;
            _bytes += weight;
        }
    }

    public void Publish(VectorSnapshot snapshot)
    {
        if (Shelf is null && !owner.TryKeepEmpty(this))
        {
            return;
        }

        lock (_gate)
        {
            if (!_retired && (_snapshot is not { } current || current.WriteEpoch <= snapshot.WriteEpoch))
            {
                Volatile.Write(ref _snapshot, snapshot);
            }
        }
    }

    public bool TryGet(ReadOnlySpan<byte> id, RowStamp stamp, long sequence, [NotNullWhen(true)] out VectorRow? row) =>
        _rows.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(id, out row) && row.Stamp == stamp && row.Sequence <= sequence;

    public bool TryStore(VectorRow row)
    {
        var admitted = row.IsArray ? owner.TryAdmit(this) : Volatile.Read(ref _holdsArrays);
        if (!admitted || IsRetired || !owner.TryReserve(this, row.Weight))
        {
            return false;
        }

        lock (_gate)
        {
            if (_retired || row.Sequence < _sequence)
            {
                owner.Release(row.Weight);
                return false;
            }

            RemoveLocked(row.Id);
            _rows[row.Id] = row;
            _bytes += row.Weight;
            if (row.IsArray)
            {
                Volatile.Write(ref _holdsArrays, true);
            }

            return true;
        }
    }

    public void Advance(long sequence, IReadOnlyList<string> changedIds)
    {
        lock (_gate)
        {
            if (sequence <= _sequence)
            {
                return;
            }

            for (var i = 0; i < changedIds.Count; i++)
            {
                RemoveLocked(changedIds[i]);
            }

            Volatile.Write(ref _snapshot, null);
            ClearFilteredLocked();
            _sequence = sequence;
        }
    }

    public void Restart(long sequence)
    {
        lock (_gate)
        {
            if (sequence >= _sequence)
            {
                ClearLocked();
                _sequence = sequence;
            }
        }
    }

    public void DropUnseen(int scan, int kept)
    {
        if (_rows.Count <= kept)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var row in _rows.Values)
            {
                if (!row.WasSeen(scan))
                {
                    RemoveLocked(row.Id);
                }
            }
        }
    }

    public void Retire()
    {
        lock (_gate)
        {
            Volatile.Write(ref _retired, true);
            ClearLocked();
        }
    }

    private void ClearLocked()
    {
        _rows.Clear();
        Volatile.Write(ref _snapshot, null);
        ClearFilteredLocked();
        Volatile.Write(ref _holdsArrays, false);
        owner.Release(_bytes);
        _bytes = 0;
    }

    private void ClearFilteredLocked()
    {
        if (_filteredBytes == 0) { return; }
        _filtered!.Clear();
        _bytes -= _filteredBytes;
        owner.Release(_filteredBytes);
        _filteredBytes = 0;
    }

    private void RemoveLocked(string id)
    {
        if (_rows.TryRemove(id, out var removed))
        {
            ClearFilteredLocked();
            _bytes -= removed.Weight;
            owner.Release(removed.Weight);
        }
    }

    private sealed class Utf8KeyComparer : IEqualityComparer<string>, IAlternateEqualityComparer<ReadOnlySpan<byte>, string>
    {
        public static readonly Utf8KeyComparer Instance = new();

        public bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);

        public int GetHashCode(string obj)
        {
            var length = Encoding.UTF8.GetMaxByteCount(obj.Length);
            Span<byte> utf8 = length <= 512 ? stackalloc byte[length] : new byte[length];
            return GetHashCode(utf8[..Encoding.UTF8.GetBytes(obj, utf8)]);
        }

        public bool Equals(ReadOnlySpan<byte> alternate, string other)
        {
            if (alternate.Length < other.Length)
            {
                return false;
            }

            for (var i = 0; i < other.Length; i++)
            {
                if (other[i] != alternate[i] || other[i] >= 0x80)
                {
                    return string.Equals(Encoding.UTF8.GetString(alternate), other, StringComparison.Ordinal);
                }
            }

            return alternate.Length == other.Length;
        }

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public string Create(ReadOnlySpan<byte> alternate) => Encoding.UTF8.GetString(alternate);
    }
}

internal sealed class VectorFieldShelf(int maxFields, int maxFieldsPerDatabase)
{
    private readonly Dictionary<string, List<VectorFieldCache>> _databases = new(StringComparer.Ordinal);
    private readonly LinkedList<VectorFieldCache> _order = new();

    public int Count => _order.Count;

    public void Add(VectorFieldCache field)
    {
        if (!_databases.TryGetValue(field.Key.DatabaseKey, out var siblings))
        {
            siblings = [];
            _databases[field.Key.DatabaseKey] = siblings;
        }

        siblings.Add(field);
        field.PlacedAt = field.LastUsed;
        field.Place = _order.AddLast(field);
        field.Shelf = this;
    }

    public void Remove(VectorFieldCache field)
    {
        _order.Remove(field.Place!);
        var siblings = _databases[field.Key.DatabaseKey];
        siblings.Remove(field);
        if (siblings.Count == 0)
        {
            _databases.Remove(field.Key.DatabaseKey);
        }
    }

    public VectorFieldCache? NextToLeave(string databaseKey)
    {
        if (_databases.TryGetValue(databaseKey, out var siblings) && siblings.Count >= maxFieldsPerDatabase)
        {
            var oldest = siblings[0];
            for (var i = 1; i < siblings.Count; i++)
            {
                if (siblings[i].LastUsed < oldest.LastUsed)
                {
                    oldest = siblings[i];
                }
            }

            return oldest;
        }

        return _order.Count >= maxFields ? Oldest(null) : null;
    }

    public VectorFieldCache? Oldest(VectorFieldCache? keep)
    {
        for (var left = _order.Count * 2; left > 0 && _order.First is { } node; left--)
        {
            var field = node.Value;
            var lastUsed = field.LastUsed;
            if (!ReferenceEquals(field, keep) && lastUsed == field.PlacedAt)
            {
                return field;
            }

            field.PlacedAt = lastUsed;
            _order.RemoveFirst();
            _order.AddLast(node);
        }

        return null;
    }

    public List<VectorFieldCache> Outdated()
    {
        var outdated = new List<VectorFieldCache>();
        foreach (var field in _order)
        {
            if (!field.IsCurrent)
            {
                outdated.Add(field);
            }
        }

        return outdated;
    }
}

internal sealed class VectorCache(long budgetBytes, TimeProvider timeProvider)
{
    public const int MaxFields = 8192;
    public const int MaxFieldsPerDatabase = 256;
    public const int MaxEmptyFields = 1024;
    public const int MaxEmptyFieldsPerDatabase = 64;

    private const long MinBudgetBytes = 64L * 1024 * 1024;
    private const long MaxBudgetBytes = 256L * 1024 * 1024;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<VectorCacheKey, VectorFieldCache> _fields = new();
    private readonly VectorFieldShelf _filled = new(MaxFields, MaxFieldsPerDatabase);
    private readonly VectorFieldShelf _empty = new(MaxEmptyFields, MaxEmptyFieldsPerDatabase);
    private ITimer? _sweeper;
    private long _bytes;

    public static VectorCache CreateForMachine(TimeProvider timeProvider) =>
        new(Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 16, MinBudgetBytes, MaxBudgetBytes), timeProvider);

    public VectorCacheUsage Usage
    {
        get
        {
            lock (_gate)
            {
                return new VectorCacheUsage(_filled.Count, _empty.Count, Interlocked.Read(ref _bytes) + (_empty.Count * VectorFieldCache.FixedBytes));
            }
        }
    }

    public VectorFieldCache? Find(in VectorCacheKey key, in VectorSource source, CompiledCollection compiled)
    {
        if (!_fields.TryGetValue(key, out var field) || !field.Serves(source, compiled))
        {
            return null;
        }

        field.Touch(timeProvider.GetTimestamp());
        return field;
    }

    public VectorFieldCache FindOrPrepare(in VectorCacheKey key, in VectorSource source, CompiledCollection compiled) =>
        Find(key, source, compiled) ?? new VectorFieldCache(this, key, source, compiled);

    public bool TryAdmit(VectorFieldCache field) => ReferenceEquals(field.Shelf, _filled) || TryPlace(field, _filled);

    public bool TryKeepEmpty(VectorFieldCache field) => TryPlace(field, _empty);

    public bool TryReserve(VectorFieldCache owner, long bytes)
    {
        if (owner.Bytes + bytes > budgetBytes / 2)
        {
            return false;
        }

        if (Interlocked.Add(ref _bytes, bytes) <= budgetBytes)
        {
            return true;
        }

        lock (_gate)
        {
            while (Interlocked.Read(ref _bytes) > budgetBytes)
            {
                if (_filled.Oldest(owner) is not { } oldest)
                {
                    Release(bytes);
                    return false;
                }

                RemoveLocked(oldest);
            }
        }

        return true;
    }

    public void Release(long bytes) => Interlocked.Add(ref _bytes, -bytes);

    public void Sweep()
    {
        lock (_gate)
        {
            foreach (var field in _filled.Outdated())
            {
                RemoveLocked(field);
            }

            foreach (var field in _empty.Outdated())
            {
                RemoveLocked(field);
            }

            if (_fields.IsEmpty)
            {
                _sweeper?.Dispose();
                _sweeper = null;
            }
        }
    }

    private bool TryPlace(VectorFieldCache field, VectorFieldShelf shelf)
    {
        lock (_gate)
        {
            if (field.IsRetired)
            {
                return false;
            }

            if (field.Shelf is { } present)
            {
                if (ReferenceEquals(present, shelf) || ReferenceEquals(present, _filled))
                {
                    return true;
                }

                present.Remove(field);
            }
            else
            {
                var known = _fields.GetValueOrDefault(field.Key);
                if (!field.IsCurrent || (known is { IsCurrent: true } && (ReferenceEquals(known.Shelf, _filled) || ReferenceEquals(shelf, _empty))))
                {
                    field.Retire();
                    return false;
                }

                if (known is not null)
                {
                    RemoveLocked(known);
                }

                _fields[field.Key] = field;
            }

            if (shelf.NextToLeave(field.Key.DatabaseKey) is { } leaving)
            {
                RemoveLocked(leaving);
            }

            if (ReferenceEquals(shelf, _filled))
            {
                Interlocked.Add(ref _bytes, VectorFieldCache.FixedBytes);
            }

            field.Touch(timeProvider.GetTimestamp());
            shelf.Add(field);
            _sweeper ??= timeProvider.CreateTimer(static state => ((VectorCache)state!).Sweep(), this, SweepInterval, SweepInterval);
            return true;
        }
    }

    private void RemoveLocked(VectorFieldCache field)
    {
        _fields.TryRemove(field.Key, out _);
        field.Shelf!.Remove(field);
        field.Retire();
        if (ReferenceEquals(field.Shelf, _filled))
        {
            Release(VectorFieldCache.FixedBytes);
        }
    }
}
