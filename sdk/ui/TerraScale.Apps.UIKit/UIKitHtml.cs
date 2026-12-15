using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public static class UIKitHtml
{
    public static Fragment Switch<T>(Func<T> value, Func<T, UiNode> render, IEqualityComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(render);
        var current = new Computed<Keyed<T>>(() => new Keyed<T>(value(), comparer ?? EqualityComparer<T>.Default));
        return Each(() => new[] { current.Value }, keyed => keyed, keyed => render(keyed.Value));
    }

    public static string StateName(RowState state) => state switch
    {
        RowState.Pending => "pending",
        RowState.Failed => "failed",
        _ => "confirmed",
    };

    public static Attr StateAttr<TKey, T>(Row<TKey, T> row)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(row);
        return Attr("data-state", () => StateName(row.State));
    }

    public static Attr Aria(string name, Func<string> value) => Attr("aria-" + name, value);

    public static Attr Aria(string name, string value) => Attr("aria-" + name, value);

    public static UiNode RowBadge<TKey, T>(Row<TKey, T> row, Action? retry = null, Action? discard = null)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(row);
        return Span(Class("uk-badge"), StateAttr(row), Attr("role", "status"),
            When(() => row.IsPending, () => Span(Class("uk-badge-text"), "Sending")),
            When(() => row.IsFailed, () => Span(Class("uk-badge-failed"),
                Span(Class("uk-badge-text"), Attr("title", () => row.Error ?? string.Empty), "Not sent"),
                retry is null ? Span() : Button(Type("button"), Class("uk-link"), OnClick(retry), "Retry"),
                discard is null ? Span() : Button(Type("button"), Class("uk-link"), OnClick(discard), "Discard"))));
    }

    public static UiNode StatusLine(Func<LiveStatus> status, Func<int>? pending = null)
    {
        ArgumentNullException.ThrowIfNull(status);
        return Div(Class("uk-status"), Attr("role", "status"), Attr("data-status", () => status().ToString().ToLowerInvariant()),
            Text(() => status() switch
            {
                LiveStatus.Connecting => "Connecting",
                LiveStatus.Reconnecting => "Reconnecting",
                LiveStatus.Offline => "Offline. Changes will be sent when you reconnect.",
                _ => pending is not null && pending() > 0 ? $"Live · {pending()} sending" : "Live",
            }));
    }

    public static UiNode EmptyState(string title, string? detail = null) =>
        Div(Class("uk-empty"), P(Class("uk-empty-title"), title), detail is null ? Span() : P(Class("uk-empty-detail"), detail));

    public readonly struct Keyed<T> : IEquatable<Keyed<T>>
    {
        private readonly IEqualityComparer<T> comparer;

        internal Keyed(T value, IEqualityComparer<T> comparer)
        {
            Value = value;
            this.comparer = comparer;
        }

        public T Value { get; }

        public bool Equals(Keyed<T> other) => comparer.Equals(Value, other.Value);

        public override bool Equals(object? obj) => obj is Keyed<T> other && Equals(other);

        public override int GetHashCode() => Value is null ? 0 : comparer.GetHashCode(Value);

        public static bool operator ==(Keyed<T> left, Keyed<T> right) => left.Equals(right);

        public static bool operator !=(Keyed<T> left, Keyed<T> right) => !left.Equals(right);
    }
}
