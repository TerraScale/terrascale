using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private async ValueTask<OwnerLookup> ResolveFromBrokerAsync(string dbKey, DatabaseInfo database, bool localAllowed, bool allowAbsent)
    {
        using var deadline = new CancellationTokenSource(LookupTimeout, _time);
        try
        {
            var (store, bucketId) = await EnsureStoreAndBucketAsync(deadline.Token).ConfigureAwait(false);
            var existing = await store.TryGetEntryAsync<byte[]>(dbKey, cancellationToken: deadline.Token).ConfigureAwait(false);
            if (!existing.Success)
            {
                if (existing.Error is not (NatsKVKeyNotFoundException or NatsKVKeyDeletedException)) { throw existing.Error; }
                return await CreateInitialOwnerAsync(store, dbKey, bucketId, database, localAllowed, tombstoneRev: null, allowAbsent, deadline.Token).ConfigureAwait(false);
            }
            var entry = existing.Value;
            var parsed = entry.Value is { } bytes ? QueueOwnerEncoding.ParseOwner(bytes, ResolveNodeRegion) : null;
            if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge || parsed is null)
            {
                return await CreateInitialOwnerAsync(store, dbKey, bucketId, database, localAllowed, tombstoneRev: entry.Revision, allowAbsent, deadline.Token).ConfigureAwait(false);
            }
            var normalized = parsed with { BucketId = string.IsNullOrEmpty(parsed.BucketId) ? bucketId : parsed.BucketId };
            ApplyOwner(dbKey, normalized, entry.Revision, normalized.BucketId, fromNatsDirect: true);
            if (string.Equals(normalized.State, QueueOwnerStates.Moving, StringComparison.Ordinal))
            {
                if (string.Equals(normalized.Owner, _config.Node, StringComparison.Ordinal)) { EnqueueDrive(dbKey); }
                return new OwnerLookup(null, false);
            }
            if (string.Equals(normalized.State, QueueOwnerStates.Released, StringComparison.Ordinal))
            {
                if (!string.Equals(normalized.ToNode, _config.Node, StringComparison.Ordinal)) { return new OwnerLookup(null, false); }
                var driven = await DriveStateAsync(dbKey, deadline.Token).ConfigureAwait(false);
                return new OwnerLookup(driven is { } resolved && QueueOwnerEncoding.IsServing(resolved) ? resolved.Owner : null, false);
            }
            if (!DatabaseRegions.AllowsRegion(database.Regions, ResolveOwnerRegion(normalized)))
            {
                var moved = await MoveDatabaseAsync(database, requestedToNode: null, dryRun: false, expectedOwner: normalized.Owner, deadline.Token).ConfigureAwait(false);
                return new OwnerLookup(string.Equals(moved.Status, "moved", StringComparison.Ordinal) ? moved.ToNode : null, false);
            }
            if (string.Equals(normalized.Owner, _config.Node, StringComparison.Ordinal))
            {
                if (!HasCommitLease(out _)) { return new OwnerLookup(null, false); }
                if (normalized.LeaseVersion < CurrentLeaseVersion || !string.Equals(normalized.LeaseId, _leaseId, StringComparison.Ordinal))
                {
                    await RewriteOwnedEntryAsync(store, dbKey, normalized.BucketId, deadline.Token).ConfigureAwait(false);
                    if (!_dbOwners.TryGetValue(dbKey, out var stamped)
                        || stamped.Draining
                        || !QueueOwnerEncoding.IsServing(stamped.Payload)
                        || !string.Equals(stamped.Payload.Owner, _config.Node, StringComparison.Ordinal)
                        || !string.Equals(stamped.Payload.LeaseId, _leaseId, StringComparison.Ordinal)
                        || !HasCommitLease(out var activeGen)
                        || stamped.LocalLeaseGeneration != activeGen)
                    {
                        return new OwnerLookup(_dbOwners.TryGetValue(dbKey, out var movedAway)
                            && QueueOwnerEncoding.IsServing(movedAway.Payload)
                            && !string.Equals(movedAway.Payload.Owner, _config.Node, StringComparison.Ordinal)
                                ? movedAway.Payload.Owner
                                : null, false);
                    }
                }
            }
            return new OwnerLookup(normalized.Owner, false);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException)
        {
            Volatile.Write(ref _owners, null);
            LogUnavailable(_logger, ex.GetType().Name);
            return new OwnerLookup(null, false);
        }
    }

    private async Task<OwnerLookup> CreateInitialOwnerAsync(
        INatsKVStore store, string dbKey, string bucketId, DatabaseInfo database, bool localAllowed, ulong? tombstoneRev, bool allowAbsent, CancellationToken ct)
    {
        QueueOwnerPayload? known = null;
        if (!IsBucketSettled(bucketId))
        {
            var answers = await AskPeersAsync(dbKey, ct).ConfigureAwait(false);
            if (answers.Any(static answer => answer is null)) { return new OwnerLookup(null, false); }
            known = answers
                .Select(static answer => answer!.Entry)
                .Where(static entry => entry is not null)
                .OrderByDescending(static entry => entry!.Term)
                .ThenByDescending(static entry => QueueOwnerEncoding.StateRank(entry!.State))
                .FirstOrDefault();
        }
        if (known is null && allowAbsent && await HasNoOwnerOnLeaderAsync(dbKey, ct).ConfigureAwait(false)) { return new OwnerLookup(null, true); }
        QueueOwnerPayload payload;
        if (known is not null)
        {
            payload = known with { BucketId = bucketId };
        }
        else
        {
            var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
            var chosen = await ChooseQueueOwnerAsync(engineKey, database.Regions, localAllowed, excludeNode: null, ct).ConfigureAwait(false);
            if (chosen.Node is null) { return new OwnerLookup(null, false); }
            var isSelf = string.Equals(chosen.Node, _config.Node, StringComparison.Ordinal);
            var hasLease = isSelf && HasCommitLease(out _);
            if (isSelf && !hasLease) { return new OwnerLookup(null, false); }
            payload = new QueueOwnerPayload(
                QueueOwnerStates.Serving,
                chosen.Node,
                chosen.Region,
                1,
                bucketId,
                database.ProjectId,
                database.Id,
                database.Name,
                LeaseVersion: isSelf ? CurrentLeaseVersion : 0,
                LeaseId: isSelf ? _leaseId : null);
        }
        var bytes = QueueOwnerEncoding.Serialize(payload);
        var write = tombstoneRev is { } rev
            ? await store.TryUpdateAsync(dbKey, bytes, rev, cancellationToken: ct).ConfigureAwait(false)
            : await store.TryCreateAsync(dbKey, bytes, cancellationToken: ct).ConfigureAwait(false);
        if (write.Success)
        {
            ApplyOwner(dbKey, payload, write.Value, bucketId, fromNatsDirect: true);
            if (!QueueOwnerEncoding.IsServing(payload)) { EnqueueDrive(dbKey); return new OwnerLookup(null, false); }
            return new OwnerLookup(payload.Owner, false);
        }
        var reread = await RefreshFromBrokerAsync(dbKey, ct).ConfigureAwait(false);
        return new OwnerLookup(reread is { } winner && QueueOwnerEncoding.IsServing(winner.Payload) ? winner.Payload.Owner : null, false);
    }

    private async Task<(string? Node, string Region)> ChooseQueueOwnerAsync(
        string engineKey, IReadOnlyList<string> regions, bool localAllowed, string? excludeNode, CancellationToken ct)
    {
        if (localAllowed && !string.Equals(_config.Node, excludeNode, StringComparison.Ordinal) && _replication.IsQueueNodeReady && TakesQueues && Volatile.Read(ref _handingOver) == 0 && Volatile.Read(ref _stopping) == 0 && HasCommitLease(out _))
        {
            return (_config.Node, _config.Region);
        }
        string? fallbackNode = null;
        var fallbackRegion = string.Empty;
        foreach (var peer in _discovery.GetPeers())
        {
            if (string.Equals(peer.Node, excludeNode, StringComparison.Ordinal) || !DatabaseRegions.AllowsRegion(regions, peer.Region)) { continue; }
            if (!await IsQueuePeerAnsweringAsync(peer, ct).ConfigureAwait(false)) { continue; }
            try
            {
                using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
                var answer = await _peerHttp.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(engineKey), linked.Token).ConfigureAwait(false);
                if (answer is ChangeIndexPage { Ready: true }) { return (peer.Node, peer.Region); }
                if (answer is ChangeIndexPage && fallbackNode is null) { fallbackNode = peer.Node; fallbackRegion = peer.Region; }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        if (fallbackNode is not null) { return (fallbackNode, fallbackRegion); }
        return localAllowed && !string.Equals(_config.Node, excludeNode, StringComparison.Ordinal) && Volatile.Read(ref _handingOver) == 0 && Volatile.Read(ref _stopping) == 0 && HasCommitLease(out _) ? (_config.Node, _config.Region) : (null, string.Empty);
    }

    private async Task<CachedOwner?> RefreshFromBrokerAsync(string dbKey, CancellationToken ct)
    {
        using var timer = new CancellationTokenSource(LookupTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        var (store, bucketId) = await EnsureStoreAndBucketAsync(linked.Token).ConfigureAwait(false);
        var result = await store.TryGetEntryAsync<byte[]>(dbKey, cancellationToken: linked.Token).ConfigureAwait(false);
        if (!result.Success)
        {
            if (result.Error is NatsKVKeyDeletedException) { _dbOwners.TryRemove(dbKey, out _); return null; }
            if (result.Error is not NatsKVKeyNotFoundException) { throw result.Error; }
            if (!_dbOwners.TryGetValue(dbKey, out var remembered)) { return null; }
            if (string.Equals(remembered.Payload.Owner, _config.Node, StringComparison.Ordinal)) { EnqueueRewrite(dbKey); }
            return remembered;
        }
        var entry = result.Value;
        if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge || entry.Value is not { } bytes || QueueOwnerEncoding.ParseOwner(bytes, ResolveNodeRegion) is not { } parsed)
        {
            _dbOwners.TryRemove(dbKey, out _);
            return null;
        }
        var entryBucket = string.IsNullOrEmpty(parsed.BucketId) ? bucketId : parsed.BucketId;
        var normalized = parsed with { BucketId = entryBucket };
        ApplyOwner(dbKey, normalized, entry.Revision, entryBucket, fromNatsDirect: true);
        return _dbOwners.TryGetValue(dbKey, out var cached) ? cached : new CachedOwner(normalized, entry.Revision, entryBucket, Draining: false, LocalLeaseGeneration: 0);
    }

    private async Task<RefCountedGate> AcquireMoveGateAsync(string dbKey, CancellationToken ct)
    {
        while (true)
        {
            var gate = _moveGates.GetOrAdd(dbKey, static _ => new RefCountedGate());
            if (!gate.TryAddRef()) { _moveGates.TryRemove(new KeyValuePair<string, RefCountedGate>(dbKey, gate)); continue; }
            try { await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false); return gate; }
            catch
            {
                if (gate.ReleaseRef()) { _moveGates.TryRemove(new KeyValuePair<string, RefCountedGate>(dbKey, gate)); gate.Semaphore.Dispose(); }
                throw;
            }
        }
    }

    private void ReleaseMoveGate(string dbKey, RefCountedGate gate)
    {
        gate.Semaphore.Release();
        if (gate.ReleaseRef()) { _moveGates.TryRemove(new KeyValuePair<string, RefCountedGate>(dbKey, gate)); gate.Semaphore.Dispose(); }
    }

    private async Task<CachedOwner?> SwapAndConfirmAsync(string dbKey, QueueOwnerPayload next, ulong expectedRev, string bucketId, bool keepDrainingOnError)
    {
        try
        {
            using var swapCts = new CancellationTokenSource(SwapTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token, swapCts.Token);
            var (store, _) = await EnsureStoreAndBucketAsync(linked.Token).ConfigureAwait(false);
            var swap = await store.TryUpdateAsync(dbKey, QueueOwnerEncoding.Serialize(next), expectedRev, cancellationToken: linked.Token).ConfigureAwait(false);
            if (swap.Success)
            {
                ApplyOwner(dbKey, next, swap.Value, bucketId, fromNatsDirect: true);
                var stamped = _dbOwners.TryGetValue(dbKey, out var cur) ? cur.LocalLeaseGeneration : 0L;
                return new CachedOwner(next, swap.Value, bucketId, Draining: false, LocalLeaseGeneration: stamped);
            }
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException)
        {
            Volatile.Write(ref _owners, null);
        }
        try { return await RefreshFromBrokerAsync(dbKey, _stopCts.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException)
        {
            if (keepDrainingOnError) { MarkDraining(dbKey); }
            return null;
        }
    }

    private async Task<QueueOwnerPayload?> DriveStateAsync(string dbKey, CancellationToken ct)
    {
        if (_nats is null) { return null; }
        var gate = await AcquireMoveGateAsync(dbKey, ct).ConfigureAwait(false);
        try
        {
            var current = await RefreshFromBrokerAsync(dbKey, ct).ConfigureAwait(false);
            if (current is null) { return null; }
            var payload = current.Payload;
            if (string.Equals(payload.State, QueueOwnerStates.Moving, StringComparison.Ordinal) && string.Equals(payload.Owner, _config.Node, StringComparison.Ordinal))
            {
                return await DriveMovingAsOldOwnerAsync(dbKey, current).ConfigureAwait(false);
            }
            if (string.Equals(payload.State, QueueOwnerStates.Released, StringComparison.Ordinal) && string.Equals(payload.ToNode, _config.Node, StringComparison.Ordinal))
            {
                return await DriveReleasedAsNewOwnerAsync(dbKey, current).ConfigureAwait(false);
            }
            return payload;
        }
        finally { ReleaseMoveGate(dbKey, gate); }
    }

    internal bool IsOperationStillValid(string dbKey, long expectedGen, long expectedTerm)
    {
        if (_nats is null) { return !_discovery.IsConfigured; }
        if (dbKey.Length == 0 || Volatile.Read(ref _stopping) != 0) { return false; }
        if (_strong.FindLocal(dbKey) is { } strong) { return strong is { Serving: true, DeliversQueues: true }; }
        if (!HasCommitLease(out var generation) || generation != expectedGen
            || !_dbOwners.TryGetValue(dbKey, out var cached)
            || cached.Payload.Term != expectedTerm || cached.Payload.Owner != _config.Node)
        {
            return false;
        }
        var canFinish = QueueOwnerEncoding.IsServing(cached.Payload)
            ? cached.LocalLeaseGeneration == expectedGen
            : cached.Payload.State == QueueOwnerStates.Moving
                && cached.Payload.LeaseId == Volatile.Read(ref _leaseId);
        return canFinish && HasCommitLease(out var confirmed) && confirmed == expectedGen;
    }

    private async Task<QueueOwnerPayload?> DriveMovingAsOldOwnerAsync(string dbKey, CachedOwner current)
    {
        var payload = current.Payload;
        MarkDraining(dbKey);
        if (payload.ProjectId is not { Length: > 0 } pid || payload.DatabaseName is not { Length: > 0 } dbName)
        {
            return (await CancelMovingAsync(dbKey, current).ConfigureAwait(false))?.Payload;
        }
        if (_activeOps.TryGetValue(dbKey, out var counter) && counter.WaitDrained() is { } drained)
        {
            try
            {
                using var drainCts = new CancellationTokenSource(DrainTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token, drainCts.Token);
                await drained.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return (await CancelMovingAsync(dbKey, current).ConfigureAwait(false))?.Payload; }
        }
        var watermark = await _replication.GetLocalQueueWatermarkAsync(SystemStore.ResolveEngineKey(pid, dbName), _stopCts.Token).ConfigureAwait(false);
        if (watermark is not { } wm) { return (await CancelMovingAsync(dbKey, current).ConfigureAwait(false))?.Payload; }

        var released = payload with { State = QueueOwnerStates.Released, LastSeq = wm.LastSeq, RestoreEpoch = wm.RestoreEpoch };
        MarkDraining(dbKey);
        var confirmed = await SwapAndConfirmAsync(dbKey, released, current.Revision, current.BucketId, keepDrainingOnError: true).ConfigureAwait(false);
        if (confirmed is { Payload: { State: QueueOwnerStates.Released, ToNode.Length: > 0 } rel } && string.Equals(rel.Owner, _config.Node, StringComparison.Ordinal))
        {
            _ = SendRefreshQuietlyAsync(rel.ToNode, dbKey);
        }
        return confirmed?.Payload;
    }

    private Task<CachedOwner?> CancelMovingAsync(string dbKey, CachedOwner current)
    {
        var isSelf = string.Equals(current.Payload.Owner, _config.Node, StringComparison.Ordinal) && HasCommitLease(out _);
        return SwapAndConfirmAsync(
            dbKey,
            new QueueOwnerPayload(
                QueueOwnerStates.Serving,
                current.Payload.Owner,
                current.Payload.Region,
                current.Payload.Term,
                current.BucketId,
                current.Payload.ProjectId,
                current.Payload.DatabaseId,
                current.Payload.DatabaseName,
                LeaseVersion: isSelf ? CurrentLeaseVersion : current.Payload.LeaseVersion,
                LeaseId: isSelf ? _leaseId : current.Payload.LeaseId),
            current.Revision,
            current.BucketId,
            keepDrainingOnError: true);
    }

    private async Task<QueueOwnerPayload?> DriveReleasedAsNewOwnerAsync(string dbKey, CachedOwner current)
    {
        var payload = current.Payload;
        if (payload.ProjectId is not { Length: > 0 } pid || payload.DatabaseName is not { Length: > 0 } dbName) { return payload; }
        if (Volatile.Read(ref _handingOver) != 0 || Volatile.Read(ref _stopping) != 0 || !HasCommitLease(out _)) { return payload; }
        using (var syncCts = new CancellationTokenSource(SyncTimeout, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token, syncCts.Token))
        {
            if (!await _replication.SyncQueueFromPeerAsync(payload.Owner, SystemStore.ResolveEngineKey(pid, dbName), payload.LastSeq, payload.RestoreEpoch, linked.Token).ConfigureAwait(false))
            {
                return payload;
            }
        }
        if (Volatile.Read(ref _handingOver) != 0 || Volatile.Read(ref _stopping) != 0 || !HasCommitLease(out _)) { return payload; }
        var next = new QueueOwnerPayload(
            QueueOwnerStates.Serving,
            _config.Node,
            _config.Region,
            payload.Term + 1,
            current.BucketId,
            payload.ProjectId,
            payload.DatabaseId,
            payload.DatabaseName,
            LeaseVersion: CurrentLeaseVersion,
            LeaseId: _leaseId);
        return (await SwapAndConfirmAsync(dbKey, next, current.Revision, current.BucketId, keepDrainingOnError: false).ConfigureAwait(false))?.Payload;
    }

    internal async ValueTask<(int Status, object Body)> OperatorMoveAsync(HttpContext httpContext, AuditStore auditStore, QueueOwnerMoveRequest request, CancellationToken ct)
    {
        if (_nats is null) { return (400, new { code = "queue_coordination_disabled", message = "Queue coordination requires NATS." }); }
        if (request.Limit is < 1 or > QueueOwnerEncoding.MaxMoveBatch) { return (400, new { code = "validation_error", message = $"limit must be between 1 and {QueueOwnerEncoding.MaxMoveBatch}." }); }
        if (string.IsNullOrWhiteSpace(request.Database) && string.IsNullOrWhiteSpace(request.FromNode)) { return (400, new { code = "validation_error", message = "Specify either projectId and database, or fromNode." }); }

        var targets = new List<DatabaseInfo>();
        string? nextCursor = null;
        if (!string.IsNullOrWhiteSpace(request.Database))
        {
            if (string.IsNullOrWhiteSpace(request.ProjectId)) { return (400, new { code = "validation_error", message = "projectId is required when database is specified." }); }
            if (await _systemStore.GetDatabaseByNameAsync(request.ProjectId, request.Database, ct).ConfigureAwait(false) is not DatabaseInfo db)
            {
                return (404, new { code = "database_not_found", message = $"Database '{request.Database}' was not found." });
            }
            var current = await RefreshFromBrokerAsync(GetDbKey(db.ProjectId, db.Id), ct).ConfigureAwait(false);
            if (current is null) { return (404, new { code = "queue_owner_not_found", message = $"Database '{db.Name}' has no recorded queue owner." }); }
            if (!string.IsNullOrWhiteSpace(request.FromNode) && !string.Equals(current.Payload.Owner, request.FromNode, StringComparison.Ordinal))
            {
                return (409, new { code = "owner_mismatch", message = $"Database '{db.Name}' is owned by '{current.Payload.Owner}', not '{request.FromNode}'." });
            }
            targets.Add(db);
        }
        else
        {
            var (status, error, page, cursor) = await ListNodeDatabasesAsync(request.FromNode!.Trim(), request.Limit, request.Cursor, ct).ConfigureAwait(false);
            if (error is not null) { return (status, error); }
            targets.AddRange(page);
            nextCursor = cursor;
        }

        var items = new List<QueueOwnerMoveItem>(targets.Count);
        foreach (var db in targets)
        {
            var item = await MoveDatabaseAsync(db, request.ToNode, request.DryRun, request.FromNode, ct).ConfigureAwait(false);
            items.Add(item);
            await auditStore.RecordAsync(
                httpContext, db.ProjectId, request.DryRun ? "queue.owner_move_dry_run" : "queue.owner_move", "database", db.Id,
                AuditStore.Details(("database", db.Name), ("from_node", item.FromNode), ("to_node", item.ToNode), ("term", item.Term.ToString()), ("status", item.Status), ("detail", item.Detail))).ConfigureAwait(false);
        }
        return (200, new QueueOwnerMoveResponse(request.DryRun, items, nextCursor));
    }

    private async Task<(int Status, object? Error, List<DatabaseInfo> Page, string? NextCursor)> ListNodeDatabasesAsync(string fromNode, int limit, string? afterCursor, CancellationToken ct)
    {
        INatsKVStore store;
        string bucketId;
        try { (store, bucketId) = await EnsureStoreAndBucketAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException)
        {
            return (503, new { code = "queue_owner_unavailable", message = "NATS queue owner bucket is unreachable." }, [], null);
        }
        var matching = new List<(string DbKey, DatabaseInfo Db)>();
        try
        {
            await foreach (var key in store.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
            {
                if (string.Equals(key, QueueOwnerEncoding.BucketMetaKey, StringComparison.Ordinal) || QueueOwnerEncoding.IsLeaseKey(key)) { continue; }
                if (afterCursor is { Length: > 0 } after && string.CompareOrdinal(key, after) <= 0) { continue; }
                var er = await store.TryGetEntryAsync<byte[]>(key, cancellationToken: ct).ConfigureAwait(false);
                if (!er.Success || er.Value.Operation is NatsKVOperation.Del or NatsKVOperation.Purge || er.Value.Value is not { } bytes) { continue; }
                if (QueueOwnerEncoding.ParseOwner(bytes, ResolveNodeRegion) is not { } owner || !string.Equals(owner.Owner, fromNode, StringComparison.Ordinal)) { continue; }
                if (owner.ProjectId is not { Length: > 0 } pid || owner.DatabaseName is not { Length: > 0 } name) { continue; }
                if (await _systemStore.GetDatabaseByNameAsync(pid, name, ct).ConfigureAwait(false) is DatabaseInfo db && string.Equals(db.Id, owner.DatabaseId, StringComparison.Ordinal))
                {
                    var eb = string.IsNullOrEmpty(owner.BucketId) ? bucketId : owner.BucketId;
                    ApplyOwner(key, owner with { BucketId = eb }, er.Value.Revision, eb, fromNatsDirect: true);
                    matching.Add((key, db));
                }
            }
        }
        catch (NatsKVException) { }
        matching.Sort(static (a, b) => string.CompareOrdinal(a.DbKey, b.DbKey));
        var take = Math.Min(limit, QueueOwnerEncoding.MaxMoveBatch);
        var page = matching.Take(take).Select(static m => m.Db).ToList();
        return (200, null, page, matching.Count > take ? matching[take - 1].DbKey : null);
    }

    private async Task<QueueOwnerMoveItem> MoveDatabaseAsync(DatabaseInfo database, string? requestedToNode, bool dryRun, string? expectedOwner, CancellationToken ct)
    {
        var dbKey = GetDbKey(database.ProjectId, database.Id);
        var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        try
        {
            var current = await RefreshFromBrokerAsync(dbKey, ct).ConfigureAwait(false);
            if (current is null) { return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, string.Empty, string.Empty, 0, "failed", "Owner entry does not exist."); }
            var startOwner = current.Payload.Owner;
            var startTerm = current.Payload.Term;
            if (!string.IsNullOrWhiteSpace(expectedOwner) && !string.Equals(startOwner, expectedOwner, StringComparison.Ordinal))
            {
                return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, startOwner, startTerm, "conflict", $"Owner changed to '{startOwner}'.");
            }
            if (QueueOwnerEncoding.IsServing(current.Payload))
            {
                var toChoice = await ResolveMoveTargetAsync(engineKey, database.Regions, requestedToNode, startOwner, ct).ConfigureAwait(false);
                if (toChoice.Node is null) { return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, string.Empty, startTerm, "failed", "No reachable allowed queue-capable target node."); }
                if (dryRun) { return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, toChoice.Node, startTerm + 1, "would_move"); }
                var moveId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                var moving = current.Payload with { State = QueueOwnerStates.Moving, ToNode = toChoice.Node, ToRegion = toChoice.Region, MoveId = moveId, LastSeq = 0, RestoreEpoch = 0 };
                var locked = await SwapAndConfirmAsync(dbKey, moving, current.Revision, current.BucketId, keepDrainingOnError: false).ConfigureAwait(false);
                if (locked is null || !string.Equals(locked.Payload.MoveId, moveId, StringComparison.Ordinal))
                {
                    return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, toChoice.Node, locked?.Payload.Term ?? startTerm, "conflict", "Another move is already in progress.");
                }
                current = locked;
            }
            else if (dryRun)
            {
                return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, current.Payload.ToNode ?? string.Empty, startTerm, "in_progress", $"Entry is currently '{current.Payload.State}'.");
            }

            using var moveCts = new CancellationTokenSource(MoveDeadline, _time);
            using var moveLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, moveCts.Token);
            while (!moveLinked.IsCancellationRequested)
            {
                if (string.Equals(current.Payload.State, QueueOwnerStates.Moving, StringComparison.Ordinal))
                {
                    await NudgeOrDriveAsync(current.Payload.Owner, dbKey).ConfigureAwait(false);
                }
                else if (string.Equals(current.Payload.State, QueueOwnerStates.Released, StringComparison.Ordinal))
                {
                    var target = current.Payload.ToNode;
                    if (string.IsNullOrEmpty(target) || !await IsNodeNameQueueAnsweringAsync(target, moveLinked.Token).ConfigureAwait(false))
                    {
                        if (await TryRedirectReleasedAsync(database, dbKey, engineKey, current, requestedToNode, moveLinked.Token).ConfigureAwait(false) is { } nextRel)
                        {
                            current = nextRel;
                            if (nextRel.Payload.ToNode is { Length: > 0 } newTo) { await NudgeOrDriveAsync(newTo, dbKey).ConfigureAwait(false); }
                        }
                    }
                    else { await NudgeOrDriveAsync(target, dbKey).ConfigureAwait(false); }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), _time, moveLinked.Token).ConfigureAwait(false);
                var latest = await RefreshFromBrokerAsync(dbKey, moveLinked.Token).ConfigureAwait(false);
                if (latest is null) { return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, string.Empty, startTerm, "failed", "Owner entry vanished."); }
                current = latest;
                if (QueueOwnerEncoding.IsServing(current.Payload))
                {
                    if (!string.IsNullOrWhiteSpace(requestedToNode) && current.Payload.Term > startTerm && !string.Equals(current.Payload.Owner, requestedToNode.Trim(), StringComparison.Ordinal))
                    {
                        return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, current.Payload.Owner, current.Payload.Term, "conflict", $"Another move finished first; the owner is now '{current.Payload.Owner}'.");
                    }
                    return current.Payload.Term > startTerm || !string.Equals(current.Payload.Owner, startOwner, StringComparison.Ordinal)
                        ? new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, current.Payload.Owner, current.Payload.Term, "moved")
                        : new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, current.Payload.Owner, current.Payload.Term, "cancelled", "Old owner cancelled the move and kept serving.");
                }
            }
            return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, startOwner, current.Payload.ToNode ?? string.Empty, current.Payload.Term, "in_progress", $"Move remains in '{current.Payload.State}'.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new QueueOwnerMoveItem(database.ProjectId, database.Id, database.Name, string.Empty, string.Empty, 0, "in_progress", "Move timed out waiting for completion; retry or poll state.");
        }
    }

    private async Task<CachedOwner?> TryRedirectReleasedAsync(DatabaseInfo database, string dbKey, string engineKey, CachedOwner current, string? requestedToNode, CancellationToken ct)
    {
        var payload = current.Payload;
        var candidates = new List<(string Node, string Region)>();
        if (!string.IsNullOrWhiteSpace(requestedToNode) && ResolveNodeRegion(requestedToNode.Trim()) is { } rr && DatabaseRegions.AllowsRegion(database.Regions, rr))
        {
            candidates.Add((requestedToNode.Trim(), rr));
        }
        if (DatabaseRegions.AllowsRegion(database.Regions, _config.Region) && !string.Equals(_config.Node, payload.ToNode, StringComparison.Ordinal))
        {
            candidates.Add((_config.Node, _config.Region));
        }
        foreach (var peer in _discovery.GetPeers())
        {
            if (!string.Equals(peer.Node, payload.ToNode, StringComparison.Ordinal) && DatabaseRegions.AllowsRegion(database.Regions, peer.Region) && !candidates.Any(c => string.Equals(c.Node, peer.Node, StringComparison.Ordinal)))
            {
                candidates.Add((peer.Node, peer.Region));
            }
        }
        foreach (var (node, region) in candidates)
        {
            if (!await IsNodeNameQueueAnsweringAsync(node, ct).ConfigureAwait(false)) { continue; }
            if (!await DoesNodeHaveSeqAsync(node, database, engineKey, payload.Owner, payload.LastSeq, payload.RestoreEpoch, ct).ConfigureAwait(false)) { continue; }
            return await SwapAndConfirmAsync(dbKey, payload with { ToNode = node, ToRegion = region }, current.Revision, current.BucketId, keepDrainingOnError: false).ConfigureAwait(false);
        }
        return null;
    }

    private async Task<bool> DoesNodeHaveSeqAsync(string node, DatabaseInfo database, string engineKey, string originNode, long minSeq, long restoreEpoch, CancellationToken ct)
    {
        if (string.Equals(node, _config.Node, StringComparison.Ordinal))
        {
            return await _replication.HasQueueSeqAsync(engineKey, originNode, minSeq, restoreEpoch, ct).ConfigureAwait(false);
        }
        if (_discovery.Find(node) is not { } peer) { return false; }
        try
        {
            using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            var url = $"internal/queues/has-seq?projectId={Uri.EscapeDataString(database.ProjectId)}&database={Uri.EscapeDataString(database.Name)}&originNode={Uri.EscapeDataString(originNode)}&minSeq={minSeq}&restoreEpoch={restoreEpoch}";
            using var req = CreatePeerRequest(HttpMethod.Get, peer, url);
            using var resp = await _internalHttp.SendAsync(req, linked.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode && (await resp.Content.ReadFromJsonAsync<QueueHasSeqResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false))?.HasSeq == true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException) { return false; }
    }

    private async Task<(string? Node, string Region)> ResolveMoveTargetAsync(string engineKey, IReadOnlyList<string> regions, string? requestedToNode, string fromNode, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requestedToNode))
        {
            var node = requestedToNode.Trim();
            if (string.Equals(node, fromNode, StringComparison.Ordinal)) { return (null, string.Empty); }
            var region = ResolveNodeRegion(node);
            if (region is null || !DatabaseRegions.AllowsRegion(regions, region) || !await IsNodeNameQueueAnsweringAsync(node, ct).ConfigureAwait(false)) { return (null, string.Empty); }
            return (node, region);
        }
        return await ChooseQueueOwnerAsync(engineKey, regions, DatabaseRegions.AllowsRegion(regions, _config.Region), excludeNode: fromNode, ct).ConfigureAwait(false);
    }

    private async Task<bool> IsNodeNameQueueAnsweringAsync(string node, CancellationToken ct) =>
        string.Equals(node, _config.Node, StringComparison.Ordinal) ? TakesQueues && !IsHandingOver && HasCommitLease(out _) : (_discovery.Find(node) is { } peer && await IsQueuePeerAnsweringAsync(peer, ct).ConfigureAwait(false));

    private async Task<bool> IsQueuePeerAnsweringAsync(PeerDescriptor peer, CancellationToken ct)
    {
        try
        {
            using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            using var req = CreatePeerRequest(HttpMethod.Get, peer, "internal/queues/ping");
            using var resp = await _internalHttp.SendAsync(req, linked.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { return false; }
    }

    private Task NudgeOrDriveAsync(string node, string dbKey)
    {
        if (string.Equals(node, _config.Node, StringComparison.Ordinal)) { EnqueueDrive(dbKey); return Task.CompletedTask; }
        return SendRefreshQuietlyAsync(node, dbKey);
    }

    private async Task SendRefreshQuietlyAsync(string node, string dbKey)
    {
        if (_discovery.Find(node) is not { } peer) { return; }
        try
        {
            using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token, timer.Token);
            using var req = CreatePeerRequest(HttpMethod.Post, peer, $"internal/queues/refresh?key={Uri.EscapeDataString(dbKey)}");
            using var _ = await _internalHttp.SendAsync(req, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { }
    }

    private HttpRequestMessage CreatePeerRequest(HttpMethod method, PeerDescriptor peer, string relativePath)
    {
        var message = new HttpRequestMessage(method, new Uri($"{peer.Url}/{relativePath}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replicationConfig.PeerSecretValue);
        message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replicationConfig.NodeId);
        message.Headers.TryAddWithoutValidation(PlatformReplication.LayoutHeader, PlatformReplication.LocalLayout);
        return message;
    }
}
