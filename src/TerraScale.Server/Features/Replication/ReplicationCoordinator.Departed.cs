namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private readonly record struct RemoteProgress(long LastSeq, long RestoreEpoch, IReadOnlyDictionary<string, long>? Origins);

    private async ValueTask<bool> HasEverythingOfRetiredAsync(string retired, string databaseKey, CancellationToken cancellationToken)
    {
        if (_discovery.Find(retired) is not null
            || !_retiringPeers.TryGetValue(retired, out var handedOver)
            || !handedOver
            || !_knownRemoteProgress.TryGetValue((databaseKey, retired), out var left)
            || _index.Get(databaseKey) is not { } mine
            || mine.RestoreEpoch != left.RestoreEpoch)
        {
            return false;
        }

        var read = mine.CursorFor(retired);
        var complete = new HashSet<string>(StringComparer.Ordinal);
        if (TrustsOwnHistory(retired))
        {
            complete.Add(_config.NodeId);
        }

        var peers = await FilterPeersForDatabaseAsync(databaseKey, _discovery.GetPeers(), cancellationToken);
        for (var i = 0; i < peers.Count && LastUnread(left, complete) > read; i++)
        {
            if (await ReadThroughAsync(peers[i], databaseKey, left.RestoreEpoch, cancellationToken) is { } row)
            {
                complete.Add(peers[i].Node);
                read = Math.Max(read, row.CursorFor(retired));
            }
        }

        return LastUnread(left, complete) <= read && _index.Get(databaseKey)?.RestoreEpoch == left.RestoreEpoch;
    }

    private async ValueTask<ChangeIndexRow?> ReadThroughAsync(PeerDescriptor peer, string databaseKey, long restoreEpoch, CancellationToken cancellationToken)
    {
        if (_retiringPeers.ContainsKey(peer.Node) || !_discovery.IsReachable(peer.Node))
        {
            return null;
        }

        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(databaseKey), cancellationToken);
        var page = answered switch
        {
            ChangeIndexPage found when string.Equals(found.Node, peer.Node, StringComparison.Ordinal) => found,
            ChangeIndexPage found => NoteWrongNode(peer, found.Node),
            PeerUnreachable unreachable => NoteUnreachable(peer, unreachable),
            PeerRejected rejected => NoteRejected(peer, rejected),
        };
        return page is { Ready: true, Rows: [var row] }
            && row.RestoreEpoch == restoreEpoch
            && await CatchUpRowAsync(peer, databaseKey, row, cancellationToken)
            && InSyncWith(_index.Get(databaseKey), peer.Node, row)
                ? row
                : null;
    }

    private static long LastUnread(RemoteProgress left, HashSet<string> complete)
    {
        if (left.Origins is not { Count: > 0 } origins || origins.Values.Max() < left.LastSeq)
        {
            return left.LastSeq;
        }

        return origins.Where(origin => !complete.Contains(origin.Key)).Select(static origin => origin.Value).DefaultIfEmpty(0).Max();
    }

    private string[] BehindDepartedOnly(string databaseKey)
    {
        var behind = _index.Peek(databaseKey).Behind;
        return IsRestoreEpochBehind(databaseKey) || Unverified() || Array.Exists(behind, node => _discovery.Find(node) is not null) ? [] : behind;
    }
}
