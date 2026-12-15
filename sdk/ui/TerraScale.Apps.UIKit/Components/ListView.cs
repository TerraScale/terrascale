using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class ListView<TKey, T> : Component
    where TKey : notnull
{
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
        return Div(Class(ClassName),
            Ul(Class("uk-list-items"), Attr("role", selection is null ? "list" : "listbox"), Attr("aria-label", Label),
                Each(source, row => row.Key, row => Li(Spread(ItemContent(row, selection))))),
            When(() => source.Value.Count == 0, () => Empty?.Invoke() ?? UIKitHtml.EmptyState("Nothing here yet")));
    }

    private Content[] ItemContent(Row<TKey, T> row, Selection<TKey>? selection)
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
            content.Add(Attr("tabindex", "0"));
            content.Add(OnClick(() => Activate(row)));
            content.Add(OnKeyDown(e =>
            {
                if (e.Key is "Enter" or " ")
                {
                    Activate(row);
                }
            }));
        }

        content.Add(Item(row));
        return [.. content];
    }

    private void Activate(Row<TKey, T> row)
    {
        Selection?.Select(row.Key);
        OnActivate?.Invoke(row);
    }
}
