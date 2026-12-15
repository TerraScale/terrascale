using NetWasm.UI.Reactive;

namespace TerraScale.Apps.UIKit;

public enum MutationKind
{
    Insert,
    Update,
    Delete,
}

public enum MutationState
{
    Pending,
    Confirmed,
    Failed,
    Discarded,
}

public enum LiveStatus
{
    Connecting,
    Live,
    Reconnecting,
    Offline,
}

public sealed class Mutation<TKey, T>
    where TKey : notnull
{
    private readonly Signal<MutationState> state = new(MutationState.Pending);
    private readonly Signal<string?> error = new(null);

    internal Mutation(string id, MutationKind kind, TKey key, T? value, Func<T, T>? change)
    {
        Id = id;
        Kind = kind;
        Key = key;
        Value = value;
        Change = change;
    }

    public string Id { get; }

    public MutationKind Kind { get; }

    public TKey Key { get; }

    public T? Value { get; internal set; }

    public int Attempts { get; internal set; } = 1;

    public MutationState State => state.Value;

    public string? Error => error.Value;

    public bool IsSettled => state.Value is MutationState.Confirmed or MutationState.Discarded;

    internal Func<T, T>? Change { get; }

    internal MutationState PeekState() => state.Peek();

    internal string? PeekError() => error.Peek();

    internal void Settle(MutationState next, string? message)
    {
        state.Value = next;
        error.Value = message;
    }

    public override string ToString() => $"{Kind} {Key} {state.Peek()}";
}

public readonly record struct LiveChange<TKey, T>(bool IsDelete, TKey Key, T? Value)
    where TKey : notnull
{
    public static LiveChange<TKey, T> Upsert(TKey key, T value) => new(false, key, value);

    public static LiveChange<TKey, T> Delete(TKey key) => new(true, key, default);
}

public sealed class LiveCollectionOptions<TKey, T>
    where TKey : notnull
{
    public Comparison<T>? Sort { get; init; }

    public Func<T, string?>? CorrelationId { get; init; }

    public Func<T, T, bool>? IsNewer { get; init; }

    public IEqualityComparer<TKey>? Keys { get; init; }

    public Func<string>? NewMutationId { get; init; }
}
