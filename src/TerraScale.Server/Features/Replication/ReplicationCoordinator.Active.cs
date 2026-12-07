using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public int ActiveDatabaseCount => _active.Count;

    public int PullGateCount => _pullGates.Count;

    public int BootstrapGateCount => _bootstrapGates.Count;

    public async ValueTask<LocalColdOutcome> CheckLocalColdAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _coldChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : new LocalNotCold(databaseKey);

    public void SetColdDatabaseChecker(Func<string, CancellationToken, ValueTask<LocalColdOutcome>>? checker) =>
        Volatile.Write(ref _coldChecker, checker);

    public void SetRestoreEpochChecker(Func<string, CancellationToken, ValueTask<PeerCursorOutcome>>? checker) =>
        Volatile.Write(ref _restoreEpochChecker, checker);

    public void SetRestoreAdoptedListener(Func<string, CancellationToken, ValueTask>? listener) =>
        Volatile.Write(ref _restoreAdoptedListener, listener);

    public bool ShouldWaitForBookmark(string databaseKey, CausalBookmark bookmark) =>
        IsReplicableDatabaseKey(databaseKey)
        && (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            || _discovery.Find(bookmark.OriginNode) is not null
            || _engine.DatabaseExists(databaseKey));

    public bool AdmitsUnreplicatedCaller(CausalBookmark bookmark)
    {
        if (bookmark.Hlc <= 0
            || string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            || _discovery.Find(bookmark.OriginNode) is null)
        {
            return false;
        }

        var bookmarkMs = bookmark.Hlc >> HlcLogicalBits;
        var horizonMs = _timeProvider.GetUtcNow().Add(MaxBookmarkSkew).ToUnixTimeMilliseconds();
        return bookmarkMs <= horizonMs;
    }

    public void RequestCatchUp(string databaseKey)
    {
        if (IsReplicableDatabaseKey(databaseKey))
        {
            _active.RequestCatchUp(databaseKey);
        }
    }

    public void ForgetDatabase(string databaseKey)
    {
        _active.Remove(databaseKey);
        ForgetPushCursors([databaseKey]);
    }

    public async ValueTask<RestoreEpochViewOutcome> ReadRestoreEpochViewAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var authoritative = Volatile.Read(ref _restoreEpochChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : 0L;
        var authoritativeEpoch = authoritative switch
        {
            long epoch => epoch,
            StorageFailure => -1L,
        };
        if (authoritativeEpoch < 0)
        {
            return authoritative switch
            {
                long => new StorageFailure($"Authoritative restore epoch of {databaseKey} is unavailable."),
                StorageFailure failure => failure,
            };
        }

        if (_engine.DatabaseExists(databaseKey))
        {
            var local = await _engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
            return local switch
            {
                long epoch => new RestoreEpochView(databaseKey, epoch, authoritativeEpoch, LocallyCold: false, HasPendingTie(databaseKey, epoch)),
                StorageFailure failure => failure,
            };
        }

        var cold = Volatile.Read(ref _coldChecker) is { } coldChecker
            ? await coldChecker(databaseKey, cancellationToken)
            : new LocalNotCold(databaseKey);
        return cold switch
        {
            LocalColdDatabase found => new RestoreEpochView(databaseKey, found.RestoreEpoch, authoritativeEpoch, LocallyCold: true, HasPendingTie(databaseKey, found.RestoreEpoch)),
            LocalNotCold => new RestoreEpochView(databaseKey, 0, authoritativeEpoch, LocallyCold: false, HasPendingTie(databaseKey, 0)),
            StorageFailure failure => failure,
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
            _ledger.DeleteCold(opened.DatabaseKey);
            _active.RequestCatchUp(opened.DatabaseKey);
        }
        else
        {
            _active.Touch(opened.DatabaseKey);
        }
    }

    private void OnDatabaseDeleted(DatabaseDeletedEvent deleted)
    {
        ForgetDatabase(deleted.DatabaseKey);
        _ledger.DeleteCold(deleted.DatabaseKey);
        ForgetPendingTie(deleted.DatabaseKey);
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

    private async ValueTask<bool> SyncDatabaseFromPeerAsync(PeerDescriptor peer, DatabaseReplicationSummary remote, CancellationToken cancellationToken)
    {
        var databaseKey = remote.DatabaseKey;
        var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        var epochs = view switch
        {
            RestoreEpochView found => found,
            StorageFailure failure => RecordEpochFailure(peer, failure),
        };
        if (epochs is not { } current)
        {
            return false;
        }

        if (remote.RestoreEpoch < Math.Max(current.LocalApplied, current.Authoritative))
        {
            return true;
        }

        if (remote.RestoreEpoch > current.LocalApplied)
        {
            if (!await AdoptPeerRestoreAsync(peer, databaseKey, remote.RestoreEpoch, current.LocallyCold, cancellationToken))
            {
                return false;
            }
        }
        else if (current.PendingTieBreak)
        {
            if (!await RetryPendingTieAsync(peer, databaseKey, current.LocallyCold, cancellationToken))
            {
                return false;
            }
        }
        else if (current.LocallyCold)
        {
            if (!ColdCopyBehind(peer.Node, remote))
            {
                return true;
            }

            if (!await HydrateForCatchUpAsync(peer, databaseKey, cancellationToken))
            {
                return false;
            }
        }

        var pulled = await PullDatabaseAsync(peer, databaseKey, remote.LastSeq, cancellationToken);
        return pulled.CaughtUp;
    }

    private bool ColdCopyBehind(string peerNode, DatabaseReplicationSummary remote) =>
        remote.LastSeq > 0
        && (_ledger.ReadCold(remote.DatabaseKey) is not { } cold
            || cold.RestoreEpoch != remote.RestoreEpoch
            || CursorFor(cold.PeerCursors, peerNode) < remote.LastSeq);

    private async ValueTask<bool> HydrateForCatchUpAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var ensured = await _engine.EnsureLocalAsync(databaseKey, cancellationToken);
        var failure = ensured switch
        {
            DbAlreadyLocal => null,
            DbHydrated => null,
            DbNotInColdStore => $"Cold copy of {databaseKey} is missing from the cold store.",
            StorageFailure storage => storage.Detail,
        };
        if (failure is not null)
        {
            _discovery.RecordLocalIssue(peer.Node, failure);
            return false;
        }

        return true;
    }

    public async ValueTask<bool> AdoptRestoreTieWinnerAsync(
        string winnerNode,
        string databaseKey,
        long restoreEpoch,
        long restoredHlc,
        CancellationToken cancellationToken,
        bool registerPending = true)
    {
        var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        var superseded = view switch
        {
            RestoreEpochView current => current.LocalApplied > restoreEpoch || current.Authoritative > restoreEpoch,
            StorageFailure => false,
        };
        if (superseded)
        {
            return true;
        }

        if (registerPending)
        {
            BeginTieAdoption(databaseKey, new PendingTieWinner(restoreEpoch, winnerNode, restoredHlc));
        }

        if (_discovery.Find(winnerNode) is not { } peer)
        {
            _active.RequestCatchUp(databaseKey);
            return false;
        }

        var locallyCold = view switch
        {
            RestoreEpochView found => found.LocallyCold,
            StorageFailure => false,
        };
        return await AdoptPeerRestoreAsync(peer, databaseKey, restoreEpoch, locallyCold, cancellationToken, force: true);
    }

    private RestoreEpochView? RecordEpochFailure(PeerDescriptor peer, StorageFailure failure)
    {
        _discovery.RecordLocalIssue(peer.Node, failure.Detail);
        return null;
    }

    private async ValueTask<bool> AdoptPeerRestoreAsync(
        PeerDescriptor peer,
        string databaseKey,
        long restoreEpoch,
        bool locallyCold,
        CancellationToken cancellationToken,
        bool force = false)
    {
        await using var lease = await _bootstrapGates.AcquireAsync(databaseKey, cancellationToken);
        var recheck = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        if (ShouldSkipRestoreAdoption(recheck, databaseKey, peer.Node, restoreEpoch, force))
        {
            return true;
        }

        var adoptingCold = locallyCold || recheck is RestoreEpochView { LocallyCold: true };

        var tempPath = Path.Combine(_config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.restore");
        var downloaded = await _client.DownloadSnapshotAsync(peer, databaseKey, tempPath, cancellationToken);
        try
        {
            if (downloaded is not SnapshotDownloaded file)
            {
                switch (downloaded)
                {
                    case PeerUnreachable unreachable:
                        _discovery.Record(peer.Node, unreachable.Reason);
                        break;
                    case PeerRejected rejected:
                        RecordRejected(peer, rejected);
                        break;
                    case SnapshotDownloaded:
                        break;
                }

                _active.RequestCatchUp(databaseKey);
                return false;
            }

            var restored = await _engine.RestoreFromBackupAsync(databaseKey, file.FilePath, restoreEpoch, cancellationToken);
            var error = restored switch
            {
                DatabaseRestored => null,
                RestoreBusy busy => $"Restore of {busy.DatabaseKey} deferred: {busy.ActiveReaders} active reader(s).",
                StorageFailure failure => failure.Detail,
            };
            if (error is not null)
            {
                _discovery.RecordLocalIssue(peer.Node, error);
                _active.RequestCatchUp(databaseKey);
                return false;
            }

            if (adoptingCold && Volatile.Read(ref _restoreAdoptedListener) is { } adopted)
            {
                await adopted(databaseKey, cancellationToken);
            }

            SettleTieAdoption(databaseKey, peer.Node, restoreEpoch);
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
