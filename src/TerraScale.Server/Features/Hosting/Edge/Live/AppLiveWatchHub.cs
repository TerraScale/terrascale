using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal interface IAppLiveWatchReceiver
{
    void OnWatchChange(string bindingName, string collection, string docId, string op);
    void OnWatchOpaque(string bindingName, string collection);
}

internal readonly union AppLiveWatchAttachResult(IDisposable, RealtimeCapacityExceeded);

public sealed partial class AppLiveWatchHub : IDisposable
{
    private const int MaxCachedDocOwners = 4_096;

    private readonly record struct TopicKey(string EngineKey, string Collection);
    private readonly record struct RecentCommit(long TimestampTicks, string DocId, string Op, byte[]? PayloadUtf8);
    private readonly record struct OwnerKey(string DocId, string TenantField);

    private readonly record struct SystemCallbacks(
        Action<AppKey> OnAppDeleted,
        Action<string, string?, bool> OnUserChanged,
        Action<string, bool> OnTenantChanged,
        Action OnFeaturesChanged);

    private readonly ChangeStreamHub _changeStreamHub;
    private readonly AppReleaseCache _releaseCache;
    private readonly TimeProvider _timeProvider;
    private readonly AppLiveOptions _options;
    private readonly ILogger<AppLiveWatchHub> _logger;
    private readonly Lock _topicLock = new();
    private readonly Dictionary<TopicKey, WatchTopic> _topics = new();
    private readonly Lock _recentLock = new();
    private readonly Dictionary<TopicKey, RecentRing> _recent = new();
    private readonly Queue<TopicKey> _recentOrder = new();
    private readonly Dictionary<string, long> _restoredAt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _versions = new(StringComparer.Ordinal);
    private readonly Lock _callbackLock = new();
    private SystemCallbacks[] _systemCallbacks = [];
    private readonly IDisposable _localListener;
    private readonly IDisposable _remoteListener;
    private readonly IDisposable _restoredListener;
    private readonly IDisposable _releaseListener;
    private int _disposed;

    public AppLiveWatchHub(
        DocumentEngine engine,
        ChangeStreamHub changeStreamHub,
        AppReleaseCache releaseCache,
        TimeProvider timeProvider,
        AppLiveOptions options,
        ILogger<AppLiveWatchHub> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(changeStreamHub);
        ArgumentNullException.ThrowIfNull(releaseCache);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _changeStreamHub = changeStreamHub;
        _releaseCache = releaseCache;
        _timeProvider = timeProvider;
        _options = options;
        _logger = logger;
        _localListener = engine.AddLocalCommitListener(OnCommitted);
        _remoteListener = engine.AddRemoteApplyListener(OnCommitted);
        _restoredListener = engine.AddDatabaseRestoredListener(OnRestored);
        _releaseListener = releaseCache.Subscribe(OnReleaseChanged);
    }

    internal IDisposable BindSystemCallbacks(
        Action<AppKey> onAppDeleted,
        Action<string, string?, bool> onUserChanged,
        Action<string, bool> onTenantChanged,
        Action onFeaturesChanged)
    {
        var entry = new SystemCallbacks(onAppDeleted, onUserChanged, onTenantChanged, onFeaturesChanged);
        lock (_callbackLock)
        {
            _systemCallbacks = [.. _systemCallbacks, entry];
        }

        return new CallbackSubscription(this, entry);
    }

    private void UnbindSystemCallbacks(SystemCallbacks entry)
    {
        lock (_callbackLock)
        {
            var index = Array.IndexOf(_systemCallbacks, entry);
            if (index < 0)
            {
                return;
            }

            var next = new SystemCallbacks[_systemCallbacks.Length - 1];
            Array.Copy(_systemCallbacks, 0, next, 0, index);
            Array.Copy(_systemCallbacks, index + 1, next, index, _systemCallbacks.Length - index - 1);
            _systemCallbacks = next;
        }
    }

    private void RaiseAppDeleted(AppKey key)
    {
        var list = Volatile.Read(ref _systemCallbacks);
        for (var i = 0; i < list.Length; i++)
        {
            list[i].OnAppDeleted(key);
        }
    }

    private void RaiseUserChanged(string appId, string? userId, bool deleted)
    {
        var list = Volatile.Read(ref _systemCallbacks);
        for (var i = 0; i < list.Length; i++)
        {
            list[i].OnUserChanged(appId, userId, deleted);
        }
    }

    private void RaiseTenantChanged(string tenantId, bool deleted)
    {
        var list = Volatile.Read(ref _systemCallbacks);
        for (var i = 0; i < list.Length; i++)
        {
            list[i].OnTenantChanged(tenantId, deleted);
        }
    }

