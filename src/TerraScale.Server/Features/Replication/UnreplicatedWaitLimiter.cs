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

    public IDisposable? TryEnter(IPAddress? client)
    {
        return AdmitClient(client) && _slots.Wait(0) ? new Slot(_slots) : null;
    }

    public void Dispose() => _slots.Dispose();

    private bool AdmitClient(IPAddress? client)
    {
        var key = client?.ToString() ?? "unknown";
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
                    return false;
                }

                window = new ClientWindow(now, 0);
            }

            if (window.Count >= MaxWaitsPerClientPerMinute)
            {
                return false;
            }

            _clients[key] = window with { Count = window.Count + 1 };
            return true;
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

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots.Release();
            }
        }
    }
}
