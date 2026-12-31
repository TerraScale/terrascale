using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal readonly union AppLiveClientAcquireResult(AppLiveClientLease, RealtimeCapacityExceeded);

internal readonly record struct AppLiveSharedJoin(AppLiveSharedGroup Group, bool Created, AppLiveFrame? LatestFrame);
internal readonly union AppLiveSharedJoinResult(AppLiveSharedJoin, RealtimeCapacityExceeded, AppLiveInvalid);

internal sealed class AppLiveClientLease : IDisposable
{
    private readonly AppLiveHub _hub;
    private readonly RealtimeLease _realtimeLease;
    private readonly AppLiveClientSink _sink;
    private readonly string _appId;
    private readonly string? _userId;
    private readonly string? _tenantId;
    private int _disposed;

    internal AppLiveClientLease(
        AppLiveHub hub,
        RealtimeLease realtimeLease,
        AppLiveClientSink sink,
        string appId,
        string? userId,
        string? tenantId)
    {
        _hub = hub;
        _realtimeLease = realtimeLease;
        _sink = sink;
        _appId = appId;
        _userId = userId;
        _tenantId = tenantId;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _hub.ReleaseClient(_appId, _userId, _tenantId, _sink);
            _realtimeLease.Dispose();
        }
    }
}

public sealed class AppLiveHub : IDisposable
{
    private readonly RealtimeAdmission _admission;
    private readonly AppLiveWatchHub _watchHub;
    private readonly AppRooms _rooms;
    private readonly AppLiveOptions _options;
    private readonly AppLiveRenderLimiter _limiter = new();
    private readonly Lock _clientLock = new();
    private readonly Dictionary<string, int> _appCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<AppLiveClientSink>> _byApp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<AppLiveClientSink>> _byUser = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<AppLiveClientSink>> _byTenant = new(StringComparer.Ordinal);
    private readonly Lock _shareLock = new();
    private readonly Dictionary<AppLiveShareKey, AppLiveSharedGroup> _sharedGroups = new();
    private readonly IDisposable _systemSub;
    private int _disposed;

    internal ErrorSink? Errors { get; init; }

    internal ErrorSink? ErrorsFor(AppManifest manifest) => manifest.Observability?.Errors == false ? null : Errors;

