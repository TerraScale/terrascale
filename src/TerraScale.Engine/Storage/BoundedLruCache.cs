namespace TerraScale.Engine.Storage;

public sealed class BoundedLruCache<TValue>
{
    public const int DefaultCapacity = 4096;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, TValue>>> _entries;
    private readonly LinkedList<KeyValuePair<string, TValue>> _lru = new();

    private readonly Func<TValue, int>? _weigh;
    private long _weight;

    public BoundedLruCache(int capacity = DefaultCapacity, Func<TValue, int>? weigh = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _weigh = weigh;
        _entries = new Dictionary<string, LinkedListNode<KeyValuePair<string, TValue>>>(StringComparer.Ordinal);
    }

    public int Capacity { get; }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public bool TryGet(string key, out TValue value)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                Promote(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public void Set(string key, TValue value)
    {
        lock (_lock)
        {
            SetLocked(key, value);
        }
    }

    public TValue Merge(string key, TValue value, Func<TValue, TValue, TValue> merge)
    {
        ArgumentNullException.ThrowIfNull(merge);
        lock (_lock)
        {
            var next = _entries.TryGetValue(key, out var node) ? merge(node.Value.Value, value) : value;
            SetLocked(key, next);
            return next;
        }
    }

    public bool Remove(string key)
    {
        lock (_lock)
        {
            if (!_entries.Remove(key, out var node))
            {
                return false;
            }

            _weight -= Weight(node.Value.Value);
            _lru.Remove(node);
            return true;
        }
    }

    public int RemovePrefix(string prefix)
    {
        lock (_lock)
        {
            var removed = 0;
            var node = _lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    _weight -= Weight(node.Value.Value);
                    _entries.Remove(node.Value.Key);
                    _lru.Remove(node);
                    removed++;
                }

                node = next;
            }

            return removed;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _weight = 0;
            _entries.Clear();
            _lru.Clear();
        }
    }

    private int Weight(TValue value) => _weigh is null ? 1 : Math.Max(1, _weigh(value));

    private void SetLocked(string key, TValue value)
    {
        if (_entries.TryGetValue(key, out var existing))
        {
            _weight -= Weight(existing.Value.Value);
            existing.Value = new KeyValuePair<string, TValue>(key, value);
            Promote(existing);
        }
        else
        {
            _entries[key] = _lru.AddFirst(new KeyValuePair<string, TValue>(key, value));
        }

        _weight += Weight(value);
        while (_weight > Capacity && _lru.Last is { } oldest)
        {
            _weight -= Weight(oldest.Value.Value);
            _entries.Remove(oldest.Value.Key);
            _lru.RemoveLast();
        }
    }

    private void Promote(LinkedListNode<KeyValuePair<string, TValue>> node)
    {
        if (!ReferenceEquals(_lru.First, node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }
}
