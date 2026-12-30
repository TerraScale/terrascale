using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using NATS.Net;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority : IHostedService, IDisposable
{
    private const string Hop = "X-TerraScale-Queue-Hop";
    private const string BucketName = "TS_QUEUE_OWNERS";
    private const int MaxConcurrentRewrites = 16;
    private static readonly TimeSpan BucketCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PeerProbeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SwapTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MoveDeadline = TimeSpan.FromSeconds(15);

    private readonly ServerConfig _config;
    private readonly ReplicationConfig _replicationConfig;
    private readonly PeerDiscovery _discovery;
    private readonly PeerHttpClient _peerHttp;
    private readonly ReplicationCoordinator _replication;
    private readonly SystemStore _systemStore;
    private readonly DocumentEngine _engine;
    private readonly RegionProxyClient _proxy;
    private readonly ILogger<QueueAuthority> _logger;
    private readonly TimeProvider _time;
    private readonly INatsConnection? _nats;
    private readonly StrongAuthority _strong;
    private readonly HttpClient _internalHttp;
    private readonly ConcurrentDictionary<string, CachedOwner> _dbOwners = new(StringComparer.Ordinal);
    private readonly BoundedLruCache<string> _dbKeyCache = new(4096);
    private readonly ConcurrentDictionary<string, ActiveOpCounter> _activeOps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RefCountedGate> _moveGates = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _rewriteQueue = new();
    private readonly ConcurrentDictionary<string, byte> _rewriteQueued = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _driveQueue = new();
    private readonly ConcurrentDictionary<string, byte> _driveQueued = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _pendingDeletes = new();
    private readonly SingleFlightCache<string, string?> _ownerLookups;
    private readonly AsyncLocal<string?> _currentDbKey = new();
    private readonly CancellationTokenSource _stopCts = new();
    private readonly IDisposable _deletedSub;

    private INatsKVStore? _owners;
    private CancellationTokenSource _watchRestart = new();
    private string _bucketId = string.Empty;
    private Task? _watchTask;
    private Task? _workerTask;
    private int _disposed;

    internal int Replicas { get; }

    public QueueAuthority(
        ServerConfig config,
        ReplicationConfig replicationConfig,
        PeerDiscovery discovery,
        PeerHttpClient peerHttp,
        ReplicationCoordinator replication,
        SystemStore systemStore,
        DocumentEngine engine,
        RegionProxyClient proxy,
        ILogger<QueueAuthority> logger,
        TimeProvider time,
        StrongAuthority strong,
        INatsConnection? nats = null)
    {
        _config = config;
        _replicationConfig = replicationConfig;
        _discovery = discovery;
        _peerHttp = peerHttp;
        _replication = replication;
        _systemStore = systemStore;
        _engine = engine;
        _proxy = proxy;
        _logger = logger;
        _time = time;
        _nats = nats;
        _strong = strong;
        _internalHttp = InternalPeerHttpFactory.CreateClient();
        _ownerLookups = new(time, TimeSpan.Zero, 0, static _ => false);
        _deletedSub = engine.AddDatabaseDeletedListener(deleted => _pendingDeletes.Enqueue(deleted.DatabaseKey));
        Replicas = config.IsProduction || Environment.GetEnvironmentVariable("TS_NATS_REPLICAS") == "3" ? 3 : 1;
    }

    internal string GetDbKey(string projectId, string databaseId)
    {
        var cacheKey = $"{projectId}\n{databaseId}";
        if (_dbKeyCache.TryGet(cacheKey, out var cached)) { return cached; }
        var hash = QueueOwnerEncoding.DatabaseKeyHash(projectId, databaseId);
        _dbKeyCache.Set(cacheKey, hash);
        return hash;
    }

    internal bool TryIsLocalCached(DatabaseInfo database, out string dbKey)
    {
        dbKey = string.Empty;
        if (database.IsStrong) { return false; }
        if (database.IsPlatform || PlatformIdentity.IsProtectedDatabase(database.ProjectId, database.Name)) { return false; }
        if (!DatabaseRegions.AllowsRegion(database.Regions, _config.Region)) { return false; }
        if (_nats is null) { return !_discovery.IsConfigured; }
        dbKey = GetDbKey(database.ProjectId, database.Id);
        return _dbOwners.TryGetValue(dbKey, out var cached)
            && !cached.Draining
            && QueueOwnerEncoding.IsServing(cached.Payload)
            && string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal);
    }

    internal DbScopeGuard EnterScope(string projectId, string databaseId) => EnterScope(GetDbKey(projectId, databaseId));

    internal DbScopeGuard EnterScope(string dbKey)
    {
        var previous = _currentDbKey.Value;
        _currentDbKey.Value = dbKey;
        return new DbScopeGuard(this, previous);
    }

    internal void RestoreScope(string? previous) => _currentDbKey.Value = previous;

    internal QueueOpHandle EnterOperation()
    {
        if (_nats is null) { return new QueueOpHandle(null, string.Empty, Allowed: true); }
        var dbKey = _currentDbKey.Value;
        if (string.IsNullOrEmpty(dbKey)) { return new QueueOpHandle(null, string.Empty, Allowed: false); }
        if (_strong.FindLocal(dbKey) is { } strong) { return new QueueOpHandle(null, string.Empty, Allowed: strong is { Serving: true, DeliversQueues: true }); }
        ActiveOpCounter counter;
        while (true)
        {
            counter = _activeOps.GetOrAdd(dbKey, static _ => new ActiveOpCounter());
            if (counter.TryEnter()) { break; }
            _activeOps.TryRemove(new KeyValuePair<string, ActiveOpCounter>(dbKey, counter));
        }
        if (!_dbOwners.TryGetValue(dbKey, out var cached)
            || cached.Draining
            || !QueueOwnerEncoding.IsServing(cached.Payload)
            || !string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal))
        {
            ExitOperation(dbKey);
            return new QueueOpHandle(null, string.Empty, Allowed: false);
        }
        return new QueueOpHandle(this, dbKey, Allowed: true);
    }

    internal void ExitOperation(string dbKey)
    {
        if (dbKey.Length > 0 && _activeOps.TryGetValue(dbKey, out var counter) && counter.Exit())
        {
            _activeOps.TryRemove(new KeyValuePair<string, ActiveOpCounter>(dbKey, counter));
        }
    }

    public async ValueTask<bool> IsLocalAsync(DatabaseInfo database, CancellationToken cancellationToken) =>
        DatabaseRegions.AllowsRegion(database.Regions, _config.Region)
        && string.Equals(await OwnerAsync(database, cancellationToken).ConfigureAwait(false), _config.Node, StringComparison.Ordinal);

    internal async ValueTask<string?> OwnerAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (database.IsPlatform || PlatformIdentity.IsProtectedDatabase(database.ProjectId, database.Name)) { return null; }
        if (database.IsStrong) { return await _strong.QueueOwnerNodeAsync(database, cancellationToken).ConfigureAwait(false); }
        var localAllowed = DatabaseRegions.AllowsRegion(database.Regions, _config.Region);
        if (_nats is null) { return !_discovery.IsConfigured && localAllowed ? _config.Node : null; }

        cancellationToken.ThrowIfCancellationRequested();
        var dbKey = GetDbKey(database.ProjectId, database.Id);
        if (_dbOwners.TryGetValue(dbKey, out var cached))
        {
            if (cached.Draining || string.Equals(cached.Payload.State, QueueOwnerStates.Moving, StringComparison.Ordinal))
            {
                if (cached.Draining || string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal)) { EnqueueDrive(dbKey); }
                return null;
            }
            if (string.Equals(cached.Payload.State, QueueOwnerStates.Released, StringComparison.Ordinal))
            {
                if (!string.Equals(cached.Payload.ToNode, _config.Node, StringComparison.Ordinal)) { return null; }
                var driven = await DriveStateAsync(dbKey, cancellationToken).ConfigureAwait(false);
                return driven is { } resolved && QueueOwnerEncoding.IsServing(resolved) ? resolved.Owner : null;
            }
            if (!DatabaseRegions.AllowsRegion(database.Regions, ResolveOwnerRegion(cached.Payload)))
            {
                var moved = await MoveDatabaseAsync(database, requestedToNode: null, dryRun: false, expectedOwner: cached.Payload.Owner, cancellationToken).ConfigureAwait(false);
                return string.Equals(moved.Status, "moved", StringComparison.Ordinal) ? moved.ToNode : null;
            }
            return string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal) || _discovery.Find(cached.Payload.Owner) is not null
                ? cached.Payload.Owner
                : null;
        }

        var lookup = _ownerLookups.GetOrStart(
            dbKey,
            (Authority: this, Database: database, LocalAllowed: localAllowed),
            static (state, key) => state.Authority.ResolveFromBrokerAsync(key, state.Database, state.LocalAllowed));
        return await lookup.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<IResult?> ForwardAsync(HttpContext context, DatabaseInfo database, TransactionRequest? transaction, CancellationToken cancellationToken)
    {
        if (database.IsStrong) { return await ServeStrongAsync(context, database, cancellationToken).ConfigureAwait(false); }
        var dbKey = GetDbKey(database.ProjectId, database.Id);
        var owner = await OwnerAsync(database, cancellationToken).ConfigureAwait(false);
        if (string.Equals(owner, _config.Node, StringComparison.Ordinal) && DatabaseRegions.AllowsRegion(database.Regions, _config.Region))
        {
            if (_nats is not null && (!_dbOwners.TryGetValue(dbKey, out var cached) || cached.Draining || !QueueOwnerEncoding.IsServing(cached.Payload)))
            {
                return UnavailableWithRetry(context);
            }
            context.Features.Set(new LocalQueueOwner(database.ProjectId, database.Id, dbKey, _dbOwners.TryGetValue(dbKey, out var cur) ? cur.Payload.Term : 0));
            return null;
        }
        if (owner is null || string.Equals(owner, _config.Node, StringComparison.Ordinal)
            || _discovery.Find(owner) is not { } peer
            || !DatabaseRegions.AllowsRegion(database.Regions, peer.Region)
            || context.Request.Headers.ContainsKey(Hop))
        {
            return UnavailableWithRetry(context);
        }
        var request = context.Request;
        var body = request.Body;
        var length = request.ContentLength;
        request.Headers[Hop] = "1";
        try
        {
            if (transaction is not null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(transaction, ServerJson.Options);
                request.Body = new MemoryStream(bytes, writable: false);
                request.ContentLength = bytes.Length;
            }
            using var readBudget = _proxy.StartReadBudget(context.Request);
            var result = await _proxy.ForwardAsync(context, peer, database.Regions, readBudget?.Token ?? CancellationToken.None, cancellationToken).ConfigureAwait(false);
            return result switch
            {
                RegionProxied => Results.Empty,
                RegionProxyTransportFailed or RegionProxyTimedOut => UnavailableWithRetry(context),
            };
        }
        finally
        {
            request.Body = body;
            request.ContentLength = length;
            request.Headers.Remove(Hop);
        }
    }

    private async ValueTask<IResult?> ServeStrongAsync(HttpContext context, DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (!_strong.DeliversQueuesHere(database))
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "enqueue_in_home_region",
                $"In a regionally consistent database, a transaction can send queue messages only in the region {StrongAuthority.HomeRegion(database)}. Send the message on its own, or run the transaction there.");
        }

        var owner = await _strong.QueueOwnerNodeAsync(database, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(owner, _config.Node, StringComparison.Ordinal)) { return StrongAuthority.Unavailable(context); }
        context.Features.Set(new LocalQueueOwner(database.ProjectId, database.Id));
        return null;
    }

    internal static IResult UnavailableWithRetry(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "2";
        return Unavailable();
    }

    internal static IResult Unavailable() =>
        RequestAuth.ErrorResult(503, "queue_owner_unavailable", "The database queue owner is unavailable. Retry when it is reachable.");

    internal QueueKnownResponse GetKnownOwner(string dbKey) =>
        _dbOwners.TryGetValue(dbKey, out var cached)
            ? new QueueKnownResponse(cached.Payload)
            : new QueueKnownResponse(null);

    internal void TriggerRefresh(string dbKey)
    {
        if (_nats is not null && dbKey.Length > 0) { EnqueueDrive(dbKey); }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_nats is null) { return Task.CompletedTask; }
        _watchTask = Task.Run(() => RunWatchLoopAsync(_stopCts.Token), CancellationToken.None);
        _workerTask = Task.Run(() => RunBackgroundLoopAsync(_stopCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_nats is null) { return; }
        await _stopCts.CancelAsync().ConfigureAwait(false);
        Task[] tasks = [.. new[] { _watchTask, _workerTask }.Where(static t => t is not null).Select(static t => t!)];
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2), _time, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        _deletedSub.Dispose();
        _stopCts.Cancel();
        _stopCts.Dispose();
        _watchRestart.Dispose();
        _internalHttp.Dispose();
    }

    private void EnqueueRewrite(string dbKey) { if (_rewriteQueued.TryAdd(dbKey, 0)) { _rewriteQueue.Enqueue(dbKey); } }
    private void EnqueueDrive(string dbKey) { if (_driveQueued.TryAdd(dbKey, 0)) { _driveQueue.Enqueue(dbKey); } }
    private void MarkDraining(string dbKey) { if (_dbOwners.TryGetValue(dbKey, out var cur) && !cur.Draining) { _dbOwners.TryUpdate(dbKey, cur with { Draining = true }, cur); } }
    private bool IsMyTurn(QueueOwnerPayload p) =>
        (string.Equals(p.State, QueueOwnerStates.Moving, StringComparison.Ordinal) && string.Equals(p.Owner, _config.Node, StringComparison.Ordinal))
        || (string.Equals(p.State, QueueOwnerStates.Released, StringComparison.Ordinal) && string.Equals(p.ToNode, _config.Node, StringComparison.Ordinal));

    private string ResolveOwnerRegion(QueueOwnerPayload owner) =>
        string.IsNullOrEmpty(owner.Region) ? ResolveNodeRegion(owner.Owner) ?? string.Empty : owner.Region;

    private string? ResolveNodeRegion(string node) =>
        string.Equals(node, _config.Node, StringComparison.Ordinal) ? _config.Region : _discovery.Find(node)?.Region;

    private async Task<(INatsKVStore Store, string BucketId)> EnsureStoreAndBucketAsync(CancellationToken ct)
    {
        var store = Volatile.Read(ref _owners);
        if (store is null)
        {
            var kv = _nats!.CreateKeyValueStoreContext();
            try { store = await kv.CreateStoreAsync(new NatsKVConfig(BucketName) { NumberOfReplicas = Replicas }, ct).ConfigureAwait(false); }
            catch (NatsJSApiException ex) when (ex.Error.Code is 400 or 409) { store = await kv.GetStoreAsync(BucketName, ct).ConfigureAwait(false); }
            Volatile.Write(ref _owners, store);
        }
        return (store, await EnsureBucketIdAsync(store, ct).ConfigureAwait(false));
    }

    private async Task<string> EnsureBucketIdAsync(INatsKVStore store, CancellationToken ct)
    {
        var existing = await store.TryGetEntryAsync<byte[]>(QueueOwnerEncoding.BucketMetaKey, cancellationToken: ct).ConfigureAwait(false);
        string? observed = null;
        if (existing.Success && existing.Value.Value is { } bytes && QueueOwnerEncoding.ParseBucketMeta(bytes) is { } meta)
        {
            observed = meta.BucketId;
        }
        else if (existing.Success || existing.Error is NatsKVKeyNotFoundException or NatsKVKeyDeletedException)
        {
            var fresh = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var payload = QueueOwnerEncoding.Serialize(new QueueBucketMeta(fresh));
            var created = existing.Success
                ? await store.TryUpdateAsync(QueueOwnerEncoding.BucketMetaKey, payload, existing.Value.Revision, cancellationToken: ct).ConfigureAwait(false)
                : await store.TryCreateAsync(QueueOwnerEncoding.BucketMetaKey, payload, cancellationToken: ct).ConfigureAwait(false);
            if (created.Success) { observed = fresh; }
            else
            {
                var raced = await store.TryGetEntryAsync<byte[]>(QueueOwnerEncoding.BucketMetaKey, cancellationToken: ct).ConfigureAwait(false);
                if (raced.Success && raced.Value.Value is { } rb && QueueOwnerEncoding.ParseBucketMeta(rb) is { } winner) { observed = winner.BucketId; }
                else { Volatile.Write(ref _owners, null); throw created.Error; }
            }
        }
        else { throw existing.Error; }

        if (string.IsNullOrEmpty(observed)) { throw new InvalidOperationException("Missing queue owner bucket identity."); }
        var previous = Volatile.Read(ref _bucketId);
        if (!string.Equals(previous, observed, StringComparison.Ordinal))
        {
            SetBucket(observed);
            if (previous.Length > 0)
            {
                LogBucketRecreated(_logger, previous, observed);
                OnBucketChanged(observed);
                RestartWatch();
            }
        }
        return observed;
    }

    private void OnBucketChanged(string newBucketId)
    {
        foreach (var (dbKey, entry) in _dbOwners)
        {
            _dbOwners.TryUpdate(dbKey, entry with { Revision = 0, BucketId = newBucketId }, entry);
            if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal)) { EnqueueRewrite(dbKey); }
        }
    }

    private async Task RewriteOwnedEntryAsync(INatsKVStore store, string dbKey, string bucketId, CancellationToken ct)
    {
        if (!_dbOwners.TryGetValue(dbKey, out var known) || !string.Equals(known.Payload.Owner, _config.Node, StringComparison.Ordinal)) { return; }
        var desired = known.Payload with { BucketId = bucketId };
        var desiredRank = QueueOwnerEncoding.StateRank(desired.State);
        var bytes = QueueOwnerEncoding.Serialize(desired);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var created = await store.TryCreateAsync(dbKey, bytes, cancellationToken: ct).ConfigureAwait(false);
            if (created.Success) { ApplyOwner(dbKey, desired, created.Value, bucketId, fromNatsRead: true); return; }
            var reread = await store.TryGetEntryAsync<byte[]>(dbKey, cancellationToken: ct).ConfigureAwait(false);
            if (!reread.Success)
            {
                if (reread.Error is NatsKVKeyNotFoundException or NatsKVKeyDeletedException) { continue; }
                throw reread.Error;
            }
            var entry = reread.Value;
            var existing = entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge || entry.Value is not { } eb
                ? null
                : QueueOwnerEncoding.ParseOwner(eb, ResolveNodeRegion);
            if (existing is null || desired.Term > existing.Term || (desired.Term == existing.Term && desiredRank > QueueOwnerEncoding.StateRank(existing.State)))
            {
                var updated = await store.TryUpdateAsync(dbKey, bytes, entry.Revision, cancellationToken: ct).ConfigureAwait(false);
                if (updated.Success) { ApplyOwner(dbKey, desired, updated.Value, bucketId, fromNatsRead: true); return; }
                continue;
            }
            var entryBucket = string.IsNullOrEmpty(existing.BucketId) ? bucketId : existing.BucketId;
            ApplyOwner(dbKey, existing with { BucketId = entryBucket }, entry.Revision, entryBucket, fromNatsRead: true);
            if (!string.Equals(existing.Owner, _config.Node, StringComparison.Ordinal)) { LogRewriteConflict(_logger, dbKey, existing.Owner, existing.Term); }
            return;
        }
    }

    internal event Action? OwnerChanged;

    private void ApplyOwner(string dbKey, QueueOwnerPayload payload, ulong revision, string bucketId, bool fromNatsRead = false)
    {
        var activeBucket = Volatile.Read(ref _bucketId);
        if (activeBucket.Length > 0 && bucketId.Length > 0 && !string.Equals(bucketId, activeBucket, StringComparison.Ordinal)) { return; }
        _dbOwners.AddOrUpdate(
            dbKey,
            static (_, s) => new CachedOwner(s.Payload, s.Revision, s.BucketId, Draining: false),
            static (_, existing, s) =>
            {
                if (!string.Equals(existing.BucketId, s.BucketId, StringComparison.Ordinal))
                {
                    if (s.Payload.Term < existing.Payload.Term) { return existing; }
                    if (s.Payload.Term == existing.Payload.Term && QueueOwnerEncoding.StateRank(s.Payload.State) < QueueOwnerEncoding.StateRank(existing.Payload.State)) { return existing; }
                    return new CachedOwner(s.Payload, s.Revision, s.BucketId, Draining: s.FromNatsRead ? false : existing.Draining);
                }
                if (s.Payload.Term < existing.Payload.Term) { return existing; }
                if (s.Payload.Term == existing.Payload.Term && existing.Revision != 0)
                {
                    if (s.Revision < existing.Revision) { return existing; }
                    if (s.Revision == existing.Revision)
                    {
                        return s.FromNatsRead && existing.Draining ? new CachedOwner(s.Payload, s.Revision, s.BucketId, Draining: false) : existing;
                    }
                }
                return new CachedOwner(s.Payload, s.Revision, s.BucketId, Draining: false);
            },
            (Payload: payload, Revision: revision, BucketId: bucketId, FromNatsRead: fromNatsRead));
        if (payload.Owner == _config.Node && QueueOwnerEncoding.IsServing(payload)) { OwnerChanged?.Invoke(); }
    }

    private async Task ProcessPendingDeletesAsync(CancellationToken ct)
    {
        while (_pendingDeletes.TryDequeue(out var engineKey))
        {
            foreach (var (dbKey, entry) in _dbOwners)
            {
                if (entry.Payload.ProjectId is not { Length: > 0 } pid || entry.Payload.DatabaseName is not { Length: > 0 } name) { continue; }
                if (!string.Equals(SystemStore.ResolveEngineKey(pid, name), engineKey, StringComparison.Ordinal)) { continue; }
                var lookup = await _systemStore.GetDatabaseByNameAsync(pid, name, ct).ConfigureAwait(false);
                if (lookup is SystemStorageError || (lookup is DatabaseInfo live && string.Equals(live.Id, entry.Payload.DatabaseId, StringComparison.Ordinal))) { continue; }
                _dbOwners.TryRemove(new KeyValuePair<string, CachedOwner>(dbKey, entry));
                try
                {
                    using var limit = new CancellationTokenSource(LookupTimeout, _time);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                    var (store, _) = await EnsureStoreAndBucketAsync(linked.Token).ConfigureAwait(false);
                    await store.PurgeAsync(dbKey, cancellationToken: linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException) { }
            }
        }
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        var lastCheck = _time.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingDeletesAsync(ct).ConfigureAwait(false);
                var drives = DequeueBatch(_driveQueue, _driveQueued, MaxConcurrentRewrites);
                if (drives.Count > 0) { await Task.WhenAll(drives.Select(k => DriveQuietlyAsync(k, ct))).ConfigureAwait(false); }

                if (_time.GetElapsedTime(lastCheck) >= BucketCheckInterval || !_rewriteQueue.IsEmpty)
                {
                    lastCheck = _time.GetTimestamp();
                    using var limitTimer = new CancellationTokenSource(PeerProbeTimeout, _time);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, limitTimer.Token);
                    var (store, bucketId) = await EnsureStoreAndBucketAsync(limit.Token).ConfigureAwait(false);
                    foreach (var (dbKey, entry) in _dbOwners)
                    {
                        if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal) && (entry.Revision == 0 || !string.Equals(entry.BucketId, bucketId, StringComparison.Ordinal)))
                        {
                            EnqueueRewrite(dbKey);
                        }
                        else if (IsMyTurn(entry.Payload)) { EnqueueDrive(dbKey); }
                    }
                    var rewrites = DequeueBatch(_rewriteQueue, _rewriteQueued, MaxConcurrentRewrites);
                    if (rewrites.Count > 0) { await Task.WhenAll(rewrites.Select(k => RewriteOwnedEntryAsync(store, k, bucketId, limit.Token))).ConfigureAwait(false); }
                    await SettleBucketAsync(bucketId, ct).ConfigureAwait(false);
                }
                if (_rewriteQueue.IsEmpty && _driveQueue.IsEmpty && _pendingDeletes.IsEmpty)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), _time, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException)
            {
                Volatile.Write(ref _owners, null);
                LogWatchRestarted(_logger, ex.GetType().Name);
            }
        }
    }

    private static List<string> DequeueBatch(ConcurrentQueue<string> queue, ConcurrentDictionary<string, byte> set, int max)
    {
        var batch = new List<string>();
        while (batch.Count < max && queue.TryDequeue(out var key)) { set.TryRemove(key, out _); batch.Add(key); }
        return batch;
    }

    private async Task DriveQuietlyAsync(string dbKey, CancellationToken ct)
    {
        try { await DriveStateAsync(dbKey, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is NatsException or TimeoutException or IOException or OperationCanceledException) { }
    }

    private async Task RunWatchLoopAsync(CancellationToken ct)
    {
        var backoffMs = 100;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (store, bucketId) = await EnsureStoreAndBucketAsync(ct).ConfigureAwait(false);
                backoffMs = 100;
                using var watching = CancellationTokenSource.CreateLinkedTokenSource(ct, Volatile.Read(ref _watchRestart).Token);
                await foreach (var entry in store.WatchAsync<byte[]>(">", opts: new NatsKVWatchOpts { IncludeHistory = false, UpdatesOnly = false }, cancellationToken: watching.Token).ConfigureAwait(false))
                {
                    if (string.Equals(entry.Key, QueueOwnerEncoding.BucketMetaKey, StringComparison.Ordinal))
                    {
                        if (entry.Operation == NatsKVOperation.Put && entry.Value is { } mb && QueueOwnerEncoding.ParseBucketMeta(mb) is { } meta)
                        {
                            var prev = Volatile.Read(ref _bucketId);
                            if (!string.Equals(prev, meta.BucketId, StringComparison.Ordinal))
                            {
                                SetBucket(meta.BucketId);
                                if (prev.Length > 0) { OnBucketChanged(meta.BucketId); }
                            }
                            bucketId = meta.BucketId;
                        }
                        continue;
                    }
                    if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge) { _dbOwners.TryRemove(entry.Key, out _); continue; }
                    if (entry.Value is { } bytes && QueueOwnerEncoding.ParseOwner(bytes, ResolveNodeRegion) is { } owner)
                    {
                        var entryBucket = string.IsNullOrEmpty(owner.BucketId) ? bucketId : owner.BucketId;
                        ApplyOwner(entry.Key, owner with { BucketId = entryBucket }, entry.Revision, entryBucket, fromNatsRead: true);
                        if (_dbOwners.TryGetValue(entry.Key, out var kept)
                            && string.Equals(kept.Payload.Owner, _config.Node, StringComparison.Ordinal)
                            && (kept.Payload.Term > owner.Term || (kept.Payload.Term == owner.Term && QueueOwnerEncoding.StateRank(kept.Payload.State) > QueueOwnerEncoding.StateRank(owner.State))))
                        {
                            EnqueueRewrite(entry.Key);
                        }
                        else if (IsMyTurn(owner))
                        {
                            EnqueueDrive(entry.Key);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException)
            {
                Volatile.Write(ref _owners, null);
                LogWatchRestarted(_logger, ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(backoffMs), _time, ct).ConfigureAwait(false); backoffMs = Math.Min(backoffMs * 2, 2000); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    private sealed record CachedOwner(QueueOwnerPayload Payload, ulong Revision, string BucketId, bool Draining);

    private sealed class ActiveOpCounter
    {
        private readonly Lock _gate = new();
        private int _count;
        private bool _retired;
        private TaskCompletionSource? _drained;

        public bool TryEnter() { lock (_gate) { if (_retired) { return false; } _count++; return true; } }
        public bool Exit()
        {
            TaskCompletionSource? fire = null;
            var empty = false;
            lock (_gate) { _count--; if (_count == 0) { _retired = true; empty = true; fire = _drained; _drained = null; } }
            fire?.TrySetResult();
            return empty;
        }
        public Task? WaitDrained() { lock (_gate) { return _count == 0 ? null : (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task; } }
    }

    private sealed class RefCountedGate : IDisposable
    {
        private readonly Lock _lock = new();
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        private int _refs;
        private bool _retired;

        public bool TryAddRef() { lock (_lock) { if (_retired) { return false; } _refs++; return true; } }
        public bool ReleaseRef() { lock (_lock) { _refs--; if (_refs == 0) { _retired = true; return true; } return false; } }
        public void Dispose() => Semaphore.Dispose();
    }

    [LoggerMessage(7401, LogLevel.Warning, "Queue coordination unavailable ({ErrorKind})")]
    private static partial void LogUnavailable(ILogger logger, string errorKind);

    [LoggerMessage(7405, LogLevel.Warning, "Queue owner watch restarted ({ErrorKind})")]
    private static partial void LogWatchRestarted(ILogger logger, string errorKind);

    [LoggerMessage(7411, LogLevel.Warning, "Queue owner bucket identity changed from {PreviousBucket} to {NextBucket}; rewriting owned entries")]
    private static partial void LogBucketRecreated(ILogger logger, string previousBucket, string nextBucket);

    [LoggerMessage(7412, LogLevel.Warning, "Queue owner rewrite kept higher/existing entry for {DatabaseKey}; owner={Owner} term={Term}")]
    private static partial void LogRewriteConflict(ILogger logger, string databaseKey, string owner, long term);
}