    public AppLiveHub(
        RealtimeAdmission admission,
        AppLiveWatchHub watchHub,
        AppRooms rooms,
        AppLiveOptions options)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(watchHub);
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(options);
        _admission = admission;
        _watchHub = watchHub;
        _rooms = rooms;
        _options = options;
        _systemSub = _watchHub.BindSystemCallbacks(OnAppDeleted, OnUserChanged, OnTenantChanged, OnFeaturesChanged);
    }

    public KeyValuePair<string, int>[] SnapshotAppCounts()
    {
        lock (_clientLock)
        {
            return [.. _appCounts];
        }
    }

    public int ActiveStreamsForApp(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_clientLock)
        {
            return _appCounts.GetValueOrDefault(key.Id);
        }
    }

    public int ActiveSharedGroupCount
    {
        get
        {
            lock (_shareLock)
            {
                return _sharedGroups.Count;
            }
        }
    }

    internal AppLiveRenderLimiter Limiter => _limiter;
    internal RealtimeAdmission Admission => _admission;
    internal AppLiveWatchHub WatchHub => _watchHub;
    internal AppRooms Rooms => _rooms;
    internal AppLiveOptions Options => _options;

    internal AppLiveClientAcquireResult AcquireClient(
        AppEdgeRequest request,
        IReadOnlyList<AppLiveWatchTarget> targets,
        AppLiveClientSink sink)
    {
        var appId = request.Key.Id;
        lock (_clientLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _admission.IsStopping)
            {
                return new RealtimeCapacityExceeded(_admission.Config.MaxSubscribers, RealtimeAdmission.CapacityRetryAfter) { Scope = "node" };
            }

            if (_appCounts.GetValueOrDefault(appId) >= _options.MaxStreamsPerApp)
            {
                return new RealtimeCapacityExceeded(_options.MaxStreamsPerApp, RealtimeAdmission.CapacityRetryAfter) { Scope = "app" };
            }

            _appCounts[appId] = _appCounts.GetValueOrDefault(appId) + 1;
        }

        var identity = BuildIdentity(request, targets);
        return _admission.TryAcquire(identity, sink.Terminate, sink.RequestReauthorization) switch
        {
            RealtimeCapacityExceeded capacity => RejectClient(appId, capacity),
            RealtimeLease lease => TrackClient(appId, request, lease, sink),
        };
    }

    private AppLiveClientAcquireResult RejectClient(string appId, RealtimeCapacityExceeded capacity)
    {
        DecrementAppCount(appId);
        return capacity;
    }

    private AppLiveClientLease TrackClient(string appId, AppEdgeRequest request, RealtimeLease lease, AppLiveClientSink sink)
    {
        var userId = request.User is { Id.Length: > 0 } user ? UserIndexKey(appId, user.Id) : null;
        var tenantId = request.Tenant is { Id.Length: > 0 } tenant ? tenant.Id : null;
        lock (_clientLock)
        {
            AddToIndex(_byApp, appId, sink);
            if (userId is not null)
            {
                AddToIndex(_byUser, userId, sink);
            }

            if (tenantId is not null)
            {
                AddToIndex(_byTenant, tenantId, sink);
            }
        }

        return new AppLiveClientLease(this, lease, sink, appId, userId, tenantId);
    }

    internal AppLiveSharedJoinResult JoinShared(
        AppEdgeRequest request,
        AppLiveSpec spec,
        IReadOnlyList<AppLiveWatchTarget> targets,
        string query,
        byte[] initialFullWire,
        byte[] initialSignalsWire,
        byte[] initialHtmlWire,
        IAppEdgeInvoker invoker,
        AppLiveClientSink sink)
    {
        var shareKey = new AppLiveShareKey(
            request.Key.ProjectId,
            request.Key.Preview is { } preview ? $"{request.Key.Name}/{preview.Id}" : request.Key.Name,
            request.Tenant?.Id ?? string.Empty,
            spec.RenderExport,
            spec.Share!);

        while (true)
        {
            AppLiveSharedGroup? existing;
            lock (_shareLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return new RealtimeCapacityExceeded(_admission.Config.MaxSubscribers, RealtimeAdmission.CapacityRetryAfter) { Scope = "node" };
                }

                if (_sharedGroups.TryGetValue(shareKey, out existing))
                {
                    if (existing.TryAddSubscriber(sink, out var latest))
                    {
                        if (targets.Count > 0)
                        {
                            var attachExisting = existing.Runner.Attach(targets, room: null, guestRoom: null);
                            switch (attachExisting)
                            {
                                case AppLiveAttached:
                                    break;
                                case RealtimeCapacityExceeded capacity:
                                    if (existing.RemoveSubscriber(sink) == 0 && _sharedGroups.TryGetValue(shareKey, out var cur) && ReferenceEquals(cur, existing))
                                    {
                                        _sharedGroups.Remove(shareKey);
                                        existing.Dispose();
                                    }

                                    return capacity;
                                case AppLiveInvalid invalid:
                                    if (existing.RemoveSubscriber(sink) == 0 && _sharedGroups.TryGetValue(shareKey, out var cur2) && ReferenceEquals(cur2, existing))
                                    {
                                        _sharedGroups.Remove(shareKey);
                                        existing.Dispose();
                                    }

                                    return invalid;
                            }
                        }

                        return new AppLiveSharedJoin(existing, Created: false, latest);
                    }

                    continue;
                }
            }

            var candidate = new AppLiveSharedGroup(
                shareKey,
                request.Key,
                spec.RenderExport,
                request.Tenant,
                request.Path,
                query,
                request.Release.Release.Version,
                request.Manifest.Limits.Concurrency,
                spec.State,
                initialFullWire,
                initialSignalsWire,
                initialHtmlWire,
                invoker,
                _watchHub,
                _rooms,
                _limiter,
                _options,
                _admission.Stopping);
            candidate.Runner.Errors = request.Key.Preview is null ? ErrorsFor(request.Manifest) : null;

            var attached = candidate.Runner.Attach(targets, spec.Room, spec.GuestRoom);
            switch (attached)
            {
                case RealtimeCapacityExceeded capacity:
                    candidate.Dispose();
                    return capacity;
                case AppLiveInvalid invalid:
                    candidate.Dispose();
                    return invalid;
                case AppLiveAttached:
                    break;
            }

            lock (_shareLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    candidate.Dispose();
                    return new RealtimeCapacityExceeded(_admission.Config.MaxSubscribers, RealtimeAdmission.CapacityRetryAfter) { Scope = "node" };
                }

                if (_sharedGroups.ContainsKey(shareKey))
                {
                    candidate.Dispose();
                    continue;
                }

                candidate.TryAddSubscriber(sink, out _);
                _sharedGroups[shareKey] = candidate;
                return new AppLiveSharedJoin(candidate, Created: true, LatestFrame: null);
            }
        }
    }

    internal void LeaveShared(AppLiveSharedGroup group, AppLiveClientSink sink)
    {
        var disposeGroup = false;
        lock (_shareLock)
        {
            if (group.RemoveSubscriber(sink) == 0
                && _sharedGroups.TryGetValue(group.ShareKey, out var current)
                && ReferenceEquals(current, group))
            {
                _sharedGroups.Remove(group.ShareKey);
                disposeGroup = true;
            }
        }

        if (disposeGroup)
        {
            group.Dispose();
        }
    }

    internal void ReleaseClient(string appId, string? userKey, string? tenantId, AppLiveClientSink sink)
    {
        lock (_clientLock)
        {
            RemoveFromIndex(_byApp, appId, sink);
            if (userKey is not null)
            {
                RemoveFromIndex(_byUser, userKey, sink);
            }

            if (tenantId is not null)
            {
                RemoveFromIndex(_byTenant, tenantId, sink);
            }

            DecrementAppCountLocked(appId);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _systemSub.Dispose();

        AppLiveSharedGroup[] groups;
        lock (_shareLock)
        {
            groups = [.. _sharedGroups.Values];
            _sharedGroups.Clear();
        }

        for (var i = 0; i < groups.Length; i++)
        {
            groups[i].TerminateAll(RealtimeEventTypes.Shutdown, "server_shutting_down");
            groups[i].Dispose();
        }

        AppLiveClientSink[] sinks;
        lock (_clientLock)
        {
            sinks = [.. _byApp.Values.SelectMany(static set => set)];
        }

        for (var i = 0; i < sinks.Length; i++)
        {
            sinks[i].Terminate(RealtimeEventTypes.Shutdown, "server_shutting_down");
        }
    }

    private void OnAppDeleted(AppKey key)
    {
        var appId = key.Id;
        AppLiveClientSink[] sinks;
        lock (_clientLock)
        {
            sinks = _byApp.TryGetValue(appId, out var set) ? [.. set] : [];
        }

        for (var i = 0; i < sinks.Length; i++)
        {
            sinks[i].Terminate(RealtimeEventTypes.Closed, "app_deleted");
        }

        List<AppLiveSharedGroup>? groups = null;
        lock (_shareLock)
        {
            foreach (var (shareKey, group) in _sharedGroups)
            {
                if (group.AppKey == key)
                {
                    (groups ??= []).Add(group);
                }
            }

            if (groups is not null)
            {
                for (var i = 0; i < groups.Count; i++)
                {
                    _sharedGroups.Remove(groups[i].ShareKey);
                }
            }
        }

        if (groups is not null)
        {
            for (var i = 0; i < groups.Count; i++)
            {
                groups[i].TerminateAll(RealtimeEventTypes.Closed, "app_deleted");
                groups[i].Dispose();
            }
        }
    }

    private void OnUserChanged(string appId, string? userId, bool deleted)
    {
        AppLiveClientSink[] sinks;
        lock (_clientLock)
        {
            if (appId.Length > 0 && userId is { Length: > 0 })
            {
                sinks = _byUser.TryGetValue(UserIndexKey(appId, userId), out var set) ? [.. set] : [];
            }
            else if (appId.Length > 0)
            {
                sinks = _byApp.TryGetValue(appId, out var set) ? [.. set.Where(static s => s.Request.User is not null)] : [];
            }
            else
            {
                sinks = [.. _byUser.Values.SelectMany(static set => set)];
            }
        }

        for (var i = 0; i < sinks.Length; i++)
        {
            if (deleted && appId.Length > 0 && userId is { Length: > 0 })
            {
                sinks[i].Terminate(RealtimeEventTypes.Revoked, "user_deleted");
            }
            else
            {
                sinks[i].RequestReauthorization();
            }
        }
    }

    private void OnTenantChanged(string tenantId, bool deleted)
    {
        AppLiveClientSink[] sinks;
        lock (_clientLock)
        {
            sinks = _byTenant.TryGetValue(tenantId, out var set) ? [.. set] : [];
        }

        for (var i = 0; i < sinks.Length; i++)
        {
            if (deleted)
            {
                sinks[i].Terminate(RealtimeEventTypes.Closed, "tenant_deleted");
            }
            else
            {
                sinks[i].RequestReauthorization();
            }
        }
    }

    private void OnFeaturesChanged()
    {
        AppLiveClientSink[] sinks;
        lock (_clientLock)
        {
            sinks = [.. _byTenant.Values.SelectMany(static set => set)];
        }

        for (var i = 0; i < sinks.Length; i++)
        {
            sinks[i].RequestReauthorization();
        }
    }

    private static RealtimeSubscriberIdentity BuildIdentity(AppEdgeRequest request, IReadOnlyList<AppLiveWatchTarget> targets)
    {
        var watchKeys = new List<string>(1 + targets.Count)
        {
            RealtimeAdmission.WatchKey(SystemStore.ProjectsCol, request.Key.ProjectId),
        };
        HashSet<string>? seenDbs = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var dbId = targets[i].Target.Database.Id;
            if ((seenDbs ??= new HashSet<string>(StringComparer.Ordinal)).Add(dbId))
            {
                watchKeys.Add(RealtimeAdmission.WatchKey(SystemStore.DatabasesCol, dbId));
            }
        }

        string callerKey;
        if (request.User is { Id.Length: > 0 } user)
        {
            callerKey = $"au:{request.Key.Id}:{user.Id}";
        }
        else
        {
            var ip = request.Http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            callerKey = $"anon:{request.Key.Id}:{ip}";
        }

        return new RealtimeSubscriberIdentity(request.Key.ProjectId, callerKey, Dashboard: false)
        {
            WatchKeys = watchKeys,
        };
    }

    private void DecrementAppCount(string appId)
    {
        lock (_clientLock)
        {
            DecrementAppCountLocked(appId);
        }
    }

    private void DecrementAppCountLocked(string appId)
    {
        if (!_appCounts.TryGetValue(appId, out var current))
        {
            return;
        }

        if (current <= 1)
        {
            _appCounts.Remove(appId);
        }
        else
        {
            _appCounts[appId] = current - 1;
        }
    }

    private static string UserIndexKey(string appId, string userId) => string.Concat(appId, "\u001f", userId);

    private static void AddToIndex(Dictionary<string, HashSet<AppLiveClientSink>> index, string key, AppLiveClientSink sink)
    {
        if (!index.TryGetValue(key, out var set))
        {
            set = [];
            index[key] = set;
        }

        set.Add(sink);
    }

    private static void RemoveFromIndex(Dictionary<string, HashSet<AppLiveClientSink>> index, string key, AppLiveClientSink sink)
    {
        if (index.TryGetValue(key, out var set) && set.Remove(sink) && set.Count == 0)
        {
            index.Remove(key);
        }
    }
}
