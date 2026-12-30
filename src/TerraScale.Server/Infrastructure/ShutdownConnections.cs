using System.Collections.Concurrent;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace TerraScale.Server.Infrastructure;

public sealed class ShutdownConnections : IDisposable
{
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(8);

    private readonly ConcurrentDictionary<ConnectionContext, byte> _open = new();
    private readonly TimeProvider _time;
    private readonly CancellationTokenRegistration _stopping;
    private ITimer? _deadline;
    private volatile bool _drained;

    public ShutdownConnections(IHostApplicationLifetime lifetime, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _time = timeProvider;
        _stopping = lifetime.ApplicationStopping.Register(static state => ((ShutdownConnections)state!).StartDrain(), this);
    }

    public async Task TrackAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(next);
        _open.TryAdd(connection, 0);
        try
        {
            if (_drained)
            {
                Close(connection);
            }

            await next(connection);
        }
        finally
        {
            _open.TryRemove(connection, out _);
        }
    }

    public void Dispose()
    {
        _stopping.Dispose();
        _deadline?.Dispose();
    }

    private void StartDrain() =>
        _deadline = _time.CreateTimer(static state => ((ShutdownConnections)state!).CloseAll(), this, DrainTimeout, Timeout.InfiniteTimeSpan);

    private void CloseAll()
    {
        _drained = true;
        foreach (var connection in _open.Keys)
        {
            Close(connection);
        }
    }

    private static void Close(ConnectionContext connection) =>
        connection.Abort(new ConnectionAbortedException("The server is stopping."));
}

public static class ShutdownConnectionsExtensions
{
    public static void CloseConnectionsAfterDrain(this KestrelServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var connections = options.ApplicationServices.GetRequiredService<ShutdownConnections>();
        options.ConfigureEndpointDefaults(endpoint => endpoint.Use(next => connection => connections.TrackAsync(connection, next)));
    }
}
