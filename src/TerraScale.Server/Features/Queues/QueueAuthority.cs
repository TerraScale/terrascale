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

public sealed partial class QueueAuthority : IHostedLifecycleService, IDisposable
{
    internal const int CurrentLeaseVersion = QueueOwnerEncoding.CurrentLeaseVersion;
    private const string Hop = "X-TerraScale-Queue-Hop";
    private const string BucketName = "TS_QUEUE_OWNERS";
    private const int MaxConcurrentRewrites = 64;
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
    private readonly IHostApplicationLifetime _lifetime;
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
    private readonly SingleFlightCache<string, OwnerLookup> _ownerLookups;
    private readonly AsyncLocal<string?> _currentDbKey = new();
    private readonly CancellationTokenSource _stopCts = new();
    private readonly IDisposable _deletedSub;
    private readonly long _startedAt;

    private INatsKVStore? _owners;
    private CancellationTokenSource _watchRestart = new();
    private CancellationTokenRegistration _stoppingReg;
    private string _bucketId = string.Empty;
    private Task? _watchTask;
    private Task? _workerTask;
    private Task? _leaseTask;
    private Task? _failoverTask;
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
        IHostApplicationLifetime lifetime,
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
        _lifetime = lifetime;
        _nats = nats;
        _strong = strong;
        _startedAt = time.GetTimestamp();
        _leaseId = NewLeaseId();
        _internalHttp = InternalPeerHttpFactory.CreateClient();
        _ownerLookups = new(time, TimeSpan.Zero, 0, static _ => false);
        _deletedSub = engine.AddDatabaseDeletedListener(deleted => _pendingDeletes.Enqueue(deleted.DatabaseKey));
        Replicas = config.IsProduction || Environment.GetEnvironmentVariable("TS_NATS_REPLICAS") == "3" ? 3 : 1;
        LoadFencedLeases();
        _engine.SetQueueCommitGuard(IsQueueCommitAllowed);
        _replication.WhenPeerQueueLeaseVersionSeen(RecordPeerLeaseVersion);
    }

    internal string GetDbKey(string projectId, string databaseId)
    {
        var cacheKey = $"{projectId}\n{databaseId}";
        if (_dbKeyCache.TryGet(cacheKey, out var cached)) { return cached; }
        var hash = QueueOwnerEncoding.DatabaseKeyHash(projectId, databaseId);
        _dbKeyCache.Set(cacheKey, hash);
        return hash;
    }

    internal bool TryIsLocalCached(DatabaseInfo database, out string dbKey) =>
        TryIsLocalCached(database, out dbKey, out _);

    internal bool TryIsLocalCached(DatabaseInfo database, out string dbKey, out long leaseGeneration)
    {
        dbKey = string.Empty;
        leaseGeneration = 0;
        if (database.IsStrong) { return false; }
        if (database.IsPlatform || PlatformIdentity.IsProtectedDatabase(database.ProjectId, database.Name)) { return false; }
        if (!DatabaseRegions.AllowsRegion(database.Regions, _config.Region)) { return false; }
        if (_nats is null) { return !_discovery.IsConfigured && Volatile.Read(ref _stopping) == 0; }
        if (!TakesQueues || !HasCommitLease(out var activeGen)) { return false; }
        dbKey = GetDbKey(database.ProjectId, database.Id);
        if (!_dbOwners.TryGetValue(dbKey, out var cached)
            || cached.Draining
            || !QueueOwnerEncoding.IsServing(cached.Payload)
            || !string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal)
            || cached.LocalLeaseGeneration != activeGen)
        {
            return false;
        }
        if (!HasCommitLease(out var confirmedGen) || confirmedGen != activeGen) { return false; }
        leaseGeneration = activeGen;
        return true;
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
        if (_nats is null)
        {
            return !_discovery.IsConfigured && Volatile.Read(ref _stopping) == 0
                ? new QueueOpHandle(null, string.Empty, 0, 0, Allowed: true)
                : new QueueOpHandle(null, string.Empty, 0, 0, Allowed: false);
        }
        var dbKey = _currentDbKey.Value;
        if (string.IsNullOrEmpty(dbKey) || Volatile.Read(ref _stopping) != 0)
        {
            return new QueueOpHandle(null, string.Empty, 0, 0, Allowed: false);
        }
        if (_strong.FindLocal(dbKey) is { } strong)
        {
            return strong is { Serving: true, DeliversQueues: true }
                ? new QueueOpHandle(null, string.Empty, 0, 0, Allowed: true)
                : new QueueOpHandle(null, string.Empty, 0, 0, Allowed: false);
        }
        ActiveOpCounter counter;
        while (true)
        {
            counter = _activeOps.GetOrAdd(dbKey, static _ => new ActiveOpCounter());
            if (counter.TryEnter()) { break; }
            _activeOps.TryRemove(new KeyValuePair<string, ActiveOpCounter>(dbKey, counter));
        }
        if (!IsDbOwnedWithActiveLease(dbKey, out var gen, out var term, requireNotDraining: true))
        {
            ExitOperation(dbKey);
            return new QueueOpHandle(null, string.Empty, 0, 0, Allowed: false);
        }
        return new QueueOpHandle(this, dbKey, gen, term, Allowed: true);
    }

    internal bool IsOperationStillValid(string dbKey, long expectedGen, long expectedTerm)
    {
        if (_nats is null) { return !_discovery.IsConfigured; }
        if (dbKey.Length == 0 || Volatile.Read(ref _stopping) != 0) { return false; }
        if (_strong.FindLocal(dbKey) is { } strong) { return strong is { Serving: true, DeliversQueues: true }; }
        return IsDbOwnedWithActiveLease(dbKey, out var actualGen, out var actualTerm, requireNotDraining: false)
            && actualGen == expectedGen
            && actualTerm == expectedTerm;
    }

    private bool IsQueueCommitAllowed(string databaseKey)
    {
        _ = databaseKey;
        if (_nats is null) { return !_discovery.IsConfigured; }
        var dbKey = _currentDbKey.Value;
        if (string.IsNullOrEmpty(dbKey) || Volatile.Read(ref _stopping) != 0) { return false; }
        if (_strong.FindLocal(dbKey) is { } strong) { return strong is { Serving: true, DeliversQueues: true }; }
        return IsDbOwnedWithActiveLease(dbKey, out _, out _, requireNotDraining: false);
    }

    private bool IsDbOwnedWithActiveLease(string dbKey, out long leaseGen, out long term, bool requireNotDraining)
    {
        leaseGen = 0;
        term = 0;
        if (!HasCommitLease(out var activeGen)) { return false; }
        if (!_dbOwners.TryGetValue(dbKey, out var cached)
            || (requireNotDraining && cached.Draining)
            || !QueueOwnerEncoding.IsServing(cached.Payload)
            || !string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal)
            || cached.LocalLeaseGeneration != activeGen)
        {
            return false;
        }
        if (!HasCommitLease(out var confirmedGen) || confirmedGen != activeGen) { return false; }
        leaseGen = activeGen;
        term = cached.Payload.Term;
        return true;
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

    internal async ValueTask<string?> OwnerAsync(DatabaseInfo database, CancellationToken cancellationToken) =>
        (await OwnerResolutionAsync(database, allowAbsent: false, cancellationToken).ConfigureAwait(false)).Owner;

    private async ValueTask<OwnerLookup> OwnerResolutionAsync(DatabaseInfo database, bool allowAbsent, CancellationToken cancellationToken)
    {
        if (database.IsPlatform || PlatformIdentity.IsProtectedDatabase(database.ProjectId, database.Name)) { return new OwnerLookup(null, false); }
        if (database.IsStrong) { return new OwnerLookup(await _strong.QueueOwnerNodeAsync(database, cancellationToken).ConfigureAwait(false), false); }
        var localAllowed = DatabaseRegions.AllowsRegion(database.Regions, _config.Region);
        if (_nats is null) { return new OwnerLookup(!_discovery.IsConfigured && localAllowed && Volatile.Read(ref _stopping) == 0 ? _config.Node : null, false); }

        cancellationToken.ThrowIfCancellationRequested();
        var dbKey = GetDbKey(database.ProjectId, database.Id);
        if (_dbOwners.TryGetValue(dbKey, out var cached))
        {
            if (cached.Draining || string.Equals(cached.Payload.State, QueueOwnerStates.Moving, StringComparison.Ordinal))
            {
                if (cached.Draining || string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal)) { EnqueueDrive(dbKey); }
                return new OwnerLookup(null, false);
            }
            if (string.Equals(cached.Payload.State, QueueOwnerStates.Released, StringComparison.Ordinal))
            {
                if (!string.Equals(cached.Payload.ToNode, _config.Node, StringComparison.Ordinal)) { return new OwnerLookup(null, false); }
                var driven = await DriveStateAsync(dbKey, cancellationToken).ConfigureAwait(false);
                return new OwnerLookup(driven is { } drivenOwner && QueueOwnerEncoding.IsServing(drivenOwner) ? drivenOwner.Owner : null, false);
            }
            if (!DatabaseRegions.AllowsRegion(database.Regions, ResolveOwnerRegion(cached.Payload)))
            {
                var moved = await MoveDatabaseAsync(database, requestedToNode: null, dryRun: false, expectedOwner: cached.Payload.Owner, cancellationToken).ConfigureAwait(false);
                return new OwnerLookup(string.Equals(moved.Status, "moved", StringComparison.Ordinal) ? moved.ToNode : null, false);
            }
            if (string.Equals(cached.Payload.Owner, _config.Node, StringComparison.Ordinal))
            {
                if (HasCommitLease(out var activeGen) && cached.LocalLeaseGeneration == activeGen && Volatile.Read(ref _stopping) == 0)
                {
                    return new OwnerLookup(_config.Node, false);
                }
            }
            else if (_discovery.Find(cached.Payload.Owner) is not null && (!IsNodeLeaseExpired(cached.Payload.Owner, TakeoverWait) || HasActiveHttpGrant(cached.Payload.Owner)))
            {
                return new OwnerLookup(cached.Payload.Owner, false);
            }
        }

        if (Volatile.Read(ref _stopping) != 0)
        {
            return new OwnerLookup(_dbOwners.TryGetValue(dbKey, out var exiting)
                && QueueOwnerEncoding.IsServing(exiting.Payload)
                && !string.Equals(exiting.Payload.Owner, _config.Node, StringComparison.Ordinal)
                && _discovery.Find(exiting.Payload.Owner) is not null
                    ? exiting.Payload.Owner
                    : null, false);
        }

        var broker = allowAbsent
            ? await ResolveFromBrokerAsync(dbKey, database, localAllowed, allowAbsent: true).ConfigureAwait(false)
            : await _ownerLookups.GetOrStart(
                dbKey,
                (Authority: this, Database: database, LocalAllowed: localAllowed),
                static (state, key) => state.Authority.ResolveFromBrokerAsync(key, state.Database, state.LocalAllowed, allowAbsent: false)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (broker.Absent) { return broker; }
        var owner = broker.Owner;
        if (owner is null && _dbOwners.TryGetValue(dbKey, out var fallback)
            && !fallback.Draining
            && QueueOwnerEncoding.IsServing(fallback.Payload)
            && DatabaseRegions.AllowsRegion(database.Regions, ResolveOwnerRegion(fallback.Payload)))
        {
            if (string.Equals(fallback.Payload.Owner, _config.Node, StringComparison.Ordinal))
            {
                if (HasCommitLease(out var gen) && fallback.LocalLeaseGeneration == gen && Volatile.Read(ref _stopping) == 0)
                {
                    return new OwnerLookup(_config.Node, false);
                }
            }
            else if (_discovery.Find(fallback.Payload.Owner) is not null)
            {
                return new OwnerLookup(fallback.Payload.Owner, false);
            }
        }
        return new OwnerLookup(owner, false);
    }

    internal async ValueTask<IResult?> ForwardAsync(HttpContext context, DatabaseInfo database, TransactionRequest? transaction, CancellationToken cancellationToken, bool readOnlyQueue = false)
    {
        if (database.IsStrong) { return await ServeStrongAsync(context, database, cancellationToken).ConfigureAwait(false); }
        var dbKey = GetDbKey(database.ProjectId, database.Id);
        var changes = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
        var (lookup, waited) = await ResolveOwnerAsync(database, changes, readOnlyQueue, cancellationToken).ConfigureAwait(false);
        var owner = lookup.Owner;
        if (lookup.Absent && readOnlyQueue)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
            context.Features.Set(new LocalQueueOwner(database.ProjectId, database.Id, dbKey));
            return null;
        }
        if (string.Equals(owner, _config.Node, StringComparison.Ordinal) && DatabaseRegions.AllowsRegion(database.Regions, _config.Region))
        {
            if (_nats is not null && !IsDbOwnedWithActiveLease(dbKey, out var activeGen, out var term, requireNotDraining: true))
            {
                return NothingStored(context, database, waited);
            }
            var (curTerm, curGen) = _nats is not null && _dbOwners.TryGetValue(dbKey, out var cur) ? (cur.Payload.Term, cur.LocalLeaseGeneration) : (0L, 0L);
            context.Features.Set(new LocalQueueOwner(database.ProjectId, database.Id, dbKey, curTerm, curGen));
            NoteUse(context, dbKey);
            return null;
        }
        var hop = context.Request.Headers[Hop].ToString();
        if (owner is null || string.Equals(owner, _config.Node, StringComparison.Ordinal)
            || _discovery.Find(owner) is not { } peer
            || !DatabaseRegions.AllowsRegion(database.Regions, peer.Region)
            || !MayPassOn(hop, dbKey))
        {
            return NothingStored(context, database, waited);
        }
        var request = context.Request;
        var body = request.Body;
        var length = request.ContentLength;
        request.Headers[Hop] = hop.Length == 0 ? FirstHop : SecondHop;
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
                RegionProxyTransportFailed { Connected: false } when RegionProxyClient.HasRequestBody(request) => NothingStored(context, database, waited),
                RegionProxyTransportFailed or RegionProxyTimedOut => UnavailableWithRetry(context, database),
            };
        }
        finally
        {
            request.Body = body;
            request.ContentLength = length;
            if (hop.Length == 0) { request.Headers.Remove(Hop); }
            else { request.Headers[Hop] = hop; }
        }
    }

    private async ValueTask<IResult?> ServeStrongAsync(HttpContext context, DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (!_strong.DeliversQueuesHere(database))
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "enqueue_in_home_region",
                $"In a regionally consistent database, a transaction can send or acknowledge queue messages only in the region {StrongAuthority.HomeRegion(database)}. Use the queue on its own, or run the transaction there.");
        }

        var owner = await _strong.QueueOwnerNodeAsync(database, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(owner, _config.Node, StringComparison.Ordinal)) { return StrongAuthority.Unavailable(context); }
        context.Features.Set(new LocalQueueOwner(database.ProjectId, database.Id));
        return null;
    }

    internal bool IsSingleServerDatabase(DatabaseInfo database)
    {
        var servers = DatabaseRegions.AllowsRegion(database.Regions, _config.Region) ? 1 : 0;
        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (DatabaseRegions.AllowsRegion(database.Regions, peers[i].Region) && ++servers > 1)
            {
                return false;
            }
        }
        return true;
    }

    internal IResult UnavailableWithRetry(HttpContext context, DatabaseInfo? database = null)
    {
        context.Response.Headers.RetryAfter = "2";
        return database is not null && IsSingleServerDatabase(database)
            ? RequestAuth.ErrorResult(503, "queue_owner_unavailable", "The database queue owner is unavailable and this database lives on a single server, so its queues cannot move. Retry when it is reachable.")
            : Unavailable();
    }

    internal static IResult Unavailable() =>
        RequestAuth.ErrorResult(503, "queue_owner_unavailable", DocumentEngine.QueueOwnerUnavailableDetail);

    internal QueueKnownResponse GetKnownOwner(string dbKey) =>
        _dbOwners.TryGetValue(dbKey, out var cached)
            ? new QueueKnownResponse(cached.Payload)
            : new QueueKnownResponse(null);

    internal void TriggerRefresh(string dbKey)
    {
        if (_nats is not null && dbKey.Length > 0) { EnqueueDrive(dbKey); }
    }

    internal void TriggerRefreshBatch(IReadOnlyList<string> keys)
    {
        if (_nats is null) { return; }
        for (var i = 0; i < keys.Count; i++)
        {
            if (keys[i] is { Length: > 0 } key) { EnqueueDrive(key); }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_nats is null)
        {
            TrySignalReady();
            return Task.CompletedTask;
        }
        _stoppingReg = _lifetime.ApplicationStopping.Register(static state => ((QueueAuthority)state!).StartPlannedHandover(), this);
        _watchTask = Task.Run(() => RunWatchLoopAsync(_stopCts.Token), CancellationToken.None);
        _workerTask = Task.Run(() => RunBackgroundLoopAsync(_stopCts.Token), CancellationToken.None);
        _leaseTask = Task.Run(() => RunLeaseLoopAsync(_stopCts.Token), CancellationToken.None);
        if (_followWindow > TimeSpan.Zero) { _followTask = Task.Run(() => RunFollowLoopAsync(_stopCts.Token), CancellationToken.None); }
        TrySignalReady();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_nats is null) { return; }
        var handover = StartPlannedHandover();
        try { await handover.WaitAsync(HandoverDeadline, _time, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        Interlocked.Exchange(ref _stopping, 1);
        ExpireLease(Volatile.Read(ref _leaseGeneration));
        await _stopCts.CancelAsync().ConfigureAwait(false);
        Task[] tasks = [.. new[] { _watchTask, _workerTask, _leaseTask, _failoverTask, _followTask }.Where(static t => t is not null).Select(static t => t!)];
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2), _time, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        _stoppingReg.Dispose();
        _deletedSub.Dispose();
        _stopCts.Cancel();
        _stopCts.Dispose();
        _watchRestart.Dispose();
        _internalHttp.Dispose();
    }

    private void EnqueueRewrite(string dbKey) { if (_rewriteQueued.TryAdd(dbKey, 0)) { _rewriteQueue.Enqueue(dbKey); } }
    private void EnqueueDrive(string dbKey) { if (_driveQueued.TryAdd(dbKey, 0)) { _driveQueue.Enqueue(dbKey); } }
    private void MarkDraining(string dbKey)
    {
        if (_dbOwners.TryGetValue(dbKey, out var cur) && (!cur.Draining || cur.LocalLeaseGeneration != 0))
        {
            _dbOwners.TryUpdate(dbKey, WithTimes(cur, cur with { Draining = true, LocalLeaseGeneration = 0 }), cur);
        }
    }

    private bool IsMyTurn(QueueOwnerPayload p) =>
        (string.Equals(p.State, QueueOwnerStates.Moving, StringComparison.Ordinal) && string.Equals(p.Owner, _config.Node, StringComparison.Ordinal))
        || (string.Equals(p.State, QueueOwnerStates.Released, StringComparison.Ordinal) && string.Equals(p.ToNode, _config.Node, StringComparison.Ordinal));

    private string ResolveOwnerRegion(QueueOwnerPayload owner) =>
        string.IsNullOrEmpty(owner.Region) ? ResolveNodeRegion(owner.Owner) ?? string.Empty : owner.Region;

    private string? ResolveNodeRegion(string node) =>
        string.Equals(node, _config.Node, StringComparison.Ordinal) ? _config.Region : _discovery.Find(node)?.Region;

    internal event Action? OwnerChanged;

    private void ApplyOwner(string dbKey, QueueOwnerPayload payload, ulong revision, string bucketId, bool fromNatsDirect = false)
    {
        var activeBucket = Volatile.Read(ref _bucketId);
        if (activeBucket.Length > 0 && bucketId.Length > 0 && !string.Equals(bucketId, activeBucket, StringComparison.Ordinal)) { return; }
        var isSelfServing = string.Equals(payload.Owner, _config.Node, StringComparison.Ordinal)
            && QueueOwnerEncoding.IsServing(payload)
            && Volatile.Read(ref _stopping) == 0;
        var hasLease = isSelfServing && HasCommitLease(out _);
        var allowLocal = isSelfServing && hasLease && string.Equals(payload.LeaseId, _leaseId, StringComparison.Ordinal);
        var stampedGen = allowLocal && HasCommitLease(out var confirmedGen) ? confirmedGen : 0L;

        var change = new OwnerChange(payload, revision, bucketId, fromNatsDirect, stampedGen, Volatile.Read(ref _stopping) != 0);
        var before = _dbOwners.GetValueOrDefault(dbKey);
        var after = _dbOwners.AddOrUpdate(
            dbKey,
            static (_, s) => s.Self.WithTimes(null, new CachedOwner(s.Change.Payload, s.Change.Revision, s.Change.BucketId, Draining: false, s.Change.LocalGen)),
            static (_, existing, s) => s.Self.WithTimes(existing, NewerOwner(existing, s.Change)),
            (Self: this, Change: change));
        AnnounceLost(before, after);
        AnnounceSettled(dbKey);
        if (payload.Owner == _config.Node && QueueOwnerEncoding.IsServing(payload)) { OwnerChanged?.Invoke(); }
    }

    private readonly record struct OwnerChange(QueueOwnerPayload Payload, ulong Revision, string BucketId, bool FromNatsDirect, long LocalGen, bool Stopping);

    private static CachedOwner NewerOwner(CachedOwner existing, OwnerChange s)
    {
        if (!string.Equals(existing.BucketId, s.BucketId, StringComparison.Ordinal))
        {
            if (s.Payload.Term < existing.Payload.Term) { return existing; }
            if (s.Payload.Term == existing.Payload.Term && QueueOwnerEncoding.StateRank(s.Payload.State) < QueueOwnerEncoding.StateRank(existing.Payload.State)) { return existing; }
            var drain = s.Stopping || (!s.FromNatsDirect && existing.Draining);
            return new CachedOwner(s.Payload, s.Revision, s.BucketId, drain, drain ? 0L : s.LocalGen);
        }
        if (s.Payload.Term < existing.Payload.Term) { return existing; }
        if (s.Payload.Term == existing.Payload.Term && existing.Revision != 0)
        {
            if (s.Revision < existing.Revision) { return existing; }
            if (s.Revision == existing.Revision)
            {
                if (existing.Draining) { return existing; }
                return s.FromNatsDirect && s.LocalGen != 0 && existing.LocalLeaseGeneration != s.LocalGen
                    ? new CachedOwner(s.Payload, s.Revision, s.BucketId, Draining: false, s.LocalGen)
                    : existing;
            }
        }
        var keepDraining = (s.Stopping || (!s.FromNatsDirect && existing.Draining))
            && string.Equals(s.Payload.Owner, existing.Payload.Owner, StringComparison.Ordinal)
            && s.Payload.Term == existing.Payload.Term
            && QueueOwnerEncoding.IsServing(s.Payload);
        return new CachedOwner(s.Payload, s.Revision, s.BucketId, keepDraining, keepDraining ? 0L : s.LocalGen);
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
            TrySignalReady();
            try
            {
                HandOverWhenRetiring();
                await ProcessPendingDeletesAsync(ct).ConfigureAwait(false);
                var drives = DequeueBatch(_driveQueue, _driveQueued, MaxConcurrentRewrites);
                if (drives.Count > 0) { await Task.WhenAll(drives.Select(k => DriveQuietlyAsync(k, ct))).ConfigureAwait(false); }

                if (_time.GetElapsedTime(lastCheck) >= BucketCheckInterval || !_rewriteQueue.IsEmpty)
                {
                    lastCheck = _time.GetTimestamp();
                    using var limitTimer = new CancellationTokenSource(LookupTimeout, _time);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, limitTimer.Token);
                    var (store, bucketId) = await EnsureStoreAndBucketAsync(limit.Token).ConfigureAwait(false);
                    var hasLease = HasCommitLease(out _);
                    foreach (var (dbKey, entry) in _dbOwners)
                    {
                        if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal))
                        {
                            var needsBucket = entry.Revision == 0 || !string.Equals(entry.BucketId, bucketId, StringComparison.Ordinal);
                            var needsLeaseStamp = hasLease
                                && !entry.Draining
                                && QueueOwnerEncoding.IsServing(entry.Payload)
                                && (entry.Payload.LeaseVersion < CurrentLeaseVersion || !string.Equals(entry.Payload.LeaseId, _leaseId, StringComparison.Ordinal));
                            if (needsBucket || needsLeaseStamp)
                            {
                                EnqueueRewrite(dbKey);
                            }
                            else if (IsMyTurn(entry.Payload)) { EnqueueDrive(dbKey); }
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
                if (ex is not (OperationCanceledException or TimeoutException)) { Volatile.Write(ref _owners, null); }
                LogMaintenanceFailed(_logger, ex.GetType().Name);
                try { await Task.Delay(TimeSpan.FromMilliseconds(200), _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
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
        try
        {
            if (await DriveStateAsync(dbKey, ct).ConfigureAwait(false) is { } left && IsMyTurn(left) && IsHandoverUnderWay(dbKey))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), _time, ct).ConfigureAwait(false);
                EnqueueDrive(dbKey);
            }
        }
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
                using var syncDelay = _time.CreateTimer(
                    _ => { if (!watching.IsCancellationRequested) { MarkWatchSynced(); } },
                    null, TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
                await foreach (var entry in store.WatchAsync<byte[]>(">", opts: new NatsKVWatchOpts { IncludeHistory = false, UpdatesOnly = false }, cancellationToken: watching.Token).ConfigureAwait(false))
                {
                    MarkWatchSynced();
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
                    if (QueueOwnerEncoding.IsLeaseKey(entry.Key))
                    {
                        if (entry.Operation == NatsKVOperation.Put && entry.Value is { } lb && QueueOwnerEncoding.ParseLease(lb) is { } lease)
                        {
                            RecordNodeLease(lease, entry.Revision, _time.GetTimestamp());
                        }
                        continue;
                    }
                    if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge) { _dbOwners.TryRemove(entry.Key, out _); continue; }
                    if (entry.Value is { } bytes && QueueOwnerEncoding.ParseOwner(bytes, ResolveNodeRegion) is { } owner)
                    {
                        var entryBucket = string.IsNullOrEmpty(owner.BucketId) ? bucketId : owner.BucketId;
                        ApplyOwner(entry.Key, owner with { BucketId = entryBucket }, entry.Revision, entryBucket, fromNatsDirect: false);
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

    private sealed record CachedOwner(QueueOwnerPayload Payload, ulong Revision, string BucketId, bool Draining, long LocalLeaseGeneration = 0, long MovingSince = 0, long LeftAt = 0);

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

    [LoggerMessage(7414, LogLevel.Information, "Handed over the queues of {HandedOver} of {Owned} databases, {SingleServer} have no other server, in {ElapsedMs} ms")]
    private static partial void LogHandoverFinished(ILogger logger, int handedOver, int owned, int singleServer, long elapsedMs);

    [LoggerMessage(7418, LogLevel.Warning, "No other server takes the queues of {Owned} databases now")]
    private static partial void LogNobodyTakesQueues(ILogger logger, int owned);

    [LoggerMessage(7402, LogLevel.Warning, "Queue node lease renewal failed ({ErrorKind})")]
    private static partial void LogRenewFailed(ILogger logger, string errorKind);

    [LoggerMessage(7403, LogLevel.Warning, "Queue node lease expired locally after losing broker and peer quorum")]
    private static partial void LogLeaseExpired(ILogger logger);

    [LoggerMessage(7404, LogLevel.Information, "Queue ownership for {DatabaseKey} moved to {Owner} (term {Term}, reason {Reason})")]
    private static partial void LogOwnershipMoved(ILogger logger, string databaseKey, string owner, long term, string reason);

    [LoggerMessage(7405, LogLevel.Warning, "Queue owner watch restarted ({ErrorKind})")]
    private static partial void LogWatchRestarted(ILogger logger, string errorKind);

    [LoggerMessage(7406, LogLevel.Warning, "Queue lease identity conflict for node {Node}; stopping local ownership")]
    private static partial void LogLeaseConflict(ILogger logger, string node);

    [LoggerMessage(7407, LogLevel.Warning, "Legacy peer {PeerNode} without queue lease support detected; automatic failover disabled")]
    private static partial void LogLegacyPeerDetected(ILogger logger, string peerNode);

    [LoggerMessage(7411, LogLevel.Warning, "Queue owner bucket identity changed from {PreviousBucket} to {NextBucket}; rewriting owned entries")]
    private static partial void LogBucketRecreated(ILogger logger, string previousBucket, string nextBucket);

    [LoggerMessage(7412, LogLevel.Warning, "Queue owner rewrite kept higher/existing entry for {DatabaseKey}; owner={Owner} term={Term}")]
    private static partial void LogRewriteConflict(ILogger logger, string databaseKey, string owner, long term);
}
