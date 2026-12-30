using System.Collections.Concurrent;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal sealed class AppSocketHub : IHostedService, IDisposable
{
    private readonly AppSocketOptions _options;
    private readonly AppSocketMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<AppKey, int> _appCounts = [];
    private readonly Dictionary<string, int> _userCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _addressCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<AppKey, Dictionary<string, AppSocketConnection>> _connections = [];
    private readonly ConcurrentDictionary<AppSocketConnection, byte> _all = new();
    private readonly CancellationTokenSource _drainCts = new();
    private readonly CancellationTokenRegistration _stoppingRegistration;
    private readonly SemaphoreSlim _recheckSlots;
    private readonly IDisposable? _subscription;
    private ITimer? _recheckTimer;
    private int _activeLeases;
    private int _sweepRunning;
    private int _recheckRequested;
    private bool _stopping;
    private int _disposed;
    private TaskCompletionSource? _drained;

    public AppSocketHub(
        TimeProvider timeProvider,
        IHostApplicationLifetime? lifetime = null,
        AppSocketOptions? options = null,
        AppSocketMetrics? metrics = null,
        Live.AppLiveWatchHub? watchHub = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
        _options = options ?? new AppSocketOptions();
        _metrics = metrics ?? new AppSocketMetrics();
        _recheckSlots = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRechecks));
        _subscription = watchHub?.BindSystemCallbacks(
            key => Invalidate(c => c.AppKey == key, "app_deleted"),
            (_, user, _) => Invalidate(c => c.UserId is not null && (string.IsNullOrEmpty(user) || c.UserId == user)),
            (tenant, deleted) => Invalidate(c => c.TenantId == tenant, deleted ? "tenant_access_revoked" : null),
            () => Invalidate(static c => c.TenantId is not null));
        if (lifetime is not null)
        {
            _stoppingRegistration = lifetime.ApplicationStopping.Register(
                static state => ((AppSocketHub)state!).BeginShutdownDrain(),
                this);
        }
    }

    public AppSocketOptions Options => _options;
    public AppSocketMetrics Metrics => _metrics;
    public bool IsStopping => Volatile.Read(ref _stopping);
    public KeyValuePair<AppKey, int>[] SnapshotAppCounts()
    {
        lock (_gate)
        {
            return [.. _appCounts];
        }
    }

    public int ActiveCount => Volatile.Read(ref _activeLeases);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureRecheckTimer();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginShutdownDrain();
        Task drainTask;
        lock (_gate)
        {
            drainTask = _activeLeases == 0
                ? Task.CompletedTask
                : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        if (!drainTask.IsCompleted)
        {
            using var budget = new CancellationTokenSource(_options.ShutdownDrainBudget, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            try
            {
                await drainTask.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public SocketAdmissionOutcome TryAcquire(AppKey key, string? userId, string addressKey)
    {
        var userKey = string.IsNullOrEmpty(userId) ? null : string.Concat(key.Id, "\u001f", userId);
        lock (_gate)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0)
            {
                _metrics.LimitRejected(SocketLimitScope.ShuttingDown);
                return new SocketLeaseRejected(SocketLimitScope.ShuttingDown, 0);
            }

            if (_activeLeases >= _options.MaxConnectionsPerServer)
            {
                _metrics.LimitRejected(SocketLimitScope.Server);
                return new SocketLeaseRejected(SocketLimitScope.Server, _options.MaxConnectionsPerServer);
            }

            if (_appCounts.GetValueOrDefault(key) >= _options.MaxConnectionsPerApp)
            {
                _metrics.LimitRejected(SocketLimitScope.App);
                return new SocketLeaseRejected(SocketLimitScope.App, _options.MaxConnectionsPerApp);
            }

            if (userKey is not null && _userCounts.GetValueOrDefault(userKey) >= _options.MaxConnectionsPerUser)
            {
                _metrics.LimitRejected(SocketLimitScope.User);
                return new SocketLeaseRejected(SocketLimitScope.User, _options.MaxConnectionsPerUser);
            }

            if (_addressCounts.GetValueOrDefault(addressKey) >= _options.MaxConnectionsPerAddress)
            {
                _metrics.LimitRejected(SocketLimitScope.Address);
                return new SocketLeaseRejected(SocketLimitScope.Address, _options.MaxConnectionsPerAddress);
            }

            _activeLeases++;
            _appCounts[key] = _appCounts.GetValueOrDefault(key) + 1;
            if (userKey is not null)
            {
                _userCounts[userKey] = _userCounts.GetValueOrDefault(userKey) + 1;
            }

            _addressCounts[addressKey] = _addressCounts.GetValueOrDefault(addressKey) + 1;
        }

        return new SocketLeaseGranted(new AppSocketLease(this, key, userKey, addressKey));
    }

    public bool Register(AppSocketConnection connection)
    {
        lock (_gate)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (!_connections.TryGetValue(connection.AppKey, out var perApp))
            {
                perApp = new Dictionary<string, AppSocketConnection>(StringComparer.Ordinal);
                _connections[connection.AppKey] = perApp;
            }

            perApp[connection.Id] = connection;
        }

        _all.TryAdd(connection, 0);
        _metrics.ConnectionOpened();
        EnsureRecheckTimer();
        return true;
    }

    public void Unregister(AppSocketConnection connection)
    {
        var removed = false;
        lock (_gate)
        {
            if (_connections.TryGetValue(connection.AppKey, out var perApp) && perApp.Remove(connection.Id))
            {
                removed = true;
                if (perApp.Count == 0)
                {
                    _connections.Remove(connection.AppKey);
                }
            }
        }

        _all.TryRemove(connection, out _);
        if (removed)
        {
            _metrics.ConnectionClosed();
        }
    }

    public AppSocketConnection? TryGetConnection(AppKey key, string connectionId)
    {
        lock (_gate)
        {
            return _connections.TryGetValue(key, out var perApp) && perApp.TryGetValue(connectionId, out var connection)
                ? connection
                : null;
        }
    }

    public void BeginShutdownDrain()
    {
        lock (_gate)
        {
            if (_stopping)
            {
                return;
            }

            _stopping = true;
        }

        var drainDeadline = _time.GetUtcNow() + _options.ShutdownDrainBudget;
        _drainCts.Cancel();
        foreach (var connection in _all.Keys)
        {
            connection.InitiateDrain(drainDeadline);
        }
    }

    internal void ReleaseLease(AppKey key, string? userKey, string addressKey)
    {
        TaskCompletionSource? toComplete = null;
        lock (_gate)
        {
            _activeLeases--;
            Decrement(_appCounts, key);
            if (userKey is not null)
            {
                Decrement(_userCounts, userKey);
            }

            Decrement(_addressCounts, addressKey);
            if (_stopping && _activeLeases == 0)
            {
                toComplete = _drained;
            }
        }

        toComplete?.TrySetResult();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _subscription?.Dispose();
        _stoppingRegistration.Dispose();
        BeginShutdownDrain();
        Interlocked.Exchange(ref _recheckTimer, null)?.Dispose();
        _drainCts.Dispose();
        _recheckSlots.Dispose();
    }

    private void Invalidate(Func<AppSocketConnection, bool> matches, string? reason = null)
    {
        var recheckAny = false;
        foreach (var pair in _all)
        {
            if (matches(pair.Key))
            {
                if (reason is null)
                {
                    pair.Key.RequestRecheck();
                    recheckAny = true;
                }
                else
                {
                    pair.Key.Revoke(reason);
                }
            }
        }

        if (recheckAny)
        {
            Interlocked.Exchange(ref _recheckRequested, 1);
            OnRecheckTick();
        }
    }

    private void EnsureRecheckTimer()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _recheckTimer) is not null)
        {
            return;
        }

        var intervalMs = Math.Clamp(_options.RecheckInterval.TotalMilliseconds / 4, 25, 5_000);
        var period = TimeSpan.FromMilliseconds(intervalMs);
        var created = _time.CreateTimer(
            static state => ((AppSocketHub)state!).OnRecheckTick(),
            this,
            period,
            period);
        if (Interlocked.CompareExchange(ref _recheckTimer, created, null) is not null)
        {
            created.Dispose();
        }
        else if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Exchange(ref _recheckTimer, null)?.Dispose();
        }
    }

    private void OnRecheckTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || _stopping || _all.IsEmpty)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sweepRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(RunRecheckSweepAsync);
    }

    private async Task RunRecheckSweepAsync()
    {
        try
        {
            do
            {
                Interlocked.Exchange(ref _recheckRequested, 0);
                var now = _time.GetTimestamp();
                List<Task>? pending = null;
                foreach (var connection in _all.Keys)
                {
                    if (_stopping || Volatile.Read(ref _disposed) != 0)
                    {
                        break;
                    }

                    if (!connection.IsRecheckDue(now))
                    {
                        continue;
                    }

                    await _recheckSlots.WaitAsync(_drainCts.Token).ConfigureAwait(false);
                    pending ??= [];
                    pending.Add(CheckSingleAsync(connection));
                }

                if (pending is { Count: > 0 })
                {
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
            }
            while (!_stopping && Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _recheckRequested, 0) != 0);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Volatile.Write(ref _sweepRunning, 0);
            if (!_stopping && Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _recheckRequested) != 0)
            {
                OnRecheckTick();
            }
        }
    }

    private async Task CheckSingleAsync(AppSocketConnection connection)
    {
        try
        {
            await connection.RunRecheckAsync(_drainCts.Token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _recheckSlots.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static void Decrement<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull
    {
        if (!counts.TryGetValue(key, out var current))
        {
            return;
        }

        if (current <= 1)
        {
            counts.Remove(key);
        }
        else
        {
            counts[key] = current - 1;
        }
    }
}

internal sealed class AppSocketLease(AppSocketHub hub, AppKey key, string? userKey, string addressKey) : IDisposable
{
    private int _released;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            hub.ReleaseLease(key, userKey, addressKey);
        }
    }
}
