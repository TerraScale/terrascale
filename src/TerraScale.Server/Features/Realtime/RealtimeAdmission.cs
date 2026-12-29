using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed partial class RealtimeAdmission : IDisposable
{
    public static readonly TimeSpan CapacityRetryAfter = TimeSpan.FromSeconds(5);

    private const char KeySeparator = '\u001f';

    private readonly RealtimeConfig _config;
    private readonly ILogger<RealtimeAdmission> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _projectCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _callerCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RealtimeLease>> _watchers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<RealtimeLease>> _users = new(StringComparer.Ordinal);
    private readonly HashSet<RealtimeLease> _all = [];
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenRegistration _lifetimeRegistration;
    private int _activeSubscribers;
    private int _watcherCount;
    private long _rejected;
    private bool _shuttingDown;
    private int _disposed;

    public RealtimeAdmission(RealtimeConfig config, ILogger<RealtimeAdmission> logger, IHostApplicationLifetime? lifetime = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);
        _config = config;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (lifetime is not null)
        {
            _lifetimeRegistration = lifetime.ApplicationStopping.Register(static state => ((RealtimeAdmission)state!).BeginShutdown(), this);
        }
    }

    public RealtimeConfig Config => _config;

    public CancellationToken Stopping => _stopping.Token;

    public bool IsStopping => _stopping.IsCancellationRequested;

    public int ActiveSubscribers => Volatile.Read(ref _activeSubscribers);

    public bool HasAnyWatchers => Volatile.Read(ref _activeSubscribers) > 0 || Volatile.Read(ref _watcherCount) > 0;

    public long Rejected => Interlocked.Read(ref _rejected);

    public static string WatchKey(string collection, string documentId) =>
        string.Concat(collection, KeySeparator.ToString(), documentId);

    public AcquireLeaseOutcome TryAcquire(RealtimeSubscriberIdentity identity, Action<string, string> onTerminate, Action onReauthorize)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(onTerminate);
        ArgumentNullException.ThrowIfNull(onReauthorize);
        RealtimeLease lease;
        lock (_lock)
        {
            if (_shuttingDown || Volatile.Read(ref _disposed) != 0)
            {
                return Reject(_config.MaxSubscribers, "node");
            }

            var limit = identity.Dashboard ? _config.MaxSubscribers : _config.MaxSubscribers - _config.DashboardReserve;
            if (_activeSubscribers >= limit)
            {
                return Reject(_config.MaxSubscribers, "node");
            }

            if (identity.ProjectId is { } projectId && _projectCounts.GetValueOrDefault(projectId) >= _config.MaxPerProject)
            {
                return Reject(_config.MaxPerProject, "project");
            }

            if (identity.Caller is { } caller && _callerCounts.GetValueOrDefault(caller) >= _config.MaxPerCaller)
            {
                return Reject(_config.MaxPerCaller, "caller");
            }

            lease = new RealtimeLease(this, identity, onTerminate, onReauthorize, isWatcher: false);
            Track(lease);
            Interlocked.Increment(ref _activeSubscribers);
        }

        if (identity.ExpiresAt is { } expiresAt)
        {
            lease.ReauthorizeAt(_timeProvider, expiresAt);
        }

        lease.Reauthorize();
        return lease;
    }

    public AcquireLeaseOutcome RegisterWatcher(RealtimeSubscriberIdentity identity, Action<string, string> onTerminate, Action onReauthorize)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(onTerminate);
        ArgumentNullException.ThrowIfNull(onReauthorize);
        RealtimeLease lease;
        lock (_lock)
        {
            if (_shuttingDown || Volatile.Read(ref _disposed) != 0)
            {
                return Reject(_config.MaxSubscribers, "node");
            }

            lease = new RealtimeLease(this, identity, onTerminate, onReauthorize, isWatcher: true);
            Track(lease);
            Interlocked.Increment(ref _watcherCount);
        }

        if (identity.ExpiresAt is { } expiresAt)
        {
            lease.ReauthorizeAt(_timeProvider, expiresAt);
        }

        lease.Reauthorize();
        return lease;
    }

    public void BeginShutdown()
    {
        RealtimeLease[] all;
        lock (_lock)
        {
            if (_shuttingDown)
            {
                return;
            }

            _shuttingDown = true;
            all = [.. _all];
        }

        _stopping.Cancel();
        foreach (var lease in all)
        {
            if (lease.IsWatcher)
            {
                continue;
            }

            lease.Terminate(RealtimeEventTypes.Shutdown, "server_shutting_down");
        }

        LogShutdown(_logger, all.Length);
    }

    public void RecheckUser(string userId)
    {
        ArgumentNullException.ThrowIfNull(userId);
        RealtimeLease[] touched;
        lock (_lock)
        {
            touched = Copy(_users, userId);
        }

        foreach (var lease in touched)
        {
            lease.Reauthorize();
        }
    }

    public void HandleSystemChanges(CommittedOpBatch batch, Action invalidateAuth)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(invalidateAuth);
        if (Volatile.Read(ref _activeSubscribers) == 0 && Volatile.Read(ref _watcherCount) == 0)
        {
            return;
        }

        HashSet<RealtimeLease>? recheck = null;
        foreach (var entry in batch.Entries)
        {
            var trigger = RealtimeRevocations.Classify(entry);
            if (trigger is NoStreamEffect)
            {
                continue;
            }

            RealtimeLease[] touched;
            lock (_lock)
            {
                touched = trigger switch
                {
                    EndWatchers end => Copy(_watchers, end.WatchKey),
                    RecheckKey key => Copy(_watchers, WatchKey(SystemStore.ApiKeysCol, key.KeyId)),
                    RecheckUser user => Copy(_users, user.UserId),
                    RecheckEveryUser => [.. _users.Values.SelectMany(static owned => owned)],
                    NoStreamEffect => [],
                };
            }

            if (trigger is EndWatchers ending)
            {
                foreach (var lease in touched)
                {
                    lease.Terminate(ending.EventType, ending.Reason);
                }
            }
            else if (touched.Length > 0)
            {
                (recheck ??= []).UnionWith(touched);
            }
        }

        if (recheck is not { Count: > 0 })
        {
            return;
        }

        invalidateAuth();
        foreach (var lease in recheck)
        {
            lease.Reauthorize();
        }
    }

    private static RealtimeLease[] Copy<TLeases>(Dictionary<string, TLeases> index, string key)
        where TLeases : IEnumerable<RealtimeLease> =>
        index.TryGetValue(key, out var leases) ? [.. leases] : [];

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetimeRegistration.Dispose();
        _stopping.Cancel();
    }

    internal void Release(RealtimeLease lease)
    {
        lock (_lock)
        {
            if (!_all.Remove(lease))
            {
                return;
            }

            Untrack(lease);
            if (lease.IsWatcher)
            {
                Interlocked.Decrement(ref _watcherCount);
            }
            else
            {
                Interlocked.Decrement(ref _activeSubscribers);
            }
        }
    }

    private RealtimeCapacityExceeded Reject(int limit, string scope)
    {
        Interlocked.Increment(ref _rejected);
        return new RealtimeCapacityExceeded(limit, CapacityRetryAfter) { Scope = scope };
    }

    private void Track(RealtimeLease lease)
    {
        var identity = lease.Identity;
        _all.Add(lease);
        if (!lease.IsWatcher && identity.ProjectId is { } projectId)
        {
            _projectCounts[projectId] = _projectCounts.GetValueOrDefault(projectId) + 1;
        }

        if (!lease.IsWatcher && identity.Caller is { } caller)
        {
            _callerCounts[caller] = _callerCounts.GetValueOrDefault(caller) + 1;
        }

        if (identity.UserId is { } userId)
        {
            if (!_users.TryGetValue(userId, out var owned))
            {
                owned = [];
                _users[userId] = owned;
            }

            owned.Add(lease);
        }

        foreach (var key in identity.WatchKeys)
        {
            if (!_watchers.TryGetValue(key, out var list))
            {
                list = [];
                _watchers[key] = list;
            }

            list.Add(lease);
        }
    }

    private void Untrack(RealtimeLease lease)
    {
        var identity = lease.Identity;
        if (identity.UserId is { } userId && _users.TryGetValue(userId, out var owned) && owned.Remove(lease) && owned.Count == 0)
        {
            _users.Remove(userId);
        }

        if (!lease.IsWatcher)
        {
            Decrement(_projectCounts, identity.ProjectId);
            Decrement(_callerCounts, identity.Caller);
        }
        foreach (var key in identity.WatchKeys)
        {
            if (_watchers.TryGetValue(key, out var list) && list.Remove(lease) && list.Count == 0)
            {
                _watchers.Remove(key);
            }
        }
    }

    private static void Decrement(Dictionary<string, int> counts, string? key)
    {
        if (key is null || !counts.TryGetValue(key, out var current))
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

    [LoggerMessage(EventId = 7623, Level = LogLevel.Information, Message = "Realtime admission shutting down; notified {Subscribers} subscribers")]
    private static partial void LogShutdown(ILogger logger, int subscribers);
}

