using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    internal static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(12);
    internal static readonly TimeSpan CommitMargin = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan TakeoverWait = LeaseDuration + SafetyMargin;
    private const int StreamNotFound = 10059;
    private static readonly TimeSpan RenewRpcTimeout = TimeSpan.FromMilliseconds(3000);
    private static readonly TimeSpan LeaseRefreshCooldown = TimeSpan.FromSeconds(1);
    private const string FencedLeasesFile = "queue-fenced-leases";
    private const int MaxPersistedFences = 64;

    private readonly Lock _leaseGate = new();
    private readonly Lock _grantGate = new();
    private readonly ConcurrentDictionary<string, NodeLeaseState> _nodeLeases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _leaseRefreshAt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _peerLeaseVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, long> _pendingLeaseSends = new();
    private readonly Dictionary<string, PeerGrantState> _grantedLeases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fencedLeaseKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _fencedLeaseOrder = new();

    private string _leaseId = string.Empty;
    private long _leaseValidUntil;
    private long _leaseCommitUntil;
    private long _leaseGeneration;
    private long _leaseSeq;
    private ulong _leaseRevision;
    private long _watchSyncedAt;
    private int _watchSynced;
    private int _stopping;
    private int _handingOver;
    private int _hasHadNatsLease;
    private int _loggedLegacy;

    private string FencedLeasesPath => Path.Combine(_config.DataDirectory, FencedLeasesFile);

    private static string NewLeaseId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private long ToTicks(TimeSpan duration) => (long)(duration.TotalSeconds * _time.TimestampFrequency);

    private int QuorumCount() => ((_discovery.GetPeers().Count + 1) / 2) + 1;

    private void MarkWatchSynced()
    {
        if (Interlocked.CompareExchange(ref _watchSynced, 1, 0) == 0)
        {
            Volatile.Write(ref _watchSyncedAt, _time.GetTimestamp());
        }
        TrySignalReady();
    }

    private void RecordPeerLeaseVersion(string peerNode, int leaseVersion)
    {
        if (peerNode.Length == 0) { return; }
        _peerLeaseVersions[peerNode] = leaseVersion;
        if (leaseVersion < CurrentLeaseVersion && Interlocked.CompareExchange(ref _loggedLegacy, 1, 0) == 0)
        {
            LogLegacyPeerDetected(_logger, peerNode);
        }
        else if (leaseVersion >= CurrentLeaseVersion && !HasLegacyPeer())
        {
            Volatile.Write(ref _loggedLegacy, 0);
        }
    }

    private bool HasLegacyPeer()
    {
        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (_peerLeaseVersions.TryGetValue(peers[i].Node, out var version) && version < CurrentLeaseVersion)
            {
                return true;
            }
        }
        return false;
    }

    private bool IsPeerKnownLegacy(string node) =>
        _peerLeaseVersions.TryGetValue(node, out var version) && version < CurrentLeaseVersion;

    internal bool IsHandingOver => Volatile.Read(ref _handingOver) != 0;

    internal bool HasCommitLease(out long generation)
    {
        if (_nats is null)
        {
            generation = 0;
            return !_discovery.IsConfigured && Volatile.Read(ref _stopping) == 0;
        }
        if (Volatile.Read(ref _stopping) != 0)
        {
            generation = 0;
            return false;
        }
        var gen = Volatile.Read(ref _leaseGeneration);
        var commitUntil = Volatile.Read(ref _leaseCommitUntil);
        if (gen == 0 || commitUntil == 0)
        {
            generation = 0;
            return false;
        }
        if (_time.GetTimestamp() < commitUntil)
        {
            generation = gen;
            return true;
        }
        ExpireLease(gen, commitUntil);
        generation = 0;
        return false;
    }

    private bool ActivateLease(string leaseId, ulong revision, long seq, long sendStamp, bool viaNats)
    {
        var validUntil = sendStamp + ToTicks(LeaseDuration);
        var commitUntil = sendStamp + ToTicks(LeaseDuration - CommitMargin);
        lock (_leaseGate)
        {
            var now = _time.GetTimestamp();
            if (Volatile.Read(ref _stopping) != 0 || now >= commitUntil || leaseId != _leaseId) { return false; }
            if (revision != 0) { _leaseRevision = revision; }
            _leaseSeq = Math.Max(_leaseSeq, seq);
            var prevCommit = Volatile.Read(ref _leaseCommitUntil);
            var wasExpired = prevCommit == 0 || now >= prevCommit;
            if (wasExpired)
            {
                Interlocked.Increment(ref _leaseGeneration);
                InvalidateLocalOwnedCache();
            }
            if (viaNats) { Volatile.Write(ref _hasHadNatsLease, 1); }
            Volatile.Write(ref _leaseValidUntil, validUntil);
            Volatile.Write(ref _leaseCommitUntil, commitUntil);
        }
        if (viaNats)
        {
            RecordNodeLease(new NodeLeasePayload(_config.Node, _config.Region, leaseId, seq, QueueLeaseStates.Active, CurrentLeaseVersion), revision, sendStamp);
        }
        TrySignalReady();
        return true;
    }

    private void ExpireLease(long expectedGeneration, long? expectedDeadline = null)
    {
        var expired = false;
        lock (_leaseGate)
        {
            if (expectedDeadline is { } deadline && deadline != _leaseCommitUntil) { return; }
            if (expectedGeneration != 0 && Volatile.Read(ref _leaseGeneration) != expectedGeneration) { return; }
            if (Volatile.Read(ref _leaseCommitUntil) != 0 || Volatile.Read(ref _leaseValidUntil) != 0)
            {
                Volatile.Write(ref _leaseValidUntil, 0);
                Volatile.Write(ref _leaseCommitUntil, 0);
                _leaseId = NewLeaseId();
                _pendingLeaseSends.Clear();
                _leaseSeq = 0;
                _leaseRevision = 0;
                expired = true;
            }
            if (expired)
            {
                Volatile.Write(ref _hasHadNatsLease, 0);
            }
            InvalidateLocalOwnedCache();
        }
        if (expired && Volatile.Read(ref _stopping) == 0)
        {
            LogLeaseExpired(_logger);
        }
    }

    private void InvalidateLocalOwnedCache()
    {
        foreach (var (dbKey, entry) in _dbOwners)
        {
            if (entry.LocalLeaseGeneration != 0)
            {
                _dbOwners.TryUpdate(dbKey, entry with { LocalLeaseGeneration = 0 }, entry);
            }
        }
    }

    private void RecordNodeLease(NodeLeasePayload lease, ulong revision, long observedAt)
    {
        _nodeLeases.AddOrUpdate(
            lease.Node,
            static (_, s) => new NodeLeaseState(s.Rev, s.Lease.LeaseId, s.Lease.Seq, s.Lease.State, s.Lease.LeaseVersion, s.Now),
            static (_, existing, s) =>
            {
                if (s.Rev < existing.Revision) { return existing; }
                if (s.Rev == existing.Revision && string.Equals(s.Lease.LeaseId, existing.LeaseId, StringComparison.Ordinal) && s.Lease.Seq <= existing.Seq && string.Equals(s.Lease.State, existing.State, StringComparison.Ordinal))
                {
                    return existing;
                }
                return new NodeLeaseState(s.Rev, s.Lease.LeaseId, s.Lease.Seq, s.Lease.State, s.Lease.LeaseVersion, s.Now);
            },
            (Rev: revision, Lease: lease, Now: observedAt));
    }

    private bool IsNodeLeaseExpired(string node, TimeSpan wait)
    {
        if (_nodeLeases.TryGetValue(node, out var state))
        {
            if (state.LeaseVersion < CurrentLeaseVersion) { return false; }
            if (string.Equals(state.State, QueueLeaseStates.Stopped, StringComparison.Ordinal)) { return true; }
            return string.Equals(state.State, QueueLeaseStates.Active, StringComparison.Ordinal)
                && _time.GetElapsedTime(state.ObservedAt) >= wait;
        }
        return false;
    }

    private bool TryApproveAndFenceTarget(string targetNode, string leaseId)
    {
        if (HasLegacyPeer()) { return false; }
        if (_time.GetElapsedTime(_startedAt) < TakeoverWait) { return false; }
        var now = _time.GetTimestamp();
        lock (_grantGate)
        {
            if (_grantedLeases.TryGetValue(targetNode, out var grant) && now < grant.ExpiresAt)
            {
                return false;
            }
            if (leaseId.Length > 0 && !PersistFenceLocked($"{targetNode}:{leaseId}"))
            {
                return false;
            }
            return true;
        }
    }

    private bool HasActiveHttpGrant(string node)
    {
        var now = _time.GetTimestamp();
        lock (_grantGate)
        {
            return _grantedLeases.TryGetValue(node, out var grant) && now < grant.ExpiresAt;
        }
    }

    private bool IsNodeLeaseLive(string node)
    {
        if (string.Equals(node, _config.Node, StringComparison.Ordinal)) { return HasCommitLease(out _); }
        if (_nodeLeases.TryGetValue(node, out var state))
        {
            return string.Equals(state.State, QueueLeaseStates.Active, StringComparison.Ordinal)
                && _time.GetElapsedTime(state.ObservedAt) < TakeoverWait;
        }
        return _discovery.IsReachable(node);
    }

    private static bool IsMissingBucketError(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is NatsJSApiException js && (js.Error.ErrCode == StreamNotFound || (js.Error.Code == 404 && js.Error.ErrCode != NoMessageFound)))
            {
                return true;
            }
            if (cur is NatsJSApiNoResponseException or NatsNoReplyException)
            {
                return true;
            }
            if (cur is NatsKVException and not (NatsKVKeyNotFoundException or NatsKVKeyDeletedException or NatsKVWrongLastRevisionException))
            {
                return true;
            }
        }
        return false;
    }

    private static string FormatErrorKind(Exception ex, string? phase = null)
    {
        var kind = ex switch
        {
            NatsJSApiException js => $"{nameof(NatsJSApiException)}:{js.Error.Code}/{js.Error.ErrCode}",
            IOException io when io.InnerException is System.Net.Sockets.SocketException sock => $"{nameof(IOException)}:{sock.SocketErrorCode}",
            _ => ex.GetType().Name,
        };
        return phase is { Length: > 0 } ? $"{kind}:{phase}" : kind;
    }

    private async Task RunLeaseLoopAsync(CancellationToken ct)
    {
        var hasHeld = false;
        var consecutiveRenewFailures = 0;
        while (!ct.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
        {
            var renewed = false;
            var sendStamp = _time.GetTimestamp();
            var leaseId = Volatile.Read(ref _leaseId);
            var phase = hasHeld ? "renew" : "acquire";
            try
            {
                using var rpcTimer = new CancellationTokenSource(RenewRpcTimeout, _time);
                using var rpc = CancellationTokenSource.CreateLinkedTokenSource(ct, rpcTimer.Token);
                phase = "store";
                var (store, _) = await EnsureStoreAndBucketAsync(rpc.Token).ConfigureAwait(false);
                var leaseKey = QueueOwnerEncoding.NodeLeaseKey(_config.Node);
                if (!hasHeld)
                {
                    phase = "acquire";
                    hasHeld = await AcquireOwnNatsLeaseAsync(store, leaseKey, rpc.Token).ConfigureAwait(false);
                    renewed = hasHeld;
                }
                else
                {
                    phase = "renew";
                    renewed = await RenewOwnNatsLeaseAsync(store, leaseKey, rpc.Token).ConfigureAwait(false);
                    if (!renewed) { hasHeld = false; }
                }
                if (renewed) { consecutiveRenewFailures = 0; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException)
            {
                if (IsMissingBucketError(ex)) { Volatile.Write(ref _owners, null); }
                if (hasHeld && Volatile.Read(ref _stopping) == 0 && !_lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    consecutiveRenewFailures++;
                    var errorKind = FormatErrorKind(ex, phase);
                    if (consecutiveRenewFailures == 1 && ex is OperationCanceledException or TimeoutException)
                    {
                        LogRenewDelayed(_logger, errorKind);
                    }
                    else
                    {
                        LogRenewFailed(_logger, errorKind);
                    }
                }
            }

            if (!renewed && !ct.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
            {
                var peers = _discovery.GetPeers();
                if (peers.Count == 0)
                {
                    renewed = ActivateLease(leaseId, 0, Volatile.Read(ref _leaseSeq) + 1, sendStamp, viaNats: false);
                }
                else if (Volatile.Read(ref _hasHadNatsLease) != 0 && await RenewViaHttpQuorumAsync(peers, ct).ConfigureAwait(false))
                {
                    renewed = true;
                }
            }

            _ = HasCommitLease(out _);
            if (!ct.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
            {
                if (_failoverTask is not { IsCompleted: false }) { _failoverTask = Task.Run(() => RunFailoverQuietlyAsync(ct), CancellationToken.None); }
            }

            var delay = renewed ? RenewInterval - _time.GetElapsedTime(sendStamp) : TimeSpan.FromMilliseconds(400);
            if (delay <= TimeSpan.Zero) { continue; }
            try { await Task.Delay(delay, _time, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    private async Task RunFailoverQuietlyAsync(CancellationToken ct)
    {
        try { await RunFailoverPassAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException)
        {
            LogUnavailable(_logger, ex.GetType().Name);
        }
    }

    private async Task<bool> AcquireOwnNatsLeaseAsync(INatsKVStore store, string leaseKey, CancellationToken ct)
    {
        string myLeaseId;
        lock (_leaseGate) { myLeaseId = _leaseId; }
        var existing = await store.TryGetEntryAsync<byte[]>(leaseKey, cancellationToken: ct).ConfigureAwait(false);
        if (!existing.Success)
        {
            if (existing.Error is not (NatsKVKeyNotFoundException or NatsKVKeyDeletedException)) { throw existing.Error; }
            var sendStamp = _time.GetTimestamp();
            var payload = new NodeLeasePayload(_config.Node, _config.Region, myLeaseId, 1, QueueLeaseStates.Active, CurrentLeaseVersion);
            var created = await store.TryCreateAsync(leaseKey, QueueOwnerEncoding.Serialize(payload), cancellationToken: ct).ConfigureAwait(false);
            if (!created.Success) { return false; }
            return ActivateLease(myLeaseId, created.Value, 1, sendStamp, viaNats: true);
        }

        var entry = existing.Value;
        var parsed = entry.Value is { } bytes ? QueueOwnerEncoding.ParseLease(bytes) : null;
        if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge || parsed is null)
        {
            var sendStamp = _time.GetTimestamp();
            var payload = new NodeLeasePayload(_config.Node, _config.Region, myLeaseId, 1, QueueLeaseStates.Active, CurrentLeaseVersion);
            var updated = await store.TryUpdateAsync(leaseKey, QueueOwnerEncoding.Serialize(payload), entry.Revision, cancellationToken: ct).ConfigureAwait(false);
            if (!updated.Success) { return false; }
            return ActivateLease(myLeaseId, updated.Value, 1, sendStamp, viaNats: true);
        }

        var canTakeImmediately = string.Equals(parsed.LeaseId, myLeaseId, StringComparison.Ordinal)
            || string.Equals(parsed.State, QueueLeaseStates.Stopped, StringComparison.Ordinal);
        if (!canTakeImmediately)
        {
            RecordNodeLease(parsed, entry.Revision, _time.GetTimestamp());
            if (!IsNodeLeaseExpired(_config.Node, TakeoverWait))
            {
                return false;
            }
        }

        var takeSend = _time.GetTimestamp();
        var nextSeq = parsed.Seq + 1;
        var nextPayload = new NodeLeasePayload(_config.Node, _config.Region, myLeaseId, nextSeq, QueueLeaseStates.Active, CurrentLeaseVersion);
        var took = await store.TryUpdateAsync(leaseKey, QueueOwnerEncoding.Serialize(nextPayload), entry.Revision, cancellationToken: ct).ConfigureAwait(false);
        if (!took.Success) { return false; }
        return ActivateLease(myLeaseId, took.Value, nextSeq, takeSend, viaNats: true);
    }

    private async Task<bool> RenewOwnNatsLeaseAsync(INatsKVStore store, string leaseKey, CancellationToken ct)
    {
        string myLeaseId;
        ulong currentRev;
        long nextSeq;
        long expectedGen;
        lock (_leaseGate)
        {
            myLeaseId = _leaseId;
            currentRev = _leaseRevision;
            nextSeq = _leaseSeq + 1;
            expectedGen = Volatile.Read(ref _leaseGeneration);
        }
        if (currentRev == 0) { return false; }
        var sendStamp = _time.GetTimestamp();
        _pendingLeaseSends.TryAdd(nextSeq, sendStamp);
        TrimPendingSends(nextSeq);
        var payload = new NodeLeasePayload(_config.Node, _config.Region, myLeaseId, nextSeq, QueueLeaseStates.Active, CurrentLeaseVersion);
        var updated = await store.TryUpdateAsync(leaseKey, QueueOwnerEncoding.Serialize(payload), currentRev, cancellationToken: ct).ConfigureAwait(false);
        if (updated.Success)
        {
            return ActivateLease(myLeaseId, updated.Value, nextSeq, sendStamp, viaNats: true);
        }
        var reread = await store.TryGetEntryAsync<byte[]>(leaseKey, cancellationToken: ct).ConfigureAwait(false);
        if (!reread.Success || reread.Value.Value is not { } bytes || QueueOwnerEncoding.ParseLease(bytes) is not { } actual)
        {
            return false;
        }
        if (!string.Equals(actual.LeaseId, myLeaseId, StringComparison.Ordinal))
        {
            bool stillCurrent;
            lock (_leaseGate)
            {
                stillCurrent = string.Equals(_leaseId, myLeaseId, StringComparison.Ordinal)
                    && Volatile.Read(ref _leaseGeneration) == expectedGen;
            }
            if (!stillCurrent)
            {
                return false;
            }
            LogLeaseConflict(_logger, _config.Node);
            ExpireLease(expectedGen);
            return false;
        }
        if (_pendingLeaseSends.TryGetValue(actual.Seq, out var originalSend))
        {
            return ActivateLease(myLeaseId, reread.Value.Revision, actual.Seq, originalSend, viaNats: true);
        }
        return false;
    }

    private void TrimPendingSends(long currentSeq)
    {
        if (_pendingLeaseSends.Count <= 8) { return; }
        foreach (var key in _pendingLeaseSends.Keys)
        {
            if (key < currentSeq - 4) { _pendingLeaseSends.TryRemove(key, out _); }
        }
    }

    private async Task<bool> RenewViaHttpQuorumAsync(IReadOnlyList<PeerDescriptor> peers, CancellationToken ct)
    {
        string myLeaseId;
        long nextSeq;
        lock (_leaseGate)
        {
            if (_hasHadNatsLease == 0) { return false; }
            myLeaseId = _leaseId;
            nextSeq = _leaseSeq + 1;
        }
        var sendStamp = _time.GetTimestamp();
        var reqBody = new QueueLeaseGrantRequest(_config.Node, myLeaseId, nextSeq, CurrentLeaseVersion);
        var needed = (peers.Count + 1) / 2;
        var requests = peers.Select(peer => RequestLeaseGrantAsync(peer, reqBody, ct)).ToArray();
        await foreach (var completed in Task.WhenEach(requests).ConfigureAwait(false))
        {
            if (await completed.ConfigureAwait(false) && --needed == 0)
            {
                return ActivateLease(myLeaseId, 0, nextSeq, sendStamp, viaNats: false);
            }
        }
        return false;
    }

    private async Task<bool> RequestLeaseGrantAsync(PeerDescriptor peer, QueueLeaseGrantRequest body, CancellationToken ct)
    {
        try
        {
            using var timer = new CancellationTokenSource(RenewRpcTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            using var request = CreatePeerPost(peer, "internal/queues/lease", body);
            using var response = await _internalHttp.SendAsync(request, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound) { RecordPeerLeaseVersion(peer.Node, 0); }
                return false;
            }
            var parsed = await response.Content.ReadFromJsonAsync<QueueLeaseGrantResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false);
            if (parsed is not null) { RecordPeerLeaseVersion(peer.Node, parsed.LeaseVersion); }
            return parsed?.Granted == true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            return false;
        }
    }

    internal QueueLeaseGrantResponse HandleLeaseGrant(string peerNode, QueueLeaseGrantRequest request)
    {
        if (!string.Equals(peerNode, request.Node, StringComparison.Ordinal) || string.IsNullOrEmpty(request.LeaseId) || request.LeaseVersion < CurrentLeaseVersion)
        {
            return new QueueLeaseGrantResponse(false, CurrentLeaseVersion, "invalid_request");
        }
        RecordPeerLeaseVersion(peerNode, request.LeaseVersion);
        var fenceKey = $"{request.Node}:{request.LeaseId}";
        var now = _time.GetTimestamp();
        lock (_grantGate)
        {
            if (_fencedLeaseKeys.Contains(fenceKey))
            {
                return new QueueLeaseGrantResponse(false, CurrentLeaseVersion, "lease_fenced");
            }
            if (_grantedLeases.TryGetValue(request.Node, out var existing)
                && string.Equals(existing.LeaseId, request.LeaseId, StringComparison.Ordinal)
                && request.Seq < existing.Seq)
            {
                return new QueueLeaseGrantResponse(false, CurrentLeaseVersion, "stale_seq");
            }
            _grantedLeases[request.Node] = new PeerGrantState(request.LeaseId, request.Seq, now + ToTicks(TakeoverWait));
            return new QueueLeaseGrantResponse(true, CurrentLeaseVersion);
        }
    }

    internal QueueTakeoverApproveResponse HandleApproveTakeover(string peerNode, QueueTakeoverApproveRequest request)
    {
        if (string.IsNullOrEmpty(request.TargetNode) || string.IsNullOrEmpty(request.RequesterNode) || !string.Equals(peerNode, request.RequesterNode, StringComparison.Ordinal))
        {
            return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, Reason: "invalid_request");
        }
        RecordPeerLeaseVersion(peerNode, request.LeaseVersion);
        if (request.LeaseVersion < CurrentLeaseVersion || HasLegacyPeer())
        {
            return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, Reason: "legacy_peer_present");
        }
        if (_time.GetElapsedTime(_startedAt) < TakeoverWait)
        {
            return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, Reason: "startup_grace");
        }
        if (string.Equals(request.TargetNode, _config.Node, StringComparison.Ordinal))
        {
            var holdsLease = HasCommitLease(out _);
            string ownLeaseId;
            lock (_leaseGate) { ownLeaseId = _leaseId; }
            if (holdsLease || string.IsNullOrEmpty(request.LeaseId) || string.Equals(request.LeaseId, ownLeaseId, StringComparison.Ordinal))
            {
                return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, ownLeaseId, "target_lease_active");
            }
        }
        QueueTakeoverApproveResponse? rejected = null;
        var refreshTarget = false;
        var now = _time.GetTimestamp();
        lock (_grantGate)
        {
            if (_grantedLeases.TryGetValue(request.TargetNode, out var grant) && now < grant.ExpiresAt)
            {
                return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, grant.LeaseId, "http_lease_active");
            }
            if (_nodeLeases.TryGetValue(request.TargetNode, out var observed))
            {
                var isStopped = string.Equals(observed.State, QueueLeaseStates.Stopped, StringComparison.Ordinal);
                var isActive = string.Equals(observed.State, QueueLeaseStates.Active, StringComparison.Ordinal);
                if ((!isActive && !isStopped) || observed.LeaseVersion < CurrentLeaseVersion)
                {
                    rejected = new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, observed.LeaseId, "target_not_active_lease");
                    refreshTarget = true;
                }
                else if (request.LeaseId is { Length: > 0 } reqLease && !string.Equals(observed.LeaseId, reqLease, StringComparison.Ordinal))
                {
                    rejected = new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, observed.LeaseId, "lease_id_changed");
                    refreshTarget = true;
                }
                else if (isActive && _time.GetElapsedTime(observed.ObservedAt) < TakeoverWait)
                {
                    return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, observed.LeaseId, "nats_lease_active");
                }
            }
            else if (Volatile.Read(ref _watchSynced) == 0 || _time.GetElapsedTime(Volatile.Read(ref _watchSyncedAt)) < TakeoverWait)
            {
                return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, Reason: "watch_warming");
            }
            else
            {
                rejected = new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, Reason: "target_lease_unknown");
                refreshTarget = true;
            }

            if (rejected is null)
            {
                if (request.LeaseId is { Length: > 0 } fenceLeaseId)
                {
                    var fenceKey = $"{request.TargetNode}:{fenceLeaseId}";
                    if (!PersistFenceLocked(fenceKey))
                    {
                        return new QueueTakeoverApproveResponse(false, CurrentLeaseVersion, fenceLeaseId, "fence_persist_failed");
                    }
                }
                return new QueueTakeoverApproveResponse(true, CurrentLeaseVersion, request.LeaseId);
            }
        }
        if (refreshTarget) { TriggerNodeLeaseRefresh(request.TargetNode); }
        return rejected;
    }

    private void TriggerNodeLeaseRefresh(string targetNode)
    {
        if (_nats is null || targetNode.Length == 0 || Volatile.Read(ref _stopping) != 0) { return; }
        var now = _time.GetTimestamp();
        if (_leaseRefreshAt.TryGetValue(targetNode, out var last) && _time.GetElapsedTime(last) < LeaseRefreshCooldown)
        {
            return;
        }
        _leaseRefreshAt[targetNode] = now;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new CancellationTokenSource(LookupTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token, timer.Token);
                var (store, _) = await EnsureStoreAndBucketAsync(linked.Token).ConfigureAwait(false);
                var reread = await store.TryGetEntryAsync<byte[]>(QueueOwnerEncoding.NodeLeaseKey(targetNode), cancellationToken: linked.Token).ConfigureAwait(false);
                if (reread.Success && reread.Value.Value is { } bytes && QueueOwnerEncoding.ParseLease(bytes) is { } lease)
                {
                    RecordNodeLease(lease, reread.Value.Revision, _time.GetTimestamp());
                }
            }
            catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException) { }
        }, CancellationToken.None);
    }

    private void LoadFencedLeases()
    {
        try
        {
            if (!File.Exists(FencedLeasesPath)) { return; }
            foreach (var raw in File.ReadAllLines(FencedLeasesPath))
            {
                var line = raw.Trim();
                if (line.Length > 0 && _fencedLeaseKeys.Add(line))
                {
                    _fencedLeaseOrder.Enqueue(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool PersistFenceLocked(string fenceKey)
    {
        if (!_fencedLeaseKeys.Add(fenceKey)) { return true; }
        _fencedLeaseOrder.Enqueue(fenceKey);
        while (_fencedLeaseOrder.Count > MaxPersistedFences)
        {
            var removed = _fencedLeaseOrder.Dequeue();
            _fencedLeaseKeys.Remove(removed);
        }
        try
        {
            var tmp = FencedLeasesPath + ".tmp";
            File.WriteAllLines(tmp, _fencedLeaseOrder);
            File.Move(tmp, FencedLeasesPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _fencedLeaseKeys.Remove(fenceKey);
            LogUnavailable(_logger, ex.GetType().Name);
            return false;
        }
    }

    private async Task MarkLeaseStoppedAsync(CancellationToken ct)
    {
        var nats = _nats;
        if (nats is null) { return; }
        string myLeaseId;
        ulong rev;
        long seq;
        lock (_leaseGate)
        {
            myLeaseId = _leaseId;
            rev = _leaseRevision;
            seq = _leaseSeq;
        }
        if (rev == 0) { return; }
        try
        {
            var (store, _) = await EnsureStoreAndBucketAsync(ct).ConfigureAwait(false);
            var leaseKey = QueueOwnerEncoding.NodeLeaseKey(_config.Node);
            var payload = new NodeLeasePayload(_config.Node, _config.Region, myLeaseId, seq + 1, QueueLeaseStates.Stopped, CurrentLeaseVersion);
            var updated = await store.TryUpdateAsync(leaseKey, QueueOwnerEncoding.Serialize(payload), rev, cancellationToken: ct).ConfigureAwait(false);
            if (!updated.Success)
            {
                var reread = await store.TryGetEntryAsync<byte[]>(leaseKey, cancellationToken: ct).ConfigureAwait(false);
                if (reread.Success && reread.Value.Value is { } bytes
                    && QueueOwnerEncoding.ParseLease(bytes) is { } actual
                    && string.Equals(actual.LeaseId, myLeaseId, StringComparison.Ordinal))
                {
                    var retry = new NodeLeasePayload(_config.Node, _config.Region, myLeaseId, actual.Seq + 1, QueueLeaseStates.Stopped, CurrentLeaseVersion);
                    _ = await store.TryUpdateAsync(leaseKey, QueueOwnerEncoding.Serialize(retry), reread.Value.Revision, cancellationToken: ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException) { }
    }

    private HttpRequestMessage CreatePeerPost<T>(PeerDescriptor peer, string relativePath, T body)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url}/{relativePath}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replicationConfig.PeerSecretValue);
        message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replicationConfig.NodeId);
        message.Headers.TryAddWithoutValidation(PlatformReplication.LayoutHeader, PlatformReplication.LocalLayout);
        message.Content = JsonContent.Create(body, options: ServerJson.Options);
        return message;
    }

    private sealed record PeerGrantState(string LeaseId, long Seq, long ExpiresAt);

    private sealed class NodeLeaseState(ulong revision, string leaseId, long seq, string state, int leaseVersion, long observedAt)
    {
        public readonly ulong Revision = revision;
        public readonly string LeaseId = leaseId;
        public readonly long Seq = seq;
        public readonly string State = state;
        public readonly int LeaseVersion = leaseVersion;
        public readonly long ObservedAt = observedAt;
    }

    [LoggerMessage(7416, LogLevel.Information, "Queue node lease renewal delayed ({ErrorKind}); retrying")]
    private static partial void LogRenewDelayed(ILogger logger, string errorKind);
}
