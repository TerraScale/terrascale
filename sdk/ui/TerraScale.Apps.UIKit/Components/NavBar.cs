using NetWasm.UI;
using static NetWasm.UI.Html;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class NavBar<TRoute> : Component
{
    public required NavStack<TRoute> Stack { get; init; }

    public required Func<TRoute, string> Title { get; init; }

    public string BackLabel { get; init; } = "Back";

    public Func<TRoute, UiNode>? Actions { get; init; }

    protected override UiNode Build()
    {
        var stack = Stack;
        return Header(Class("uk-navbar"),
            When(() => stack.CanGoBack, () => Button(Type("button"), Class("uk-navbar-back"), Attr("aria-label", BackLabel), OnClick(() => stack.Back()), "‹ ", BackLabel)),
            H1(Class("uk-navbar-title"), Text(() => Title(stack.Current))),
            Actions is null ? Span() : Div(Class("uk-navbar-actions"), stack.View(Actions)));
    }
}