public sealed class RealtimeLease : IDisposable
{
    private readonly RealtimeAdmission _owner;
    private readonly Action<string, string> _onTerminate;
    private readonly Action _onReauthorize;
    private ITimer? _expiry;
    private int _released;

    internal RealtimeLease(RealtimeAdmission owner, RealtimeSubscriberIdentity identity, Action<string, string> onTerminate, Action onReauthorize, bool isWatcher = false)
    {
        _owner = owner;
        _onTerminate = onTerminate;
        _onReauthorize = onReauthorize;
        Identity = identity;
        IsWatcher = isWatcher;
    }

    public RealtimeSubscriberIdentity Identity { get; }

    public bool IsWatcher { get; }

    public bool IsReleased => Volatile.Read(ref _released) == 1;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            Interlocked.Exchange(ref _expiry, null)?.Dispose();
            _owner.Release(this);
        }
    }

    internal void Terminate(string eventType, string reason)
    {
        if (!IsReleased)
        {
            _onTerminate(eventType, reason);
        }
    }

    internal void ReauthorizeAt(TimeProvider timeProvider, DateTimeOffset expiresAt)
    {
        var delay = expiresAt - timeProvider.GetUtcNow() + TimeSpan.FromMilliseconds(50);
        var timer = timeProvider.CreateTimer(
            static state => ((RealtimeLease)state!).Reauthorize(),
            this,
            delay < TimeSpan.Zero ? TimeSpan.Zero : delay,
            Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref _expiry, timer)?.Dispose();
        if (IsReleased)
        {
            Interlocked.Exchange(ref _expiry, null)?.Dispose();
        }
    }

    internal void Reauthorize()
    {
        if (!IsReleased)
        {
            _onReauthorize();
        }
    }
}
