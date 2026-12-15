using NetWasm.UI;
using NetWasm.UI.Reactive;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class NavStack<TRoute>
{
    private readonly Signal<IReadOnlyList<TRoute>> stack;
    private readonly IEqualityComparer<TRoute> comparer;

    public NavStack(TRoute root, IEqualityComparer<TRoute>? comparer = null)
    {
        this.comparer = comparer ?? EqualityComparer<TRoute>.Default;
        stack = new Signal<IReadOnlyList<TRoute>>(new[] { root });
    }

    public event Action<TRoute>? Navigated;

    public TRoute Current
    {
        get
        {
            var entries = stack.Value;
            return entries[^1];
        }
    }

    public TRoute Root => stack.Value[0];

    public IReadOnlyList<TRoute> Entries => stack.Value;

    public int Depth => stack.Value.Count;

    public bool CanGoBack => stack.Value.Count > 1;

    public TRoute Peek() => stack.Peek()[^1];

    public void Push(TRoute route)
    {
        var entries = stack.Peek();
        if (comparer.Equals(entries[^1], route))
        {
            return;
        }

        Set([.. entries, route]);
    }

    public void Replace(TRoute route)
    {
        var entries = stack.Peek();
        if (comparer.Equals(entries[^1], route))
        {
            return;
        }

        Set([.. entries.Take(entries.Count - 1), route]);
    }

    public bool Back()
    {
        var entries = stack.Peek();
        if (entries.Count < 2)
        {
            return false;
        }

        Set([.. entries.Take(entries.Count - 1)]);
        return true;
    }

    public void PopTo(Func<TRoute, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var entries = stack.Peek();
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (predicate(entries[i]))
            {
                if (i != entries.Count - 1)
                {
                    Set([.. entries.Take(i + 1)]);
                }

                return;
            }
        }
    }

    public void Reset(TRoute root) => Set([root]);

    public Fragment View(Func<TRoute, UiNode> render) => UIKitHtml.Switch(() => Current, render, comparer);

    private void Set(TRoute[] entries)
    {
        stack.Value = entries;
        Navigated?.Invoke(entries[^1]);
    }
}

public sealed class Selection<TKey>
    where TKey : notnull
{
    private readonly Signal<TKey?> selected;
    private readonly IEqualityComparer<TKey> comparer;
    private readonly Dictionary<TKey, Signal<bool>> flags;

    public Selection(IEqualityComparer<TKey>? comparer = null)
    {
        this.comparer = comparer ?? EqualityComparer<TKey>.Default;
        selected = new Signal<TKey?>(default);
        flags = new Dictionary<TKey, Signal<bool>>(this.comparer);
    }

    public event Action<TKey?>? Changed;

    public TKey? Selected => selected.Value;

    public bool HasSelection => selected.Value is not null;

    public TKey? Peek() => selected.Peek();

    public bool IsSelected(TKey key)
    {
        if (!flags.TryGetValue(key, out var flag))
        {
            var current = selected.Peek();
            flag = new Signal<bool>(current is not null && comparer.Equals(current, key));
            flags[key] = flag;
        }

        return flag.Value;
    }

    public void Select(TKey? key)
    {
        var previous = selected.Peek();
        if (previous is null ? key is null : key is not null && comparer.Equals(previous, key))
        {
            return;
        }

        Scheduler.Batch(() =>
        {
            if (previous is not null && flags.TryGetValue(previous, out var old))
            {
                old.Value = false;
            }

            if (key is not null && flags.TryGetValue(key, out var next))
            {
                next.Value = true;
            }

            selected.Value = key;
        });
        Changed?.Invoke(key);
    }

    public void Clear() => Select(default);

    public void Forget(TKey key) => flags.Remove(key);
}
