using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private const string SettledBucketFile = "queue-owner-bucket";
    private static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SettleRetry = TimeSpan.FromMinutes(1);

    private long _bucketSeenAt;
    private long _settleTriedAt;
    private string? _settledBucket;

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
}
