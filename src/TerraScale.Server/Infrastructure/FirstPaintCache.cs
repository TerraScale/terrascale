using System.Collections.Concurrent;

namespace TerraScale.Server.Infrastructure;

internal readonly record struct FirstPainted<TValue>(TValue Value, bool Refresh);

internal sealed class FirstPaintCache<TKey, TValue>(TimeProvider clock, int capacity, Func<TValue, bool> keepable)
    where TKey : notnull
{
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CurrentFor = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(25);

    private readonly ConcurrentDictionary<TKey, Held> _held = new();
    private readonly ConcurrentDictionary<TKey, Lazy<Task<TValue>>> _running = new();

    private sealed record Held(TValue Value, long At);

    public void Remember(TKey key, TValue value)
    {
        if (!keepable(value))
        {
            return;
        }

        if (_held.Count >= capacity && !_held.ContainsKey(key))
        {
            MakeRoom();
        }

        _held[key] = new Held(value, clock.GetTimestamp());
    }

    public async ValueTask<FirstPainted<TValue>> PaintAsync(
        TKey key,
        Func<CancellationToken, ValueTask<TValue>> everywhere,
        Func<CancellationToken, ValueTask<TValue>> here,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(everywhere);
        ArgumentNullException.ThrowIfNull(here);
        if (_held.TryGetValue(key, out var held) && clock.GetElapsedTime(held.At) is var age && age < KeptFor)
        {
            if (age <= CurrentFor)
            {
                return new FirstPainted<TValue>(held.Value, false);
            }

            _ = Start(key, everywhere);
            return new FirstPainted<TValue>(held.Value, true);
        }

        var running = Start(key, everywhere);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var first = await Task.WhenAny(running, Task.Delay(LongestWait, clock, wait.Token)).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return ReferenceEquals(first, running)
            ? new FirstPainted<TValue>(await running.ConfigureAwait(false), false)
            : new FirstPainted<TValue>(await here(cancellationToken).ConfigureAwait(false), true);
    }

    private Task<TValue> Start(TKey key, Func<CancellationToken, ValueTask<TValue>> everywhere)
    {
        var added = new Lazy<Task<TValue>>(() => RunAsync(key, everywhere));
        var running = _running.GetOrAdd(key, added).Value;
        _ = running.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return running;
    }

    private async Task<TValue> RunAsync(TKey key, Func<CancellationToken, ValueTask<TValue>> everywhere)
    {
        await Task.Yield();
        try
        {
            var value = await everywhere(CancellationToken.None).ConfigureAwait(false);
            Remember(key, value);
            return value;
        }
        finally
        {
            _running.TryRemove(key, out _);
        }
    }

    private void MakeRoom()
    {
        var oldest = _held.ToArray().OrderBy(static pair => pair.Value.At).Take(Math.Max(1, capacity / 4));
        foreach (var pair in oldest)
        {
            _held.TryRemove(pair);
        }
    }
}
