using NetWasm.UI;
using NetWasm.UI.Dom;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class ListView<TKey, T> : Component
    where TKey : notnull
{
    private Selection<TKey>? boundSelection;
    private HashSet<TKey>? trackedKeys;

    public required IReadOnlySignal<IReadOnlyList<Row<TKey, T>>> Source { get; init; }

    public required Func<Row<TKey, T>, UiNode> Item { get; init; }

    public Selection<TKey>? Selection { get; init; }

    public Action<Row<TKey, T>>? OnActivate { get; init; }

    public Func<UiNode>? Empty { get; init; }

    public string Label { get; init; } = "Items";

    public string ClassName { get; init; } = "uk-list";

    protected override UiNode Build()
    {
        var source = Source;
        var selection = Selection;
        var comparer = ResolveComparer(source);
        ReleaseTrackedSelection();
        var tracked = new HashSet<TKey>(comparer);
        boundSelection = selection;
        trackedKeys = tracked;
        var initial = selection is not null && selection.Peek() is { } selectedKey
            ? new ActiveSlot(true, selectedKey)
            : default;
        var active = new Signal<ActiveSlot>(initial);
        var rows = new Computed<IReadOnlyList<Row<TKey, T>>>(() =>
        {
            var current = source.Value;
            if (selection is not null)
            {
                var present = new HashSet<TKey>(comparer);
                for (var i = 0; i < current.Count; i++)
                {
                    present.Add(current[i].Key);
                }

                foreach (var key in tracked)
                {
                    if (!present.Contains(key))
                    {
                        selection.Forget(key);
                    }
                }

                tracked.Clear();
                foreach (var key in present)
                {
                    tracked.Add(key);
                }
            }

            return current;
        });

        return Div(Class(ClassName),
            Ul(Class("uk-list-items"), Attr("role", selection is null ? "list" : "listbox"), Attr("aria-label", Label),
                Each(() => rows.Value, row => row.Key, row => Li(Spread(ItemContent(row, source, selection, active, comparer))))),
            When(() => rows.Value.Count == 0, () => Empty?.Invoke() ?? UIKitHtml.EmptyState("Nothing here yet")));
    }

    private Content[] ItemContent(
        Row<TKey, T> row,
        IReadOnlySignal<IReadOnlyList<Row<TKey, T>>> source,
        Selection<TKey>? selection,
        Signal<ActiveSlot> active,
        IEqualityComparer<TKey> comparer)
    {
        var content = new List<Content>
        {
            Class("uk-list-item"),
            UIKitHtml.StateAttr(row),
            Attr("role", selection is null ? "listitem" : "option"),
        };
        if (selection is not null)
        {
            content.Add(Attr("aria-selected", () => selection.IsSelected(row.Key) ? "true" : "false"));
        }

        if (selection is not null || OnActivate is not null)
        {
            content.Add(Attr("tabindex", () => IsTabStop(source.Value, row.Key, selection, active, comparer) ? "0" : "-1"));
            content.Add(On("focus", _ => active.Value = new ActiveSlot(true, row.Key), ListenerFlags.None));
            content.Add(OnClick(() => Activate(row, active)));
            content.Add(On("keydown", e => HandleKeyDown(e.Key, row, source, selection, active, comparer), ListenerFlags.PreventDefault));
        }

        content.Add(Item(row));
        return [.. content];
    }

    private void HandleKeyDown(
        string? key,
        Row<TKey, T> row,
        IReadOnlySignal<IReadOnlyList<Row<TKey, T>>> source,
        Selection<TKey>? selection,
        Signal<ActiveSlot> active,
        IEqualityComparer<TKey> comparer)
    {
        switch (key)
        {
            case "Enter":
            case " ":
                Activate(row, active);
                break;
            case "ArrowDown":
                Move(row.Key, 1, source, selection, active, comparer);
                break;
            case "ArrowUp":
                Move(row.Key, -1, source, selection, active, comparer);
                break;
            case "Home":
                Jump(0, source, selection, active);
                break;
            case "End":
                Jump(source.Peek().Count - 1, source, selection, active);
                break;
        }
    }

    private void Activate(Row<TKey, T> row, Signal<ActiveSlot> active)
    {
        active.Value = new ActiveSlot(true, row.Key);
        Selection?.Select(row.Key);
        OnActivate?.Invoke(row);
    }

    private void ReleaseTrackedSelection()
    {
        if (boundSelection is { } previousSelection && trackedKeys is { Count: > 0 } previousKeys)
        {
            foreach (var key in previousKeys)
            {
                previousSelection.Forget(key);
            }

            previousKeys.Clear();
        }
    }

    private static void Move(
        TKey key,
        int delta,
        IReadOnlySignal<IReadOnlyList<Row<TKey, T>>> source,
        Selection<TKey>? selection,
        Signal<ActiveSlot> active,
        IEqualityComparer<TKey> comparer)
    {
        var items = source.Peek();
        if (items.Count == 0)
        {
            return;
        }

        var index = IndexOf(items, key, comparer);
        var next = index < 0 ? (delta > 0 ? 0 : items.Count - 1) : Math.Clamp(index + delta, 0, items.Count - 1);
        FocusRow(items[next], selection, active);
    }

    private static void Jump(
        int index,
        IReadOnlySignal<IReadOnlyList<Row<TKey, T>>> source,
        Selection<TKey>? selection,
        Signal<ActiveSlot> active)
    {
        var items = source.Peek();
        if (index < 0 || index >= items.Count)
        {
            return;
        }

        FocusRow(items[index], selection, active);
    }

    private static void FocusRow(Row<TKey, T> target, Selection<TKey>? selection, Signal<ActiveSlot> active)
    {
        active.Value = new ActiveSlot(true, target.Key);
        selection?.Select(target.Key);
    }

    private static bool IsTabStop(
        IReadOnlyList<Row<TKey, T>> items,
        TKey key,
        Selection<TKey>? selection,
        Signal<ActiveSlot> active,
        IEqualityComparer<TKey> comparer)
    {
        var currentActive = active.Value;
        var hasSelected = selection is not null && selection.HasSelection;
        var currentSelected = hasSelected ? selection!.Selected : default;
        if (items.Count == 0)
        {
            return false;
        }

        if (currentActive.HasKey && IndexOf(items, currentActive.Key, comparer) >= 0)
        {
            return comparer.Equals(currentActive.Key, key);
        }

        if (hasSelected && currentSelected is not null && IndexOf(items, currentSelected, comparer) >= 0)
        {
            return comparer.Equals(currentSelected, key);
        }

        return comparer.Equals(items[0].Key, key);
    }

    private static int IndexOf(IReadOnlyList<Row<TKey, T>> items, TKey key, IEqualityComparer<TKey> comparer)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (comparer.Equals(items[i].Key, key))
            {
                return i;
            }
        }

        return -1;
    }

    private static IEqualityComparer<TKey> ResolveComparer(IReadOnlySignal<IReadOnlyList<Row<TKey, T>>> source) => source switch
    {
        ReactiveList<TKey, T> list => list.KeyComparer,
        LiveCollection<TKey, T> live => live.Rows.KeyComparer,
        _ => EqualityComparer<TKey>.Default,
    };

    private readonly record struct ActiveSlot(bool HasKey, TKey Key);
}
