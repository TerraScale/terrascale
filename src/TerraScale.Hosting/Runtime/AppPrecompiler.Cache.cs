namespace TerraScale.Hosting;

public sealed partial class AppPrecompiler
{
    private sealed class WarmModuleTracker(int capacity)
    {
        private readonly int _capacity = Math.Max(1, capacity);
        private readonly Lock _gate = new();
        private readonly Dictionary<WarmModuleKey, LinkedListNode<WarmModuleKey>> _entries = [];
        private readonly LinkedList<WarmModuleKey> _lru = new();

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        public bool Contains(WarmModuleKey key)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(key, out var node))
                {
                    return false;
                }

                _lru.Remove(node);
                _lru.AddFirst(node);
                return true;
            }
        }

        public void Record(WarmModuleKey key)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    return;
                }

                var node = _lru.AddFirst(key);
                _entries.Add(key, node);
                while (_entries.Count > _capacity && _lru.Last is { } oldest)
                {
                    _lru.RemoveLast();
                    _entries.Remove(oldest.Value);
                }
            }
        }
    }
}
