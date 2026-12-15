using NetWasm.UI.Reactive;

namespace TerraScale.Apps.UIKit;

public enum RowState
{
    Confirmed,
    Pending,
    Failed,
}

public sealed class Row<TKey, T>
    where TKey : notnull
{
    private readonly Signal<T> value;
    private readonly Signal<RowState> state;
    private readonly Signal<string?> error;

    internal Row(TKey key, T value, RowState state, string? error)
    {
        Key = key;
        this.value = new Signal<T>(value);
        this.state = new Signal<RowState>(state);
        this.error = new Signal<string?>(error);
    }

    public TKey Key { get; }

    public T Value => value.Value;

    public RowState State => state.Value;

    public string? Error => error.Value;

    public bool IsPending => state.Value == RowState.Pending;

    public bool IsFailed => state.Value == RowState.Failed;

    public T Peek() => value.Peek();

    public RowState PeekState() => state.Peek();

    internal void Set(T next, RowState nextState, string? nextError)
    {
        value.Value = next;
        state.Value = nextState;
        error.Value = nextError;
    }

    public override string ToString() => $"{Key}: {value.Peek()} ({state.Peek()})";
}
