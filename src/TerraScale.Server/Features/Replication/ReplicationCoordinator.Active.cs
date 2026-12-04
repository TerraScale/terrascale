using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public int ActiveDatabaseCount => _active.Count;

    public int PullGateCount => _pullGates.Count;

    public int BootstrapGateCount => _bootstrapGates.Count;

    public void SetColdDatabaseChecker(Func<string, bool>? checker) =>
        Volatile.Write(ref _coldChecker, checker);

    public void SetRestoreEpochChecker(Func<string, long>? checker) =>
        Volatile.Write(ref _restoreEpochChecker, checker);

    public bool IsLocallyCold(string databaseKey) =>
        !_engine.IsLocalHot(databaseKey)
        && Volatile.Read(ref _coldChecker) is { } checker
        && checker(databaseKey);

    public bool ShouldWaitForBookmark(string databaseKey, CausalBookmark bookmark) =>
        IsReplicableDatabaseKey(databaseKey)
        && (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            || _discovery.Find(bookmark.OriginNode) is not null
            || _engine.DatabaseExists(databaseKey));

    public async ValueTask<long> LocalRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var authoritative = Volatile.Read(ref _restoreEpochChecker) is { } checker ? checker(databaseKey) : 0L;
        if (IsLocallyCold(databaseKey))
        {
            return authoritative;
        }

        var local = await _engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
        return local switch
        {
            long epoch => Math.Max(epoch, authoritative),
            StorageFailure => authoritative,
        };
    }

    private void OnRemoteApplied(CommittedOpBatch batch)
    {
        if (IsReplicableDatabaseKey(batch.DatabaseKey))
        {
            _active.Touch(batch.DatabaseKey);
        }
    }

    private void OnDatabaseOpened(DatabaseOpenedEvent opened)
    {
        if (!IsReplicableDatabaseKey(opened.DatabaseKey))
        {
            return;
        }

        if (opened.Hydrated)
        {
            _active.RequestCatchUp(opened.DatabaseKey);
        }
        else
        {
            _active.Touch(opened.DatabaseKey);
        }
    }

    private void OnDatabaseDeleted(DatabaseDeletedEvent deleted)
    {
        _active.Remove(deleted.DatabaseKey);
        lock (_pushedLock)
        {
            _lastPushedSeq.Remove(deleted.DatabaseKey);
        }

        Pulse(deleted.DatabaseKey);
    }

    private void SeedActiveFromRecentFiles()
    {
        if (Interlocked.Exchange(ref _seeded, 1) == 1)
        {
            return;
        }

        var cutoff = _timeProvider.GetUtcNow().UtcDateTime - _config.ActiveRetention;
        var now = _timeProvider.GetTimestamp();
        foreach (var (databaseKey, lastWriteUtc) in _engine.EnumerateDatabaseFiles())
        {
            if (lastWriteUtc >= cutoff && IsReplicableDatabaseKey(databaseKey))
            {
                _active.Touch(databaseKey, now);
            }
        }
    }

    private async ValueTask RunCatchUpAsync(CancellationToken cancellationToken)
    {
        var keys = _active.DrainCatchUp();
        if (keys.Count == 0)
        {
            return;
        }

        var peers = _discovery.GetPeers();
        for (var k = 0; k < keys.Count; k++)
        {
            for (var p = 0; p < peers.Count; p++)
            {
                if (_discovery.IsReachable(peers[p].Node))
                {
                    await PullDatabaseAsync(peers[p], keys[k], highWaterHint: -1, cancellationToken);
                }
            }
        }
    }

    private async ValueTask SyncDatabaseFromPeerAsync(PeerDescriptor peer, DatabaseReplicationSummary remote, CancellationToken cancellationToken)
    {
        var databaseKey = remote.DatabaseKey;
        if (IsLocallyCold(databaseKey))
        {
            return;
        }

        var localEpoch = await LocalRestoreEpochAsync(databaseKey, cancellationToken);
        if (remote.RestoreEpoch < localEpoch)
        {
            return;
        }

        if (remote.RestoreEpoch > localEpoch && !await AdoptPeerRestoreAsync(peer, databaseKey, remote.RestoreEpoch, cancellationToken))
        {
            return;
        }

        await PullDatabaseAsync(peer, databaseKey, remote.LastSeq, cancellationToken);
    }

    private async ValueTask<bool> AdoptPeerRestoreAsync(PeerDescriptor peer, string databaseKey, long restoreEpoch, CancellationToken cancellationToken)
    {
        await using var lease = await _bootstrapGates.AcquireAsync(databaseKey, cancellationToken);
        var tempPath = Path.Combine(_config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid()}.restore");
        var downloaded = await _client.DownloadSnapshotAsync(peer, databaseKey, tempPath, cancellationToken);
        try
        {
            var restored = downloaded switch
            {
                SnapshotDownloaded file => await _engine.RestoreFromBackupAsync(databaseKey, file.FilePath, restoreEpoch, cancellationToken),
                PeerUnreachable unreachable => new StorageFailure(unreachable.Reason),
                PeerRejected rejected => (RestoreDatabaseOutcome)new StorageFailure(Describe(rejected)),
            };
            var error = restored switch
            {
                DatabaseRestored => null,
                RestoreBusy busy => $"Restore of {busy.DatabaseKey} deferred: {busy.ActiveReaders} active reader(s).",
                StorageFailure failure => failure.Detail,
            };
            if (error is not null)
            {
                _discovery.Record(peer.Node, error);
                return false;
            }

            _active.Touch(databaseKey);
            Pulse(databaseKey);
            return true;
        }
        finally
        {
            PeerHttpClient.DiscardFile(tempPath);
        }
    }
}
