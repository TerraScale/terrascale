using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed partial class RealtimeAdmission : IDisposable
{
    public static readonly TimeSpan CapacityRetryAfter = TimeSpan.FromSeconds(5);

    private const string RevokedKeyPrefix = "revoked_";

    private const char KeySeparator = '\u001f';

    private readonly RealtimeConfig _config;
    private readonly ILogger<RealtimeAdmission> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _projectCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _callerCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RealtimeLease>> _watchers = new(StringComparer.Ordinal);
    private readonly HashSet<RealtimeLease> _userSessions = [];
    private readonly HashSet<RealtimeLease> _all = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenRegistration _lifetimeRegistration;
    private int _activeSubscribers;
    private long _rejected;
    private bool _shuttingDown;
    private int _disposed;

    public RealtimeAdmission(RealtimeConfig config, ILogger<RealtimeAdmission> logger, IHostApplicationLifetime? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);
        _config = config;
        _logger = logger;
        if (lifetime is not null)
        {
            _lifetimeRegistration = lifetime.ApplicationStopping.Register(static state => ((RealtimeAdmission)state!).BeginShutdown(), this);
        }
    }

    public RealtimeConfig Config => _config;

    public CancellationToken Stopping => _stopping.Token;

    public bool IsStopping => _stopping.IsCancellationRequested;

    public int ActiveSubscribers => Volatile.Read(ref _activeSubscribers);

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

            lease = new RealtimeLease(this, identity, onTerminate, onReauthorize);
            Track(lease);
            Interlocked.Increment(ref _activeSubscribers);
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
            lease.Terminate(RealtimeEventTypes.Shutdown, "server_shutting_down");
        }

        LogShutdown(_logger, all.Length);
    }

    public void HandleSystemDeletes(CommittedOpBatch batch, Action invalidateAuth)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(invalidateAuth);
        var invalidated = false;
        if (Volatile.Read(ref _activeSubscribers) == 0)
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            var isDelete = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
            var isMemberUpdate = string.Equals(entry.Collection, "project_members", StringComparison.Ordinal)
                && string.Equals(entry.Kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal);
            var revokedKey = LedgerSubject(entry, "api_key_ledger", RevokedKeyPrefix);
            var deniedMembership = LedgerSubject(entry, AuthLedger.Collection, AuthLedger.MembershipPrefix);
            if ((!isDelete && !isMemberUpdate && revokedKey is null && deniedMembership is null) || entry.DocId is not { Length: > 0 } entryId)
            {
                continue;
            }

            var docId = revokedKey ?? entryId;
            (string? EventType, string? Reason) action = (revokedKey, deniedMembership, entry.Collection) switch
            {
                ({ }, _, _) => (RealtimeEventTypes.Revoked, "api_key_revoked"),
                (_, { }, _) => (string.Empty, string.Empty),
                (_, _, "api_keys") => (RealtimeEventTypes.Revoked, "api_key_revoked"),
                (_, _, "projects") => (RealtimeEventTypes.Closed, "project_deleted"),
                (_, _, "databases") => (RealtimeEventTypes.Closed, "database_deleted"),
                (_, _, "sessions") => (string.Empty, string.Empty),
                (_, _, "project_members") => (string.Empty, string.Empty),
                _ => (null, null),
            };
            if (action.EventType is not { } eventType || action.Reason is not { } reason)
            {
                continue;
            }

            RealtimeLease[] affected;
            lock (_lock)
            {
                affected = eventType.Length == 0
                    ? [.. _userSessions]
                    : _watchers.TryGetValue(WatchKey(revokedKey is null ? entry.Collection : "api_keys", docId), out var list) ? [.. list] : [];
            }

            if (eventType.Length == 0 && !invalidated)
            {
                invalidateAuth();
                invalidated = true;
            }

            foreach (var lease in affected)
            {
                if (eventType.Length == 0)
                {
                    lease.Reauthorize();
                }
                else
                {
                    lease.Terminate(eventType, reason);
                }
            }
        }
    }

    private static string? LedgerSubject(OpLogEntry entry, string collection, string prefix) =>
        string.Equals(entry.Collection, collection, StringComparison.Ordinal)
        && !string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
        && entry.DocId is { } id
        && id.StartsWith(prefix, StringComparison.Ordinal)
            ? id[prefix.Length..]
            : null;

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
            Interlocked.Decrement(ref _activeSubscribers);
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
        if (identity.ProjectId is { } projectId)
        {
            _projectCounts[projectId] = _projectCounts.GetValueOrDefault(projectId) + 1;
        }

        if (identity.Caller is { } caller)
        {
            _callerCounts[caller] = _callerCounts.GetValueOrDefault(caller) + 1;
        }

        if (identity.UserSession)
        {
            _userSessions.Add(lease);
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
        _userSessions.Remove(lease);
        Decrement(_projectCounts, identity.ProjectId);
        Decrement(_callerCounts, identity.Caller);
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
    private int _released;

    internal RealtimeLease(RealtimeAdmission owner, RealtimeSubscriberIdentity identity, Action<string, string> onTerminate, Action onReauthorize)
    {
        _owner = owner;
        _onTerminate = onTerminate;
        _onReauthorize = onReauthorize;
        Identity = identity;
    }

    public RealtimeSubscriberIdentity Identity { get; }

    public bool IsReleased => Volatile.Read(ref _released) == 1;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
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

    internal void Reauthorize()
    {
        if (!IsReleased)
        {
            _onReauthorize();
        }
    }
}
