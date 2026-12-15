using NetWasm.UI;
using NetWasm.UI.Reactive;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class ReactiveList<TKey, T> : IReadOnlySignal<IReadOnlyList<Row<TKey, T>>>
    where TKey : notnull
{
    private readonly Func<T, TKey> keyOf;
    private readonly Dictionary<TKey, Row<TKey, T>> rows;
    private readonly Signal<IReadOnlyList<Row<TKey, T>>> items;
    private List<Row<TKey, T>> order = [];
    private Comparison<T>? sort;

    public ReactiveList(Func<T, TKey> keyOf, IEnumerable<T>? initial = null, Comparison<T>? sort = null, IEqualityComparer<TKey>? keys = null)
    {
        ArgumentNullException.ThrowIfNull(keyOf);
        this.keyOf = keyOf;
        this.sort = sort;
        rows = new Dictionary<TKey, Row<TKey, T>>(keys);
        items = new Signal<IReadOnlyList<Row<TKey, T>>>(Array.Empty<Row<TKey, T>>());
        if (initial is not null)
        {
            Replace(initial);
        }
    }

    public IReadOnlyList<Row<TKey, T>> Value => items.Value;

    public int Count => items.Value.Count;

    public bool IsEmpty => items.Value.Count == 0;

    public IEqualityComparer<TKey> KeyComparer => rows.Comparer;

    public Comparison<T>? Sort
    {
        get => sort;
        set
        {
            sort = value;
            Publish();
        }
    }

    public IReadOnlyList<Row<TKey, T>> Peek() => items.Peek();

    public TKey KeyOf(T item) => keyOf(item);

    public Row<TKey, T>? Find(TKey key)
    {
        _ = items.Value;
        return rows.GetValueOrDefault(key);
    }

    public bool Contains(TKey key) => Find(key) is not null;

    public int IndexOf(TKey key)
    {
        var current = items.Value;
        for (var i = 0; i < current.Count; i++)
        {
            if (rows.Comparer.Equals(current[i].Key, key))
            {
                return i;
            }
        }

        return -1;
    }

    public Row<TKey, T> Upsert(T item)
    {
        Row<TKey, T>? result = null;
        Scheduler.Batch(() =>
        {
            result = Put(keyOf(item), item, RowState.Confirmed, null, -1);
            Publish();
        });
        return result!;
    }

    public void UpsertRange(IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Scheduler.Batch(() =>
        {
            foreach (var item in source)
            {
                Put(keyOf(item), item, RowState.Confirmed, null, -1);
            }

            Publish();
        });
    }

    public Row<TKey, T> Insert(int index, T item)
    {
        Row<TKey, T>? result = null;
        Scheduler.Batch(() =>
        {
            var key = keyOf(item);
            if (rows.TryGetValue(key, out var existing))
            {
                order.Remove(existing);
            }

            result = Put(key, item, RowState.Confirmed, null, Math.Clamp(index, 0, order.Count));
            Publish();
        });
        return result!;
    }

    public bool Update(TKey key, Func<T, T> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!rows.TryGetValue(key, out var row))
        {
            return false;
        }

        Scheduler.Batch(() =>
        {
            row.Set(change(row.Peek()), row.PeekState(), null);
            Publish();
        });
        return true;
    }

    public bool Remove(TKey key)
    {
        if (!rows.Remove(key, out var row))
        {
            return false;
        }

        order.Remove(row);
        Publish();
        return true;
    }

    public int RemoveWhere(Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var removed = order.RemoveAll(row => predicate(row.Peek()) && rows.Remove(row.Key));
        if (removed > 0)
        {
            Publish();
        }

        return removed;
    }

    public bool Move(TKey key, int index)
    {
        if (!rows.TryGetValue(key, out var row))
        {
            return false;
        }

        order.Remove(row);
        order.Insert(Math.Clamp(index, 0, order.Count), row);
        Publish();
        return true;
    }

    public void Replace(IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Reconcile(source.Select(item => new RowEntry(keyOf(item), item, RowState.Confirmed, null)));
    }

    public void Clear()
    {
        if (order.Count == 0)
        {
            return;
        }

        rows.Clear();
        order = [];
        Publish();
    }

    public For<Row<TKey, T>, TKey> Each(Func<Row<TKey, T>, UiNode> render) => Html.Each(this, row => row.Key, render);

    internal void Reconcile(IEnumerable<RowEntry> entries)
    {
        Scheduler.Batch(() =>
        {
            var next = new List<Row<TKey, T>>();
            var seen = new HashSet<TKey>(rows.Comparer);
            foreach (var entry in entries)
            {
                if (!seen.Add(entry.Key))
                {
                    continue;
                }

                if (rows.TryGetValue(entry.Key, out var row))
                {
                    row.Set(entry.Value, entry.State, entry.Error);
                }
                else
                {
                    row = new Row<TKey, T>(entry.Key, entry.Value, entry.State, entry.Error);
                    rows[entry.Key] = row;
                }

                next.Add(row);
            }

            foreach (var stale in order)
            {
                if (!seen.Contains(stale.Key))
                {
                    rows.Remove(stale.Key);
                }
            }

            order = next;
            Publish();
        });
    }

    private Row<TKey, T> Put(TKey key, T item, RowState state, string? error, int index)
    {
        if (rows.TryGetValue(key, out var row))
        {
            row.Set(item, state, error);
            if (index >= 0)
            {
                order.Insert(index, row);
            }

            return row;
        }

        row = new Row<TKey, T>(key, item, state, error);
        rows[key] = row;
        if (index >= 0)
        {
            order.Insert(index, row);
        }
        else
        {
            order.Add(row);
        }

        return row;
    }

    private void Publish()
    {
        if (sort is { } comparison)
        {
            var compare = Comparer<Row<TKey, T>>.Create((a, b) => comparison(a.Peek(), b.Peek()));
            order = [.. order.OrderBy(row => row, compare)];
        }

        items.Value = order.ToArray();
    }

    internal readonly record struct RowEntry(TKey Key, T Value, RowState State, string? Error);
}
