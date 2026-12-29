using System.Net;

namespace TerraScale.Server.Features.Replication;

public sealed class UnreplicatedWaitLimiter(TimeProvider timeProvider) : IDisposable
{
    public const int MaxConcurrentWaits = 16;

    public const int MaxWaitsPerClientPerMinute = 30;

    public const int MaxTrackedClients = 10_000;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _slots = new(MaxConcurrentWaits, MaxConcurrentWaits);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ClientWindow> _clients = new(StringComparer.Ordinal);

    public UnreplicatedWait? TryEnter(IPAddress? client)
    {
        var key = client?.ToString() ?? "unknown";
        return AdmitClient(key) is { } window && _slots.Wait(0) ? new UnreplicatedWait(this, key, window) : null;
    }

    public void Dispose() => _slots.Dispose();

    internal void Release() => _slots.Release();

    internal void Refund(string client, DateTimeOffset windowStart)
    {
        lock (_gate)
        {
            if (_clients.TryGetValue(client, out var window) && window.Start == windowStart && window.Count > 0)
            {
                _clients[client] = window with { Count = window.Count - 1 };
            }
        }
    }

    private DateTimeOffset? AdmitClient(string key)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_clients.Count >= MaxTrackedClients)
            {
                Sweep(now);
            }

            if (!_clients.TryGetValue(key, out var window) || now - window.Start >= Window)
            {
                if (_clients.Count >= MaxTrackedClients)
                {
                    return null;
                }

                window = new ClientWindow(now, 0);
            }

            if (window.Count >= MaxWaitsPerClientPerMinute)
            {
                return null;
            }

            _clients[key] = window with { Count = window.Count + 1 };
            return window.Start;
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        var stale = new List<string>();
        foreach (var (key, window) in _clients)
        {
            if (now - window.Start >= Window)
            {
                stale.Add(key);
            }
        }

        foreach (var key in stale)
        {
            _clients.Remove(key);
        }
    }

    private readonly record struct ClientWindow(DateTimeOffset Start, int Count);
}

public sealed class UnreplicatedWait(UnreplicatedWaitLimiter limiter, string client, DateTimeOffset windowStart) : IDisposable
{
    private int _refunded;
    private int _released;

    public void Refund()
    {
        if (Interlocked.Exchange(ref _refunded, 1) == 0)
        {
            limiter.Refund(client, windowStart);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            limiter.Release();
        }
    }
}
