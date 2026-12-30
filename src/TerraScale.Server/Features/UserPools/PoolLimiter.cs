using System.Collections.Concurrent;

namespace TerraScale.Server.Features.UserPools;

internal sealed class PoolLimiter(TimeProvider time)
{
    private const int MaxTracked = 20_000;
    private const int DropAtOnce = MaxTracked / 4;

    private readonly ConcurrentDictionary<string, Table> _pools = new(StringComparer.Ordinal);

    private readonly record struct Window(long Until, int Count);

    private sealed class Table
    {
        internal Lock Gate { get; } = new();

        internal Dictionary<string, Window> Windows { get; } = new(StringComparer.Ordinal);
    }

    internal TimeSpan? Refuse(string pool, string key, int limit, TimeSpan length)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var table = _pools.GetOrAdd(pool, static _ => new Table());
        lock (table.Gate)
        {
            if (!table.Windows.TryGetValue(key, out var window) || window.Until <= now)
            {
                if (table.Windows.Count >= MaxTracked)
                {
                    foreach (var oldest in table.Windows.OrderBy(static pair => pair.Value.Until).Take(DropAtOnce).Select(static pair => pair.Key).ToArray())
                    {
                        table.Windows.Remove(oldest);
                    }
                }

                window = new Window(now + (long)length.TotalMilliseconds, 0);
            }

            window = window with { Count = window.Count + 1 };
            table.Windows[key] = window;
            return window.Count > limit ? TimeSpan.FromMilliseconds(Math.Max(1000, window.Until - now)) : null;
        }
    }
}
