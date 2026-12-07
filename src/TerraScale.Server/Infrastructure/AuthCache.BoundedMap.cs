using System.Collections.Concurrent;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthCache
{
    private sealed class BoundedMap<TKey, TValue>(int capacity, IEqualityComparer<TKey> comparer, Action<TKey, TValue>? evicted = null)
        where TKey : notnull
    {
        private readonly ConcurrentDictionary<TKey, LinkedListNode<Slot>> _items = new(comparer);
        private readonly LinkedList<Slot> _order = new();

        public bool TryGet(TKey key, long now, TimeProvider timeProvider, out TValue value)
        {
            if (_items.TryGetValue(key, out var node) && timeProvider.GetElapsedTime(node.Value.Stamp, now) < MaxEntryAge)
            {
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }

        public bool TryPeek(TKey key, out TValue value)
        {
            if (_items.TryGetValue(key, out var node))
            {
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }

        public void Set(TKey key, TValue value, long now)
        {
            Remove(key);
            while (_order.Count >= capacity && _order.First is { } oldest)
            {
                Remove(oldest.Value.Key);
            }

            _items[key] = _order.AddLast(new Slot(key, value, now));
        }

        public void Remove(TKey key)
        {
            if (_items.TryRemove(key, out var node))
            {
                _order.Remove(node);
                evicted?.Invoke(key, node.Value.Value);
            }
        }

        public void Clear()
        {
            if (evicted is { } notify)
            {
                foreach (var slot in _order)
                {
                    notify(slot.Key, slot.Value);
                }
            }

            _items.Clear();
            _order.Clear();
        }

        private readonly record struct Slot(TKey Key, TValue Value, long Stamp);
    }
}
