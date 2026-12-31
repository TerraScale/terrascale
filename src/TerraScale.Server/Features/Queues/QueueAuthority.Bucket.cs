using System.Security.Cryptography;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using NATS.Net;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private const string SettledBucketFile = "queue-owner-bucket";
    private const int NoMessageFound = 10037;
    private static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SettleRetry = TimeSpan.FromMinutes(1);

    private long _bucketSeenAt;
    private long _settleTriedAt;
    private string? _settledBucket;
    private INatsJSStream? _ownersStream;

    private string SettledBucketPath => Path.Combine(_config.DataDirectory, SettledBucketFile);

    private void SetBucket(string bucketId)
    {
        Volatile.Write(ref _bucketSeenAt, _time.GetTimestamp());
        Volatile.Write(ref _settleTriedAt, _time.GetTimestamp());
        Volatile.Write(ref _bucketId, bucketId);
    }

    private void RestartWatch()
    {
        var previous = Interlocked.Exchange(ref _watchRestart, new CancellationTokenSource());
        previous.Cancel();
        previous.Dispose();
    }

    private bool IsBucketSettled(string bucketId)
    {
        if (_discovery.GetPeers().Count == 0) { return true; }
        var settled = Volatile.Read(ref _settledBucket);
        if (settled is null)
        {
            try { settled = File.Exists(SettledBucketPath) ? File.ReadAllText(SettledBucketPath).Trim() : string.Empty; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            Volatile.Write(ref _settledBucket, settled);
        }
        return bucketId.Length > 0 && string.Equals(settled, bucketId, StringComparison.Ordinal);
    }

    private async Task SettleBucketAsync(string bucketId, CancellationToken ct)
    {
        if (IsBucketSettled(bucketId)
            || _time.GetElapsedTime(Volatile.Read(ref _bucketSeenAt)) < SettleAfter
            || _time.GetElapsedTime(Volatile.Read(ref _settleTriedAt)) < SettleRetry
            || !_rewriteQueue.IsEmpty)
        {
            return;
        }
        Volatile.Write(ref _settleTriedAt, _time.GetTimestamp());
        var answers = await AskPeersAsync(QueueOwnerEncoding.BucketMetaKey, ct).ConfigureAwait(false);
        if (answers.Any(static answer => answer is null) || !string.Equals(Volatile.Read(ref _bucketId), bucketId, StringComparison.Ordinal)) { return; }
        try
        {
            var temporary = SettledBucketPath + ".tmp";
            await File.WriteAllTextAsync(temporary, bucketId, ct).ConfigureAwait(false);
            File.Move(temporary, SettledBucketPath, overwrite: true);
            Volatile.Write(ref _settledBucket, bucketId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogUnavailable(_logger, ex.GetType().Name);
        }
    }

    private Task<QueueKnownResponse?[]> AskPeersAsync(string dbKey, CancellationToken ct) =>
        Task.WhenAll(_discovery.GetPeers().Select(peer => AskPeerAsync(peer, dbKey, ct)));

    private async Task<QueueKnownResponse?> AskPeerAsync(PeerDescriptor peer, string dbKey, CancellationToken ct)
    {
        try
        {
            using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            using var request = CreatePeerRequest(HttpMethod.Get, peer, $"internal/queues/known?key={Uri.EscapeDataString(dbKey)}");
            using var response = await _internalHttp.SendAsync(request, linked.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<QueueKnownResponse>(ServerJson.Options, linked.Token).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    private void OnBucketChanged(string newBucketId)
    {
        foreach (var (dbKey, entry) in _dbOwners)
        {
            _dbOwners.TryUpdate(dbKey, entry with { Revision = 0, BucketId = newBucketId }, entry);
            if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal)) { EnqueueRewrite(dbKey); }
        }
    }

    private async Task<INatsKVStore> OpenOrCreateStoreAsync(CancellationToken ct)
    {
        var store = Volatile.Read(ref _owners);
        if (store is null)
        {
            var kv = _nats!.CreateKeyValueStoreContext();
            try { store = await kv.CreateStoreAsync(new NatsKVConfig(BucketName) { NumberOfReplicas = Replicas }, ct).ConfigureAwait(false); }
            catch (NatsJSApiException ex) when (ex.Error.Code is 400 or 409) { store = await kv.GetStoreAsync(BucketName, ct).ConfigureAwait(false); }
            Volatile.Write(ref _owners, store);
        }
        return store;
    }

    private async Task<bool> HasNoOwnerOnLeaderAsync(string dbKey, CancellationToken ct)
    {
        var stream = Volatile.Read(ref _ownersStream);
        if (stream is null)
        {
            stream = await _nats!.CreateJetStreamContext().GetStreamAsync("KV_" + BucketName, cancellationToken: ct).ConfigureAwait(false);
            Volatile.Write(ref _ownersStream, stream);
        }

        try
        {
            var last = await stream.GetAsync(new StreamMsgGetRequest { LastBySubj = $"$KV.{BucketName}.{dbKey}" }, ct).ConfigureAwait(false);
            return last.Message.Data.IsEmpty;
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == NoMessageFound)
        {
            return true;
        }
    }

    private async Task<(INatsKVStore Store, string BucketId)> EnsureStoreAndBucketAsync(CancellationToken ct)
    {
        var store = await OpenOrCreateStoreAsync(ct).ConfigureAwait(false);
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

    private async Task RewriteOwnedEntryAsync(INatsKVStore store, string dbKey, string bucketId, CancellationToken ct)
    {
        if (!_dbOwners.TryGetValue(dbKey, out var known) || !string.Equals(known.Payload.Owner, _config.Node, StringComparison.Ordinal)) { return; }
        if (known.Draining) { return; }
        var hasLease = HasCommitLease(out _);

        var desired = known.Payload with
        {
            BucketId = bucketId,
            LeaseVersion = hasLease && QueueOwnerEncoding.IsServing(known.Payload) ? CurrentLeaseVersion : known.Payload.LeaseVersion,
            LeaseId = hasLease && QueueOwnerEncoding.IsServing(known.Payload) ? _leaseId : known.Payload.LeaseId,
        };
        var desiredRank = QueueOwnerEncoding.StateRank(desired.State);
        var bytes = QueueOwnerEncoding.Serialize(desired);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var created = await store.TryCreateAsync(dbKey, bytes, cancellationToken: ct).ConfigureAwait(false);
            if (created.Success) { ApplyOwner(dbKey, desired, created.Value, bucketId, fromNatsDirect: true); return; }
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
            var sameServingOwner = existing is not null
                && existing.Term == desired.Term
                && string.Equals(existing.Owner, _config.Node, StringComparison.Ordinal)
                && QueueOwnerEncoding.IsServing(existing)
                && QueueOwnerEncoding.IsServing(desired)
                && (existing.LeaseVersion < desired.LeaseVersion || !string.Equals(existing.LeaseId, desired.LeaseId, StringComparison.Ordinal));
            if (existing is null || desired.Term > existing.Term || (desired.Term == existing.Term && desiredRank > QueueOwnerEncoding.StateRank(existing.State)) || sameServingOwner)
            {
                var updated = await store.TryUpdateAsync(dbKey, bytes, entry.Revision, cancellationToken: ct).ConfigureAwait(false);
                if (updated.Success) { ApplyOwner(dbKey, desired, updated.Value, bucketId, fromNatsDirect: true); return; }
                continue;
            }
            var entryBucket = string.IsNullOrEmpty(existing.BucketId) ? bucketId : existing.BucketId;
            ApplyOwner(dbKey, existing with { BucketId = entryBucket }, entry.Revision, entryBucket, fromNatsDirect: true);
            if (!string.Equals(existing.Owner, _config.Node, StringComparison.Ordinal)) { LogRewriteConflict(_logger, dbKey, existing.Owner, existing.Term); }
            return;
        }
    }

    [LoggerMessage(7419, LogLevel.Warning, "Queue owner maintenance failed ({ErrorKind})")]
    private static partial void LogMaintenanceFailed(ILogger logger, string errorKind);
}
