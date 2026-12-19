using NetWasm.UI;
using NetWasm.UI.Reactive;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit;

public sealed class LiveCollection<TKey, T> : IReadOnlySignal<IReadOnlyList<Row<TKey, T>>>
    where TKey : notnull
{
    private readonly Func<T, TKey> keyOf;
    private readonly LiveCollectionOptions<TKey, T> options;
    private readonly Dictionary<TKey, T> confirmed;
    private readonly List<TKey> confirmedOrder = [];
    private readonly Dictionary<TKey, TKey> aliases;
    private readonly List<Mutation<TKey, T>> mutations = [];
    private readonly Signal<int> pendingCount = new(0);
    private readonly Signal<int> failedCount = new(0);
    private readonly Signal<LiveStatus> status = new(LiveStatus.Connecting);
    private readonly Signal<bool> synced = new(false);
    private readonly Signal<string?> lastError = new(null);

    public LiveCollection(Func<T, TKey> keyOf, LiveCollectionOptions<TKey, T>? options = null)
    {
        ArgumentNullException.ThrowIfNull(keyOf);
        this.keyOf = keyOf;
        this.options = options ?? new LiveCollectionOptions<TKey, T>();
        confirmed = new Dictionary<TKey, T>(this.options.Keys);
        aliases = new Dictionary<TKey, TKey>(this.options.Keys);
        Rows = new ReactiveList<TKey, T>(keyOf, null, this.options.Sort, this.options.Keys);
    }

    public ReactiveList<TKey, T> Rows { get; }

    public IReadOnlyList<Row<TKey, T>> Value => Rows.Value;

    public int Count => Rows.Count;

    public int PendingCount => pendingCount.Value;

    public int FailedCount => failedCount.Value;

    public LiveStatus Status => status.Value;

    public bool IsSynced => synced.Value;

    public string? LastError => lastError.Value;

    public IReadOnlyList<Mutation<TKey, T>> Mutations => [.. mutations];

    public IReadOnlyList<Row<TKey, T>> Peek() => Rows.Peek();

    public Row<TKey, T>? Find(TKey key) => Rows.Find(Resolve(key));

    public TKey Resolve(TKey key) => aliases.TryGetValue(key, out var stable) ? stable : key;

    public TKey? ServerKey(TKey stableKey)
    {
        foreach (var pair in aliases)
        {
            if (confirmed.Comparer.Equals(pair.Value, stableKey))
            {
                return pair.Key;
            }
        }

        return confirmed.ContainsKey(stableKey) ? stableKey : default;
    }

    public For<Row<TKey, T>, TKey> Each(Func<Row<TKey, T>, UiNode> render) => Rows.Each(render);

    public void SetStatus(LiveStatus next) => status.Value = next;

    public void ApplySnapshot(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        confirmed.Clear();
        confirmedOrder.Clear();
        foreach (var item in items)
        {
            Store(item);
        }

        PruneAliases();

        Scheduler.Batch(() =>
        {
            synced.Value = true;
            status.Value = LiveStatus.Live;
            Rebuild();
        });
    }

    public void ApplyChange(LiveChange<TKey, T> change) => ApplyChanges([change]);

    public void ApplyChanges(IEnumerable<LiveChange<TKey, T>> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        foreach (var change in changes)
        {
            if (change.IsDelete)
            {
                var stable = Resolve(change.Key);
                if (confirmed.Remove(stable))
                {
                    confirmedOrder.Remove(stable);
                }

                RemoveAliasesFor(stable);
            }
            else if (change.Value is { } value)
            {
                Store(value);
            }
        }

        Rebuild();
    }

    public Mutation<TKey, T> Insert(T optimistic) => Insert(_ => optimistic);

    public Mutation<TKey, T> Insert(Func<string, T> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        var id = NextId();
        var value = build(id);
        var mutation = new Mutation<TKey, T>(id, MutationKind.Insert, keyOf(value), value, null);
        mutations.Add(mutation);
        Rebuild();
        return mutation;
    }

    public Mutation<TKey, T>? Update(TKey key, Func<T, T> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var stable = Resolve(key);
        if (Rows.Find(stable) is null)
        {
            return null;
        }

        var mutation = new Mutation<TKey, T>(NextId(), MutationKind.Update, stable, default, change);
        mutations.Add(mutation);
        Rebuild();
        return mutation;
    }

    public Mutation<TKey, T>? Delete(TKey key)
    {
        var stable = Resolve(key);
        if (Rows.Find(stable) is null)
        {
            return null;
        }

        var pendingInsert = mutations.Find(m => m.Kind == MutationKind.Insert && confirmed.Comparer.Equals(m.Key, stable));
        if (pendingInsert is not null && !confirmed.ContainsKey(stable))
        {
            Discard(pendingInsert);
            return pendingInsert;
        }

        var mutation = new Mutation<TKey, T>(NextId(), MutationKind.Delete, stable, default, null);
        mutations.Add(mutation);
        Rebuild();
        return mutation;
    }

    public void Confirm(Mutation<TKey, T> mutation) => Confirm(mutation, default, false);

    public void Confirm(Mutation<TKey, T> mutation, T serverValue) => Confirm(mutation, serverValue, true);

    public void Fail(Mutation<TKey, T> mutation, string error)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (!mutations.Contains(mutation))
        {
            return;
        }

        Scheduler.Batch(() =>
        {
            mutation.Settle(MutationState.Failed, error);
            lastError.Value = error;
            Rebuild();
        });
    }

    public bool Retry(Mutation<TKey, T> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (mutation.PeekState() != MutationState.Failed || !mutations.Contains(mutation))
        {
            return false;
        }

        Scheduler.Batch(() =>
        {
            mutation.Attempts++;
            mutation.Settle(MutationState.Pending, null);
            Rebuild();
        });
        return true;
    }

    public void Discard(Mutation<TKey, T> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (!mutations.Contains(mutation))
        {
            return;
        }

        if (mutation.Kind == MutationKind.Insert && !confirmed.ContainsKey(mutation.Key))
        {
            DiscardForKey(mutation.Key);
            return;
        }

        mutations.Remove(mutation);
        Scheduler.Batch(() =>
        {
            mutation.Settle(MutationState.Discarded, mutation.PeekError());
            Rebuild();
        });
    }

    public Mutation<TKey, T>? MutationFor(TKey key)
    {
        var stable = Resolve(key);
        for (var i = mutations.Count - 1; i >= 0; i--)
        {
            if (confirmed.Comparer.Equals(mutations[i].Key, stable))
            {
                return mutations[i];
            }
        }

        return null;
    }

    public async Task<bool> CommitAsync(Mutation<TKey, T> mutation, Func<Mutation<TKey, T>, CancellationToken, Task<T?>> send, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        ArgumentNullException.ThrowIfNull(send);
        T? result;
        try
        {
            result = await send(mutation, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Fail(mutation, "Cancelled");
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(mutation, exception.Message);
            return false;
        }

        if (mutation.PeekState() is MutationState.Confirmed or MutationState.Discarded)
        {
            return mutation.PeekState() == MutationState.Confirmed;
        }

        if (result is null)
        {
            Confirm(mutation);
        }
        else
        {
            Confirm(mutation, result);
        }

        return true;
    }

    private void Confirm(Mutation<TKey, T> mutation, T? serverValue, bool hasValue)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (!mutations.Remove(mutation))
        {
            return;
        }

        Scheduler.Batch(() =>
        {
            if (hasValue && serverValue is not null)
            {
                var serverKey = keyOf(serverValue);
                if (mutation.Kind == MutationKind.Insert && !confirmed.Comparer.Equals(serverKey, mutation.Key))
                {
                    aliases[serverKey] = mutation.Key;
                }

                Store(serverValue);
            }
            else if (mutation.Kind == MutationKind.Insert && mutation.Value is { } optimistic)
            {
                Store(optimistic);
            }
            else if (mutation.Kind == MutationKind.Update && confirmed.TryGetValue(mutation.Key, out var current) && mutation.Change is { } change)
            {
                confirmed[mutation.Key] = change(current);
            }
            else if (mutation.Kind == MutationKind.Delete && confirmed.Remove(mutation.Key))
            {
                confirmedOrder.Remove(mutation.Key);
                RemoveAliasesFor(mutation.Key);
            }

            mutation.Settle(MutationState.Confirmed, null);
            Rebuild();
        });
    }

    private void Store(T item)
    {
        var serverKey = keyOf(item);
        if (options.CorrelationId?.Invoke(item) is { } correlation)
        {
            var match = mutations.Find(m => m.Kind == MutationKind.Insert && m.Id == correlation);
            if (match is not null)
            {
                if (!confirmed.Comparer.Equals(serverKey, match.Key))
                {
                    aliases[serverKey] = match.Key;
                }

                mutations.Remove(match);
                match.Settle(MutationState.Confirmed, null);
            }
        }

        var stable = Resolve(serverKey);
        if (confirmed.TryGetValue(stable, out var existing))
        {
            if (options.IsNewer is { } isNewer && !isNewer(item, existing))
            {
                return;
            }

            confirmed[stable] = item;
            return;
        }

        confirmed[stable] = item;
        confirmedOrder.Add(stable);
    }

    private void Rebuild()
    {
        var values = new Dictionary<TKey, ReactiveList<TKey, T>.RowEntry>(confirmed.Comparer);
        var order = new List<TKey>(confirmedOrder.Count + mutations.Count);
        foreach (var key in confirmedOrder)
        {
            values[key] = new(key, confirmed[key], RowState.Confirmed, null);
            order.Add(key);
        }

        var pending = 0;
        var failed = 0;
        foreach (var mutation in mutations)
        {
            var state = mutation.PeekState();
            var rowState = state == MutationState.Failed ? RowState.Failed : RowState.Pending;
            if (state == MutationState.Failed)
            {
                failed++;
            }
            else
            {
                pending++;
            }

            switch (mutation.Kind)
            {
                case MutationKind.Insert when mutation.Value is { } value:
                    if (!values.ContainsKey(mutation.Key))
                    {
                        order.Add(mutation.Key);
                    }

                    values[mutation.Key] = new(mutation.Key, value, rowState, mutation.PeekError());
                    break;
                case MutationKind.Update when values.TryGetValue(mutation.Key, out var current) && mutation.Change is { } change:
                    values[mutation.Key] = current with
                    {
                        Value = change(current.Value),
                        State = Max(current.State, rowState),
                        Error = mutation.PeekError() ?? current.Error,
                    };
                    break;
                case MutationKind.Delete:
                    if (state == MutationState.Failed)
                    {
                        if (values.TryGetValue(mutation.Key, out var existing))
                        {
                            values[mutation.Key] = existing with
                            {
                                State = Max(existing.State, RowState.Failed),
                                Error = mutation.PeekError() ?? existing.Error,
                            };
                        }
                    }
                    else
                    {
                        values.Remove(mutation.Key);
                    }

                    break;
            }
        }

        var entries = new List<ReactiveList<TKey, T>.RowEntry>(values.Count);
        for (var i = 0; i < order.Count; i++)
        {
            if (values.TryGetValue(order[i], out var entry))
            {
                entries.Add(entry);
            }
        }

        Scheduler.Batch(() =>
        {
            pendingCount.Value = pending;
            failedCount.Value = failed;
            Rows.Reconcile(entries);
        });
    }

    private void DiscardForKey(TKey stable)
    {
        List<Mutation<TKey, T>>? removed = null;
        for (var i = mutations.Count - 1; i >= 0; i--)
        {
            if (confirmed.Comparer.Equals(mutations[i].Key, stable))
            {
                (removed ??= []).Add(mutations[i]);
                mutations.RemoveAt(i);
            }
        }

        if (removed is null)
        {
            return;
        }

        Scheduler.Batch(() =>
        {
            foreach (var mutation in removed)
            {
                mutation.Settle(MutationState.Discarded, mutation.PeekError());
            }

            Rebuild();
        });
    }

    private void PruneAliases()
    {
        if (aliases.Count == 0)
        {
            return;
        }

        List<TKey>? stale = null;
        foreach (var pair in aliases)
        {
            if (!confirmed.ContainsKey(pair.Value) && !HasMutationFor(pair.Value))
            {
                (stale ??= []).Add(pair.Key);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var key in stale)
        {
            aliases.Remove(key);
        }
    }

    private void RemoveAliasesFor(TKey stableKey)
    {
        if (aliases.Count == 0)
        {
            return;
        }

        List<TKey>? stale = null;
        foreach (var pair in aliases)
        {
            if (confirmed.Comparer.Equals(pair.Value, stableKey))
            {
                (stale ??= []).Add(pair.Key);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var key in stale)
        {
            aliases.Remove(key);
        }
    }

    private bool HasMutationFor(TKey stableKey)
    {
        for (var i = 0; i < mutations.Count; i++)
        {
            if (confirmed.Comparer.Equals(mutations[i].Key, stableKey))
            {
                return true;
            }
        }

        return false;
    }

    private static RowState Max(RowState a, RowState b) => (RowState)Math.Max((int)a, (int)b);

    private string NextId()
    {
        if (options.NewMutationId is { } factory)
        {
            return factory();
        }

        return Guid.NewGuid().ToString("N");
    }
}
