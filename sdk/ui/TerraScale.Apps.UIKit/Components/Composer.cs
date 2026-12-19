using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class Composer : Component
{
    private bool swallowNewline;

    public required Func<Signal<string>> Text { get; init; }

    public required Action<string> OnSend { get; init; }

    public string Placeholder { get; init; } = "Type a message";

    public string SendLabel { get; init; } = "Send";

    public Func<bool>? Disabled { get; init; }

    public int MaxLength { get; init; } = 4096;

    protected override UiNode Build()
    {
        var text = Text;
        return Html.Form(Class("uk-composer"), Attr("action", "#"),
            OnSubmit(_ => { Send(text()); }),
            Textarea(Class("uk-composer-input"), Attr("rows", "1"), Attr("aria-label", Placeholder), Html.Placeholder(Placeholder),
                Attr("maxlength", MaxLength.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Html.Value(() => text().Value),
                Html.Disabled(() => Disabled?.Invoke() ?? false),
                OnInput(e => Input(text(), e.Value ?? string.Empty)),
                On("keydown", e =>
                {
                    if (e.Key == "Enter" && !e.Shift && !e.IsComposing)
                    {
                        swallowNewline = Send(text());
                    }
                    else
                    {
                        swallowNewline = false;
                    }
                }, NetWasm.UI.Dom.ListenerFlags.None)),
            Button(Type("submit"), Class("uk-composer-send"), Html.Disabled(() => text().Value.Trim().Length == 0 || (Disabled?.Invoke() ?? false)), SendLabel));
    }

    private void Input(Signal<string> text, string value)
    {
        if (swallowNewline)
        {
            swallowNewline = false;
            if (text.Peek().Length == 0)
            {
                text.Value = string.Empty;
                text.Touch();
                return;
            }

            var index = value.LastIndexOf('\n');
            if (index >= 0)
            {
                value = value.Remove(index, 1);
            }

            text.Value = value;
            text.Touch();
            return;
        }

        text.Value = value;
    }

    private bool Send(Signal<string> text)
    {
        var message = text.Peek().Trim();
        if (message.Length == 0 || (Disabled?.Invoke() ?? false))
        {
            return false;
        }

        text.Value = string.Empty;
        OnSend(message);
        return true;
    }
}
