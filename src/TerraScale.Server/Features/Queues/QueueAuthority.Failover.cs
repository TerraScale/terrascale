using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private const int ProgressBatchSize = 500;
    private const int MaxTakeoverConcurrency = 128;
    private static readonly TimeSpan StaggerStep = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan UnreadyExtraStagger = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PassCooldown = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, long> _lastPassAt = new(StringComparer.Ordinal);
    private int _failoverRunning;

    internal QueueProgressResponse HandleProgress(QueueProgressRequest request)
    {
        var snapshots = _replication.GetQueueProgress(request.OwnerNode, request.DatabaseKeys);
        var entries = new QueueProgressEntry[snapshots.Count];
        for (var i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            entries[i] = new QueueProgressEntry(s.DatabaseKey, s.RestoreEpoch, s.OwnerCursor, s.LastSeq, s.MaxHlc);
        }
        return new QueueProgressResponse(_replication.IsQueueNodeReady, CurrentLeaseVersion, entries);
    }

    private async Task RunFailoverPassAsync(CancellationToken ct)
    {
        if (HasLegacyPeer() || !TakesQueues || !HasCommitLease(out _) || Volatile.Read(ref _watchSynced) == 0) { return; }
        if (_time.GetElapsedTime(_startedAt) < TakeoverWait) { return; }
        if (Interlocked.CompareExchange(ref _failoverRunning, 1, 0) != 0) { return; }
        try
        {
            Dictionary<string, List<(string DbKey, CachedOwner Entry)>>? byDeadOwner = null;
            foreach (var (dbKey, entry) in _dbOwners)
            {
                var p = entry.Payload;
                string? deadNode = null;
                if (QueueOwnerEncoding.IsServing(p) || string.Equals(p.State, QueueOwnerStates.Moving, StringComparison.Ordinal))
                {
                    if (!string.Equals(p.Owner, _config.Node, StringComparison.Ordinal)
                        && p.LeaseVersion >= CurrentLeaseVersion
                        && IsNodeLeaseExpired(p.Owner, TakeoverWait))
                    {
                        deadNode = p.Owner;
                    }
                }
                else if (string.Equals(p.State, QueueOwnerStates.Released, StringComparison.Ordinal))
                {
                    if (!string.Equals(p.Owner, _config.Node, StringComparison.Ordinal)
                        && p.LeaseVersion >= CurrentLeaseVersion
                        && IsNodeLeaseExpired(p.Owner, TakeoverWait))
                    {
                        deadNode = p.Owner;
                    }
                    else if (p.ToNode is { Length: > 0 } toNode
                        && !string.Equals(toNode, _config.Node, StringComparison.Ordinal)
                        && IsNodeLeaseExpired(toNode, TakeoverWait))
                    {
                        deadNode = toNode;
                    }
                }
                if (deadNode is null) { continue; }
                byDeadOwner ??= new Dictionary<string, List<(string, CachedOwner)>>(StringComparer.Ordinal);
                if (!byDeadOwner.TryGetValue(deadNode, out var list))
                {
                    list = [];
                    byDeadOwner[deadNode] = list;
                }
                list.Add((dbKey, entry));
            }
            if (byDeadOwner is null) { return; }

            foreach (var (deadOwner, items) in byDeadOwner)
            {
                if (ct.IsCancellationRequested || !HasCommitLease(out _) || HasLegacyPeer()) { return; }
                await TakeOverDeadOwnerAsync(deadOwner, items, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _failoverRunning, 0);
        }
    }

    private async Task TakeOverDeadOwnerAsync(string deadOwner, List<(string DbKey, CachedOwner Entry)> items, CancellationToken ct)
    {
        if (!_nodeLeases.TryGetValue(deadOwner, out var observed)) { return; }
        var cooldownKey = $"{deadOwner}:{observed.LeaseId}";
        if (_lastPassAt.TryGetValue(cooldownKey, out var last) && _time.GetElapsedTime(last) < PassCooldown) { return; }
        _lastPassAt[cooldownKey] = _time.GetTimestamp();

        if (HasActiveHttpGrant(deadOwner)) { return; }

        using var storeCts = new CancellationTokenSource(LookupTimeout, _time);
        using var storeLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, storeCts.Token);
        var (store, bucketId) = await EnsureStoreAndBucketAsync(storeLinked.Token).ConfigureAwait(false);
        var leaseKey = QueueOwnerEncoding.NodeLeaseKey(deadOwner);
        var reread = await store.TryGetEntryAsync<byte[]>(leaseKey, cancellationToken: storeLinked.Token).ConfigureAwait(false);
        if (!reread.Success || reread.Value.Value is not { } leaseBytes || QueueOwnerEncoding.ParseLease(leaseBytes) is not { } liveLease)
        {
            return;
        }
        var isStopped = string.Equals(liveLease.State, QueueLeaseStates.Stopped, StringComparison.Ordinal);
        var isActive = string.Equals(liveLease.State, QueueLeaseStates.Active, StringComparison.Ordinal);
        if ((!isActive && !isStopped) || liveLease.LeaseVersion < CurrentLeaseVersion)
        {
            return;
        }
        if (reread.Value.Revision != observed.Revision || !string.Equals(liveLease.LeaseId, observed.LeaseId, StringComparison.Ordinal) || liveLease.Seq != observed.Seq)
        {
            var nowStamp = _time.GetTimestamp();
            RecordNodeLease(liveLease, reread.Value.Revision, nowStamp);
            if (!isStopped) { return; }
            observed = new NodeLeaseState(reread.Value.Revision, liveLease.LeaseId, liveLease.Seq, liveLease.State, liveLease.LeaseVersion, nowStamp);
        }

        if (!TryApproveAndFenceTarget(deadOwner, liveLease.LeaseId)) { return; }
        var approved = await RequestTakeoverApprovalsAsync(deadOwner, liveLease.LeaseId, ct).ConfigureAwait(false);
        if (!approved) { return; }

        var eligible = new List<(string DbKey, CachedOwner Entry, string EngineKey, IReadOnlyList<string> Regions)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (dbKey, entry) = items[i];
            var p = entry.Payload;
            if (p.ProjectId is not { Length: > 0 } pid || p.DatabaseName is not { Length: > 0 } dbName || p.DatabaseId is not { Length: > 0 } dbId) { continue; }
            var dbLookup = await _systemStore.GetDatabaseByNameAsync(pid, dbName, ct).ConfigureAwait(false);
            if (dbLookup is not DatabaseInfo info || !string.Equals(info.Id, dbId, StringComparison.Ordinal)) { continue; }
            if (!DatabaseRegions.AllowsRegion(info.Regions, _config.Region)) { continue; }
            eligible.Add((dbKey, entry, SystemStore.ResolveEngineKey(pid, dbName), info.Regions));
        }
        if (eligible.Count == 0) { return; }

        var engineKeys = eligible.Select(static e => e.EngineKey).Distinct(StringComparer.Ordinal).ToList();
        var selfProgress = new Dictionary<string, QueueProgressSnapshot>(engineKeys.Count, StringComparer.Ordinal);
        foreach (var snap in _replication.GetQueueProgress(deadOwner, engineKeys))
        {
            selfProgress[snap.DatabaseKey] = snap;
        }

        var peers = _discovery.GetPeers();
        var peerCandidates = new List<PeerDescriptor>(peers.Count);
        for (var i = 0; i < peers.Count; i++)
        {
            if (!string.Equals(peers[i].Node, deadOwner, StringComparison.Ordinal) && _discovery.IsReachable(peers[i].Node))
            {
                peerCandidates.Add(peers[i]);
            }
        }
        var peerProgress = await FetchPeerProgressAsync(peerCandidates, deadOwner, engineKeys, ct).ConfigureAwait(false);

        var elapsed = isStopped ? TakeoverWait + _time.GetElapsedTime(observed.ObservedAt) : _time.GetElapsedTime(observed.ObservedAt);
        var selfReady = _replication.IsQueueNodeReady;
        var toClaim = new List<(string DbKey, CachedOwner Entry, string EngineKey, List<string> GapPeers)>();
        for (var i = 0; i < eligible.Count; i++)
        {
            var item = eligible[i];
            if (!_dbOwners.TryGetValue(item.DbKey, out var current)
                || current.Payload.Term != item.Entry.Payload.Term
                || !string.Equals(current.Payload.Owner, item.Entry.Payload.Owner, StringComparison.Ordinal))
            {
                continue;
            }
            var selfSnap = selfProgress.GetValueOrDefault(item.EngineKey, new QueueProgressSnapshot(item.EngineKey, -1, -1, -1, -1));
            var preferredRegion = item.Regions.Count > 0 ? item.Regions[0] : string.Empty;
            var preferToNode = string.Equals(current.Payload.State, QueueOwnerStates.Released, StringComparison.Ordinal) ? current.Payload.ToNode : null;
            var rankIndex = ComputeRankIndex(item.EngineKey, item.Regions, preferredRegion, preferToNode, selfReady, selfSnap, peerProgress);
            var requiredWait = TakeoverWait + TimeSpan.FromTicks(StaggerStep.Ticks * rankIndex) + (selfReady ? TimeSpan.Zero : UnreadyExtraStagger);
            if (elapsed >= requiredWait)
            {
                var gapPeers = FindGapPeers(item.EngineKey, selfSnap, peerProgress);
                toClaim.Add((item.DbKey, current, item.EngineKey, gapPeers));
            }
        }
        if (toClaim.Count == 0) { return; }

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = MaxTakeoverConcurrency, CancellationToken = ct };
        await Parallel.ForEachAsync(toClaim, parallelOptions, async (target, token) =>
        {
            if (!HasCommitLease(out _) || HasLegacyPeer() || HasActiveHttpGrant(deadOwner)) { return; }
            if (target.GapPeers.Count > 0)
            {
                using var pullTimer = new CancellationTokenSource(PeerProbeTimeout, _time);
                using var pullLinked = CancellationTokenSource.CreateLinkedTokenSource(token, pullTimer.Token);
                for (var g = 0; g < target.GapPeers.Count; g++)
                {
                    try { _ = await _replication.PullQueueGapsFromPeerAsync(target.GapPeers[g], target.EngineKey, pullLinked.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException or IOException) { }
                }
                if (!HasCommitLease(out _) || HasLegacyPeer() || HasActiveHttpGrant(deadOwner)) { return; }
            }
            if (!_dbOwners.TryGetValue(target.DbKey, out var cur) || cur.Payload.Term != target.Entry.Payload.Term || cur.Revision != target.Entry.Revision) { return; }
            var next = new QueueOwnerPayload(
                QueueOwnerStates.Serving,
                _config.Node,
                _config.Region,
                cur.Payload.Term + 1,
                bucketId,
                cur.Payload.ProjectId,
                cur.Payload.DatabaseId,
                cur.Payload.DatabaseName,
                LeaseVersion: CurrentLeaseVersion,
                LeaseId: _leaseId);
            try
            {
                using var swapTimer = new CancellationTokenSource(SwapTimeout, _time);
                using var swapLinked = CancellationTokenSource.CreateLinkedTokenSource(token, swapTimer.Token);
                var updated = await store.TryUpdateAsync(target.DbKey, QueueOwnerEncoding.Serialize(next), cur.Revision, cancellationToken: swapLinked.Token).ConfigureAwait(false);
                if (updated.Success)
                {
                    ApplyOwner(target.DbKey, next, updated.Value, bucketId, fromNatsDirect: true);
                    LogOwnershipMoved(_logger, target.DbKey, _config.Node, next.Term, "lease_expired");
                }
                else
                {
                    _ = await RefreshFromBrokerAsync(target.DbKey, swapLinked.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is NatsException or TimeoutException or IOException or OperationCanceledException)
            {
                Volatile.Write(ref _owners, null);
            }
        }).ConfigureAwait(false);
    }

    private async Task<bool> RequestTakeoverApprovalsAsync(string deadOwner, string leaseId, CancellationToken ct)
    {
        var peers = _discovery.GetPeers();
        var needed = QuorumCount() - 1;
        if (needed <= 0) { return true; }
        var body = new QueueTakeoverApproveRequest(deadOwner, leaseId, _config.Node, CurrentLeaseVersion);
        var answers = await Task.WhenAll(peers.Select(peer => RequestTakeoverApprovalAsync(peer, body, ct))).ConfigureAwait(false);
        var approvals = 0;
        for (var i = 0; i < answers.Length; i++)
        {
            if (answers[i]) { approvals++; }
        }
        return approvals >= needed && !HasLegacyPeer();
    }

    private async Task<bool> RequestTakeoverApprovalAsync(PeerDescriptor peer, QueueTakeoverApproveRequest body, CancellationToken ct)
    {
        try
        {
            using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            using var request = CreatePeerPost(peer, "internal/queues/approve-takeover", body);
            using var response = await _internalHttp.SendAsync(request, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound) { RecordPeerLeaseVersion(peer.Node, 0); }
                return false;
            }
            var parsed = await response.Content.ReadFromJsonAsync<QueueTakeoverApproveResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false);
            if (parsed is not null) { RecordPeerLeaseVersion(peer.Node, parsed.LeaseVersion); }
            return parsed?.Approved == true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            return false;
        }
    }

    private async Task<List<(PeerDescriptor Peer, bool Ready, Dictionary<string, QueueProgressEntry> Map)>> FetchPeerProgressAsync(
        List<PeerDescriptor> peers, string deadOwner, List<string> engineKeys, CancellationToken ct)
    {
        var output = await Task.WhenAll(peers.Select(peer => FetchSinglePeerProgressAsync(peer, deadOwner, engineKeys, ct))).ConfigureAwait(false);
        return [.. output.Where(static item => item is not null).Select(static item => item!.Value)];
    }

    private async Task<(PeerDescriptor Peer, bool Ready, Dictionary<string, QueueProgressEntry> Map)?> FetchSinglePeerProgressAsync(
        PeerDescriptor peer, string deadOwner, List<string> engineKeys, CancellationToken ct)
    {
        var map = new Dictionary<string, QueueProgressEntry>(engineKeys.Count, StringComparer.Ordinal);
        var ready = false;
        for (var offset = 0; offset < engineKeys.Count; offset += ProgressBatchSize)
        {
            var count = Math.Min(ProgressBatchSize, engineKeys.Count - offset);
            var batch = engineKeys.GetRange(offset, count);
            try
            {
                using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
                using var request = CreatePeerPost(peer, "internal/queues/progress", new QueueProgressRequest(deadOwner, batch));
                using var response = await _internalHttp.SendAsync(request, linked.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound) { RecordPeerLeaseVersion(peer.Node, 0); }
                    return null;
                }
                var parsed = await response.Content.ReadFromJsonAsync<QueueProgressResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false);
                if (parsed is null) { return null; }
                RecordPeerLeaseVersion(peer.Node, parsed.LeaseVersion);
                ready = parsed.Ready;
                for (var i = 0; i < parsed.Entries.Count; i++)
                {
                    map[parsed.Entries[i].DatabaseKey] = parsed.Entries[i];
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
            {
                return null;
            }
        }
        return (peer, ready, map);
    }

    private int ComputeRankIndex(
        string engineKey,
        IReadOnlyList<string> regions,
        string preferredRegion,
        string? preferToNode,
        bool selfReady,
        QueueProgressSnapshot selfSnap,
        List<(PeerDescriptor Peer, bool Ready, Dictionary<string, QueueProgressEntry> Map)> peerProgress)
    {
        var selfPreferred = preferredRegion.Length > 0 && string.Equals(_config.Region, preferredRegion, StringComparison.OrdinalIgnoreCase);
        var selfIsTarget = preferToNode is not null && string.Equals(_config.Node, preferToNode, StringComparison.Ordinal);
        var betterCount = 0;
        for (var i = 0; i < peerProgress.Count; i++)
        {
            var (peer, ready, map) = peerProgress[i];
            if (!DatabaseRegions.AllowsRegion(regions, peer.Region)) { continue; }
            if (!IsNodeLeaseLive(peer.Node)) { continue; }
            var peerSnap = map.TryGetValue(engineKey, out var entry)
                ? new QueueProgressSnapshot(engineKey, entry.RestoreEpoch, entry.OwnerCursor, entry.LastSeq, entry.MaxHlc)
                : new QueueProgressSnapshot(engineKey, -1, -1, -1, -1);
            var peerPreferred = preferredRegion.Length > 0 && string.Equals(peer.Region, preferredRegion, StringComparison.OrdinalIgnoreCase);
            var peerIsTarget = preferToNode is not null && string.Equals(peer.Node, preferToNode, StringComparison.Ordinal);
            if (CompareProgress(ready, peerSnap, peerIsTarget, peerPreferred, peer.Node, selfReady, selfSnap, selfIsTarget, selfPreferred, _config.Node) > 0)
            {
                betterCount++;
            }
        }
        return betterCount;
    }

    private static List<string> FindGapPeers(
        string engineKey,
        QueueProgressSnapshot selfSnap,
        List<(PeerDescriptor Peer, bool Ready, Dictionary<string, QueueProgressEntry> Map)> peerProgress)
    {
        List<string>? gapPeers = null;
        for (var i = 0; i < peerProgress.Count; i++)
        {
            var (peer, _, map) = peerProgress[i];
            if (!map.TryGetValue(engineKey, out var entry) || entry.RestoreEpoch < selfSnap.RestoreEpoch) { continue; }
            if (entry.RestoreEpoch > selfSnap.RestoreEpoch
                || entry.OwnerCursor > selfSnap.OwnerCursor
                || (entry.OwnerCursor == selfSnap.OwnerCursor && (entry.LastSeq > selfSnap.LastSeq || entry.MaxHlc > selfSnap.MaxHlc)))
            {
                gapPeers ??= new List<string>(peerProgress.Count);
                gapPeers.Add(peer.Node);
            }
        }
        return gapPeers ?? [];
    }

    private static int CompareProgress(
        bool readyA, QueueProgressSnapshot a, bool targetA, bool prefA, string nodeA,
        bool readyB, QueueProgressSnapshot b, bool targetB, bool prefB, string nodeB)
    {
        var cmp = readyA.CompareTo(readyB);
        if (cmp != 0) { return cmp; }
        cmp = a.RestoreEpoch.CompareTo(b.RestoreEpoch);
        if (cmp != 0) { return cmp; }
        cmp = a.OwnerCursor.CompareTo(b.OwnerCursor);
        if (cmp != 0) { return cmp; }
        cmp = a.LastSeq.CompareTo(b.LastSeq);
        if (cmp != 0) { return cmp; }
        cmp = a.MaxHlc.CompareTo(b.MaxHlc);
        if (cmp != 0) { return cmp; }
        cmp = targetA.CompareTo(targetB);
        if (cmp != 0) { return cmp; }
        cmp = prefA.CompareTo(prefB);
        if (cmp != 0) { return cmp; }
        return -string.CompareOrdinal(nodeA, nodeB);
    }
}
