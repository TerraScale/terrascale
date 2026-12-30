using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PeersAsked;

public readonly record struct PeersUndecided(string Node);

public readonly union PeerCatchUpOutcome(PeersAsked, PeersUndecided);

public sealed partial class ReplicationCoordinator
{
    private static readonly TimeSpan SilentPeerLimit = TimeSpan.FromSeconds(60);

    public bool HearsEveryPeer() => _discovery.GetPeers().All(peer => !_discovery.IsSilentFor(peer.Node, SilentPeerLimit));

    public ValueTask<PeerCatchUpOutcome> CatchUpDatabaseRecordAsync(
        string projectId,
        string database,
        Func<CancellationToken, ValueTask<bool>> isHere,
        CancellationToken cancellationToken) =>
        AskPeersAsync(_discovery.GetPeers(), (peer, token) => CatchUpRecordFromPeerAsync(peer, projectId, database, token), isHere, cancellationToken);

    public async ValueTask<PeerCatchUpOutcome> CatchUpDatabaseContentAsync(
        string databaseKey,
        Func<CancellationToken, ValueTask<bool>> isHere,
        CancellationToken cancellationToken) =>
        await AskPeersAsync(
            await FilterPeersForDatabaseAsync(databaseKey, _discovery.GetPeers(), cancellationToken),
            async (peer, token) => await CatchUpFromPeerAsync(peer, databaseKey, token),
            isHere,
            cancellationToken);

    public ValueTask<PeerCatchUpOutcome> CatchUpFilesAsync(Func<CancellationToken, ValueTask<bool>> isHere, CancellationToken cancellationToken) =>
        AskPeersAsync(_discovery.GetPeers(), (peer, token) => SyncPeerFilesLockedAsync(peer, forceRefreshCursor: true, token), isHere, cancellationToken);

    private async ValueTask<bool> CatchUpRecordFromPeerAsync(PeerDescriptor peer, string projectId, string database, CancellationToken cancellationToken) =>
        await _client.FindDatabaseRecordAsync(peer, projectId, database, cancellationToken) switch
        {
            DatabaseRecordAnswer { Found: false } => true,
            DatabaseRecordAnswer => await PullSystemFromPeerAsync(peer.Node, cancellationToken),
            PeerRouteMissing => await PullSystemFromPeerAsync(peer.Node, cancellationToken),
            PeerUnreachable unreachable => NoteUnreachable(peer, unreachable) is not null,
            PeerRejected => false,
        };

    private async ValueTask<PeerCatchUpOutcome> AskPeersAsync(
        IReadOnlyList<PeerDescriptor> peers,
        Func<PeerDescriptor, CancellationToken, ValueTask<bool>> catchUp,
        Func<CancellationToken, ValueTask<bool>> isHere,
        CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(_config.BookmarkWaitTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var asks = new List<Task<(string Node, bool CaughtUp)>>(peers.Count);
        for (var i = 0; i < peers.Count; i++)
        {
            if (!_discovery.IsSilentFor(peers[i].Node, SilentPeerLimit))
            {
                asks.Add(AskPeerAsync(peers[i], catchUp, linked.Token));
            }
        }

        string? undecided = null;
        await foreach (var finished in Task.WhenEach(asks))
        {
            var (node, caughtUp) = await finished;
            cancellationToken.ThrowIfCancellationRequested();
            if (!caughtUp)
            {
                undecided ??= node;
            }
            else if (await isHere(cancellationToken))
            {
                await linked.CancelAsync();
                await Task.WhenAll(asks);
                return new PeersAsked();
            }
        }

        return undecided is { } silent ? new PeersUndecided(silent) : new PeersAsked();
    }

    private static async Task<(string Node, bool CaughtUp)> AskPeerAsync(
        PeerDescriptor peer,
        Func<PeerDescriptor, CancellationToken, ValueTask<bool>> catchUp,
        CancellationToken cancellationToken)
    {
        try
        {
            return (peer.Node, await catchUp(peer, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (peer.Node, false);
        }
    }
}
