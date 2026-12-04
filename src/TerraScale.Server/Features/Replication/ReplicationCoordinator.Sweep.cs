namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan StartupSweepWindow = TimeSpan.FromHours(24);

    private readonly Dictionary<string, ReplicationStatusResponse> _peerViews = new(StringComparer.Ordinal);
    private long _lastSweepTouched;

    public bool IsCaughtUpByPeers(string databaseKey, long localLastSeq)
    {
        var peers = _discovery.GetPeers();
        lock (_gate)
        {
            for (var i = 0; i < peers.Count; i++)
            {
                if (!_discovery.IsReachable(peers[i].Node) || !_peerViews.TryGetValue(peers[i].Node, out var view))
                {
                    continue;
                }

                for (var d = 0; d < view.Databases.Count; d++)
                {
                    var summary = view.Databases[d];
                    if (!string.Equals(summary.DatabaseKey, databaseKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var cursor = 0L;
                    for (var c = 0; c < summary.PeerCursors.Count; c++)
                    {
                        if (string.Equals(summary.PeerCursors[c].PeerNode, _config.NodeId, StringComparison.Ordinal))
                        {
                            cursor = summary.PeerCursors[c].LastSeq;
                        }
                    }

                    if (cursor < localLastSeq)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private void RememberPeerView(string node, ReplicationStatusResponse view)
    {
        lock (_gate)
        {
            _peerViews[node] = view;
        }
    }

    public long LastCatalogSweepTouched => Interlocked.Read(ref _lastSweepTouched);

    public async Task CatalogSweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_config.CatalogSweepInterval, _timeProvider);
        var startup = true;
        do
        {
            var touched = RunCatalogSweep(startup);
            Interlocked.Exchange(ref _lastSweepTouched, touched);
            if (touched > 0)
            {
                LogCatalogSweep(_logger, touched, startup);
            }

            startup = false;
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    public int RunCatalogSweep(bool startup)
    {
        var outageStart = _discovery.ConsumeOutageWindowStart();
        DateTimeOffset? since = startup
            ? _timeProvider.GetUtcNow() - StartupSweepWindow
            : outageStart is { } start ? start - _config.ActiveRetention : null;
        if (since is not { } cutoff || _discovery.GetPeers().Count == 0)
        {
            return 0;
        }

        var cutoffUtc = cutoff.UtcDateTime;
        var now = _timeProvider.GetTimestamp();
        var touched = 0;
        foreach (var (databaseKey, lastWriteUtc) in _engine.EnumerateDatabaseFiles())
        {
            if (lastWriteUtc >= cutoffUtc && IsReplicableDatabaseKey(databaseKey))
            {
                _active.Touch(databaseKey, now);
                touched++;
            }
        }

        if (!startup && touched > 0)
        {
            foreach (var (databaseKey, lastWriteUtc) in _engine.EnumerateDatabaseFiles())
            {
                if (lastWriteUtc >= cutoffUtc && IsReplicableDatabaseKey(databaseKey))
                {
                    _active.RequestCatchUp(databaseKey);
                }
            }
        }

        return touched;
    }

    [LoggerMessage(EventId = 7111, Level = LogLevel.Information, Message = "Replication catalog sweep marked {Touched} database(s) active (startup: {Startup})")]
    private static partial void LogCatalogSweep(ILogger logger, int touched, bool startup);
}
