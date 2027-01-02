namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    internal const int MaxRelayTargets = 256;
    private const int RelayConcurrency = 8;

    private static ulong ReceiverScore(string databaseKey, string node)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in databaseKey) { hash = (hash ^ c) * 1099511628211UL; }
        foreach (var c in node) { hash = (hash ^ c) * 1099511628211UL; }
        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        return hash ^ (hash >> 33);
    }

    private string[]? RelayTargets(IReadOnlyList<PeerDescriptor> peers, int index, HashSet<string>? covered)
    {
        var peer = peers[index];
        if (string.IsNullOrWhiteSpace(peer.Region) || peer.Region == _config.Region || !_client.SupportsRelay(peer.Node))
        {
            return null;
        }

        var limit = _client.RelayLimit(peer.Node);
        if (limit == 0) { return null; }
        List<string>? targets = null;
        for (var i = index + 1; i < peers.Count; i++)
        {
            var other = peers[i];
            if (other.Region == peer.Region && covered?.Contains(other.Node) != true
                && _discovery.IsReachable(other.Node) && _client.SupportsRelay(other.Node))
            {
                (targets ??= []).Add(other.Node);
                if (targets.Count == limit) { break; }
            }
        }

        return targets?.ToArray();
    }

    internal bool ValidRelay(ReplicationPushRequest request, string sender)
    {
        if (request.RelayTargets is null && request.RelayedBy is null) { return true; }
        if (!IsTenantKey(request.DatabaseKey) || string.IsNullOrWhiteSpace(sender)
            || string.IsNullOrWhiteSpace(_config.Region)
            || _discovery.Find(request.SourceNode) is not { } source || source.Region == _config.Region)
        {
            return false;
        }

        if (request.RelayTargets is not { } targets)
        {
            return request.RelayedBy == sender && _discovery.Find(sender)?.Region == _config.Region;
        }

        return request.RelayedBy is null && request.SourceNode == sender && targets.Length is > 0 and <= MaxRelayTargets
            && targets.Distinct(StringComparer.Ordinal).Count() == targets.Length
            && targets.All(node => !string.IsNullOrWhiteSpace(node) && node != _config.NodeId && _discovery.Find(node)?.Region == _config.Region);
    }

    internal async ValueTask<bool> ForwardAsync(ReplicationPushRequest request, bool local, CancellationToken cancellationToken)
    {
        if (request.RelayTargets is not { } targets) { return false; }
        var peers = await FilterPeersForDatabaseAsync(request.DatabaseKey, _discovery.GetPeers(), cancellationToken);
        var forwarded = request with { RelayTargets = null, RelayedBy = local ? _config.NodeId : null };
        var encoded = ReplicationCompression.EncodeJson(forwarded);
        var failed = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = RelayConcurrency, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(targets, options, async (node, token) =>
        {
            var peer = peers.FirstOrDefault(p => p.Node == node);
            if (peer is null || (local && peer.Region != _config.Region))
            {
                Interlocked.Exchange(ref failed, 1);
                return;
            }
            var outcome = await _client.PushOpsEncodedAsync(peer, encoded, token);
            if (outcome is ReplicationPushResponse { Deferred: 0 } response && response.Node == node && response.DatabaseKey == request.DatabaseKey)
            {
                return;
            }

            if (!local) { OwePeer(node); }
            Interlocked.Exchange(ref failed, 1);
        });
        return failed == 0;
    }
}