    private void RaiseFeaturesChanged()
    {
        var list = Volatile.Read(ref _systemCallbacks);
        for (var i = 0; i < list.Length; i++)
        {
            list[i].OnFeaturesChanged();
        }
    }

    private sealed class CallbackSubscription(AppLiveWatchHub owner, SystemCallbacks entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.UnbindSystemCallbacks(entry);
            }
        }
    }

    internal string GetCurrentVersion(AppKey key, string fallback)
    {
        if (key.Preview is not null)
        {
            return fallback;
        }
        if (_releaseCache.TryGetCached(key, out var cached) && cached is not null)
        {
            return cached.Release.Version;
        }

        return _versions.TryGetValue(key.Id, out var tracked) && tracked.Length > 0 ? tracked : fallback;
    }

    internal AppLiveWatchAttachResult Attach(AppLiveWatchTarget target, IAppLiveWatchReceiver receiver)
    {
        var key = new TopicKey(target.Target.EngineKey, target.Collection);
        lock (_topicLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new RealtimeCapacityExceeded(_changeStreamHub.Config.MaxSubscribers, RealtimeAdmission.CapacityRetryAfter) { Scope = "node" };
            }

            if (!_topics.TryGetValue(key, out var topic))
            {
                var subscribed = _changeStreamHub.SubscribeCollection(key.EngineKey, key.Collection, RealtimeSubscriberIdentity.DashboardFeed);
                var (subscription, capacity) = subscribed switch
                {
                    RealtimeSubscription ok => (Sub: (RealtimeSubscription?)ok, Cap: (RealtimeCapacityExceeded?)null),
                    RealtimeCapacityExceeded err => (null, err),
                };
                if (capacity is { } rejected)
                {
                    return rejected;
                }

                topic = new WatchTopic(this, key, subscription!);
                _topics[key] = topic;
                topic.Start();
            }

            var registration = new WatchRegistration(this, topic, target.BindingName, target.Collection, target.Where, target.RowScope, receiver);
            topic.Add(registration);
            return registration;
        }
    }

    internal List<AppLiveChangeItem>? ReadRecentChanges(
        string engineKey,
        string collection,
        string bindingName,
        long sinceTicks,
        AppRowScope? rowScope,
        FilterNode? where,
        out bool opaque)
    {
        opaque = false;
        var key = new TopicKey(engineKey, collection);
        lock (_recentLock)
        {
            if (_restoredAt.TryGetValue(engineKey, out var restoredTicks) && restoredTicks >= sinceTicks)
            {
                opaque = true;
                return null;
            }

            if (!_recent.TryGetValue(key, out var ring))
            {
                return null;
            }

            if (ring.EvictedThroughTicks >= sinceTicks)
            {
                opaque = true;
                return null;
            }

            List<AppLiveChangeItem>? results = null;
            for (var i = 0; i < ring.Count; i++)
            {
                var index = (ring.Start + i) % ring.Items.Length;
                var item = ring.Items[index];
                if (item.TimestampTicks < sinceTicks)
                {
                    continue;
                }

                if (rowScope is { } scope)
                {
                    if (string.Equals(item.Op, RealtimeEventTypes.Delete, StringComparison.Ordinal))
                    {
                        if (ring.TryGetOwner(item.DocId, scope.TenantField, out var owner))
                        {
                            if (!string.Equals(owner, scope.TenantId, StringComparison.Ordinal))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            opaque = true;
                            continue;
                        }
                    }
                    else if (item.PayloadUtf8 is null || !AppRowScoping.MatchesTenantPayload(scope, item.PayloadUtf8))
                    {
                        continue;
                    }
                }

                if (where is not null && !AppLiveFilter.MatchesChange(where, item.Op, item.PayloadUtf8 ?? ReadOnlyMemory<byte>.Empty))
                {
                    continue;
                }

                (results ??= []).Add(new AppLiveChangeItem(bindingName, collection, item.DocId, item.Op));
            }

            return results;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _localListener.Dispose();
        _remoteListener.Dispose();
        _restoredListener.Dispose();
        _releaseListener.Dispose();

        WatchTopic[] topics;
        lock (_topicLock)
        {
            topics = [.. _topics.Values];
            _topics.Clear();
        }

        for (var i = 0; i < topics.Length; i++)
        {
            topics[i].Dispose();
        }
    }

    private void Detach(WatchRegistration registration)
    {
        WatchTopic? toDispose = null;
        lock (_topicLock)
        {
            if (registration.Topic.Remove(registration) == 0
                && _topics.TryGetValue(registration.Topic.Key, out var current)
                && ReferenceEquals(current, registration.Topic))
            {
                _topics.Remove(registration.Topic.Key);
                toDispose = current;
            }
        }

        toDispose?.Dispose();
    }

    private void OnReleaseChanged(AppReleaseChanged changed)
    {
        if (changed.Version.Length == 0)
        {
            _versions.TryRemove(changed.Key.Id, out _);
            RaiseAppDeleted(changed.Key);
            return;
        }

        _versions[changed.Key.Id] = changed.Version;
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (PlatformStorage.IsIdentityStore(batch.DatabaseKey))
        {
            HandleSystemBatch(batch);
            return;
        }

        var now = _timeProvider.GetTimestamp();
        lock (_recentLock)
        {
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                if (string.Equals(entry.Kind, CommittedOpBatch.CollectionInvalidated, StringComparison.Ordinal))
                {
                    _restoredAt[batch.DatabaseKey] = now;
                    continue;
                }

                if (ChangeStreamHub.MapEventType(entry.Kind) is not { } op || entry.DocId is not { Length: > 0 } docId)
                {
                    continue;
                }

                var key = new TopicKey(batch.DatabaseKey, entry.Collection);
                if (!_recent.TryGetValue(key, out var ring))
                {
                    while (_recent.Count >= _options.MaxTrackedCollections && _recentOrder.TryDequeue(out var oldest))
                    {
                        _recent.Remove(oldest);
                    }

                    ring = new RecentRing(Math.Max(8, _options.MaxRecentCommitsPerCollection));
                    _recent[key] = ring;
                    _recentOrder.Enqueue(key);
                }

                var payloadUtf8 = !string.Equals(op, RealtimeEventTypes.Delete, StringComparison.Ordinal) && !string.IsNullOrEmpty(entry.Payload)
                    ? Encoding.UTF8.GetBytes(entry.Payload)
                    : null;
                ring.Add(new RecentCommit(now, docId, op, payloadUtf8));
                if (payloadUtf8 is not null)
                {
                    ring.RememberTenantFields(docId, payloadUtf8);
                }
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (Volatile.Read(ref _disposed) != 0 || PlatformStorage.IsIdentityStore(restored.DatabaseKey))
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        lock (_recentLock)
        {
            _restoredAt[restored.DatabaseKey] = now;
        }
    }

    private void HandleSystemBatch(CommittedOpBatch batch)
    {
        var featuresTouched = false;
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (string.Equals(entry.Collection, FeatureGateStore.Collection, StringComparison.Ordinal))
            {
                featuresTouched = true;
                continue;
            }

            if (entry.DocId is not { Length: > 0 } docId)
            {
                continue;
            }

            if (string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal)
                && string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                if (TryParseAppKey(docId) is { } key)
                {
                    _versions.TryRemove(key.Id, out _);
                    RaiseAppDeleted(key);
                }

                continue;
            }

            if (string.Equals(entry.Collection, HostingSchema.Users, StringComparison.Ordinal))
            {
                var deleted = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
                var appId = ReadPayloadField(entry.Payload, "app_id");
                var userId = ReadPayloadField(entry.Payload, "user_id");
                if (appId is { Length: > 0 })
                {
                    RaiseUserChanged(appId, userId, deleted);
                }
                else if (deleted)
                {
                    RaiseUserChanged(string.Empty, null, true);
                }

                continue;
            }

            if (string.Equals(entry.Collection, SystemStore.TenantsCol, StringComparison.Ordinal))
            {
                var deleted = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
                RaiseTenantChanged(docId, deleted);
            }
        }

        if (featuresTouched)
        {
            RaiseFeaturesChanged();
        }
    }

    private static AppKey? TryParseAppKey(string docId)
    {
        var sep = docId.IndexOf('_');
        if (sep <= 0 || sep >= docId.Length - 1)
        {
            return null;
        }

        var projectId = docId[..sep];
        var name = docId[(sep + 1)..];
        return AppOrigins.IsValidProjectId(projectId) && AppOrigins.IsValidName(name)
            ? new AppKey(projectId, name)
            : null;
    }

    private static string? ReadPayloadField(string? payload, string field)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty(field, out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? ReadTenantFieldValue(ReadOnlyMemory<byte> payloadUtf8, string field)
    {
        if (payloadUtf8.IsEmpty)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadUtf8);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement data;
            if (root.TryGetProperty("document", out var document) && document.ValueKind == JsonValueKind.Object)
            {
                data = document.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : document;
            }
            else if (root.TryGetProperty("data", out var direct) && direct.ValueKind == JsonValueKind.Object)
            {
                data = direct;
            }
            else
            {
                return null;
            }

            return data.TryGetProperty(field, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
