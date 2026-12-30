namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private static readonly TimeSpan RoundPatience = TimeSpan.FromSeconds(2);

    private readonly Dictionary<string, Task> _peerSyncs = new(StringComparer.Ordinal);

    private bool IsBeingRead(string node) => _peerSyncs.TryGetValue(node, out var sync) && !sync.IsCompleted;

    private async ValueTask RunAntiEntropyRoundAsync(bool probeDeparted, CancellationToken cancellationToken)
    {
        await CollectPeerSyncsAsync();
        var peers = CollectSyncTargets(probeDeparted);
        for (var i = 0; i < peers.Count; i++)
        {
            if (IsBeingRead(peers[i].Node))
            {
                continue;
            }

            while (_peerSyncs.Count >= MaxPeerParallelism)
            {
                await Task.WhenAny(_peerSyncs.Values);
                await CollectPeerSyncsAsync();
            }

            _peerSyncs[peers[i].Node] = SyncPeerAndWakeAsync(peers[i], _timeProvider.GetTimestamp(), cancellationToken);
        }

        if (_peerSyncs.Count == 0)
        {
            return;
        }

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(Task.WhenAll(_peerSyncs.Values), Task.Delay(RoundPatience, _timeProvider, patience.Token));
        await patience.CancelAsync();
        await CollectPeerSyncsAsync();
    }

    private async Task SyncPeerAndWakeAsync(PeerDescriptor peer, long started, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            await SyncPeerAsync(peer, cancellationToken);
        }
        finally
        {
            if (_timeProvider.GetElapsedTime(started) >= RoundPatience)
            {
                NoteActivity();
            }
        }
    }

    private async ValueTask CollectPeerSyncsAsync()
    {
        foreach (var (node, sync) in _peerSyncs.Where(static entry => entry.Value.IsCompleted).ToArray())
        {
            _peerSyncs.Remove(node);
            await sync;
        }
    }

    private async ValueTask EndPeerSyncsAsync()
    {
        try
        {
            await Task.WhenAll(_peerSyncs.Values);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPeerSyncsEnded(_logger, ex.Message);
        }

        _peerSyncs.Clear();
    }

    [LoggerMessage(EventId = 7159, Level = LogLevel.Debug, Message = "Reading of other servers ended with the replication loop: {Reason}")]
    private static partial void LogPeerSyncsEnded(ILogger logger, string reason);
}
