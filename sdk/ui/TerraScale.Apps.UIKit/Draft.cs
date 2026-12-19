using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;

namespace TerraScale.Apps.UIKit;

public sealed class Draft<T>
{
    private readonly IEqualityComparer<T> comparer;
    private readonly Signal<T> original;
    private readonly Signal<T> value;
    private readonly Signal<bool> conflict = new(false);
    private readonly Signal<int> incomingVersion = new(0);
    private readonly Signal<bool> submitting = new(false);
    private readonly Signal<string?> submitError = new(null);
    private readonly Signal<bool> submitAttempted = new(false);
    private readonly List<Func<T, string?>> rules = [];
    private T? incoming;

    public Draft(T original, IEqualityComparer<T>? comparer = null)
    {
        this.comparer = comparer ?? EqualityComparer<T>.Default;
        this.original = new Signal<T>(original, this.comparer);
        value = new Signal<T>(original, this.comparer);
    }

    public T Original => original.Value;

    public T Value
    {
        get => value.Value;
        set => this.value.Value = value;
    }

    public bool IsDirty => !comparer.Equals(value.Value, original.Value);

    public bool HasConflict => conflict.Value;

    public T? Incoming
    {
        get
        {
            _ = incomingVersion.Value;
            return incoming;
        }
    }

    public bool IsSubmitting => submitting.Value;

    public string? SubmitError => submitError.Value;

    public bool SubmitAttempted => submitAttempted.Value;

    public string? Error
    {
        get
        {
            var current = value.Value;
            foreach (var rule in rules)
            {
                if (rule(current) is { Length: > 0 } message)
                {
                    return message;
                }
            }

            return null;
        }
    }

    public bool IsValid => Error is null;

    public string? ShownError => submitAttempted.Value ? Error : null;

    public bool CanSubmit => IsDirty && IsValid && !submitting.Value;

    public T Peek() => value.Peek();

    public Draft<T> Rule(Func<T, string?> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        rules.Add(rule);
        return this;
    }

    public void Edit(Func<T, T> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        value.Value = change(value.Peek());
    }

    public void Reset() => Scheduler.Batch(() =>
    {
        value.Value = original.Peek();
        submitError.Value = null;
        submitAttempted.Value = false;
    });

    public void Rebase(T server)
    {
        Scheduler.Batch(() =>
        {
            var dirty = !comparer.Equals(value.Peek(), original.Peek());
            if (!dirty)
            {
                original.Value = server;
                value.Value = server;
                incoming = default;
                conflict.Value = false;
            }
            else if (!comparer.Equals(server, original.Peek()))
            {
                incoming = server;
                incomingVersion.Value++;
                conflict.Value = true;
            }
        });
    }

    public void AcceptIncoming()
    {
        if (!conflict.Peek() || incoming is not { } server)
        {
            return;
        }

        Scheduler.Batch(() =>
        {
            original.Value = server;
            value.Value = server;
            incoming = default;
            conflict.Value = false;
        });
    }

    public void KeepMine()
    {
        if (!conflict.Peek() || incoming is not { } server)
        {
            return;
        }

        Scheduler.Batch(() =>
        {
            original.Value = server;
            incoming = default;
            conflict.Value = false;
        });
    }

    public void MarkSaved(T saved) => Scheduler.Batch(() =>
    {
        original.Value = saved;
        value.Value = saved;
        incoming = default;
        conflict.Value = false;
        submitError.Value = null;
        submitAttempted.Value = false;
    });

    public async Task<bool> SubmitAsync(Func<T, CancellationToken, Task<T>> save, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(save);
        submitAttempted.Value = true;
        if (submitting.Peek() || Error is not null)
        {
            return false;
        }

        Scheduler.Batch(() =>
        {
            submitting.Value = true;
            submitError.Value = null;
        });
        try
        {
            var saved = await save(value.Peek(), cancellationToken);
            MarkSaved(saved);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            submitError.Value = exception is OperationCanceledException ? "Cancelled" : exception.Message;
            return false;
        }
        finally
        {
            submitting.Value = false;
        }
    }

    public Content[] BindText(Func<T, string> get, Func<T, string, T> set)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        return [Html.Value(() => get(value.Value)), OnInput(e => Edit(current => set(current, e.Value ?? string.Empty)))];
    }

    public Content[] BindChecked(Func<T, bool> get, Func<T, bool, T> set)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        return [Checked(() => get(value.Value)), OnChange(e => Edit(current => set(current, e.Checked)))];
    }
}

public sealed class DraftStore<TKey>
    where TKey : notnull
{
    private readonly Dictionary<TKey, Signal<string>> drafts;
    private readonly Signal<int> version = new(0);

    public DraftStore(IEqualityComparer<TKey>? keys = null) => drafts = new Dictionary<TKey, Signal<string>>(keys);

    public int Count
    {
        get
        {
            _ = version.Value;
            var count = 0;
            foreach (var draft in drafts.Values)
            {
                if (draft.Value.Length > 0)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public Signal<string> For(TKey key)
    {
        if (!drafts.TryGetValue(key, out var draft))
        {
            draft = new Signal<string>(string.Empty);
            drafts[key] = draft;
            version.Value = version.Peek() + 1;
        }

        return draft;
    }

    public bool HasDraft(TKey key)
    {
        if (drafts.TryGetValue(key, out var draft))
        {
            return draft.Value.Length > 0;
        }

        _ = version.Value;
        return false;
    }

    public string Take(TKey key)
    {
        if (!drafts.TryGetValue(key, out var draft))
        {
            return string.Empty;
        }

        var text = draft.Peek();
        draft.Value = string.Empty;
        version.Value = version.Peek() + 1;
        return text;
    }

    public void Set(TKey key, string text)
    {
        For(key).Value = text ?? string.Empty;
        version.Value = version.Peek() + 1;
    }

    public IReadOnlyDictionary<TKey, string> Snapshot()
    {
        var result = new Dictionary<TKey, string>(drafts.Comparer);
        foreach (var pair in drafts)
        {
            if (pair.Value.Peek().Length > 0)
            {
                result[pair.Key] = pair.Value.Peek();
            }
        }

        return result;
    }

    public void Restore(IEnumerable<KeyValuePair<TKey, string>> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        Scheduler.Batch(() =>
        {
            foreach (var pair in saved)
            {
                For(pair.Key).Value = pair.Value ?? string.Empty;
            }

            version.Value++;
        });
    }
}
