using System.Collections.Concurrent;

namespace TerraScale.Storage;

public sealed class BoundedPool<T>(int limit, Func<T> create) where T : class
{
    private readonly ConcurrentBag<T> _items = [];
    private int _count;

    public T Rent()
    {
        if (!_items.TryTake(out var pooled))
        {
            return create();
        }

        Interlocked.Decrement(ref _count);
        return pooled;
    }

    public void Return(T item)
    {
        if (Interlocked.Increment(ref _count) <= limit)
        {
            _items.Add(item);
            return;
        }

        Interlocked.Decrement(ref _count);
        (item as IDisposable)?.Dispose();
    }
}
