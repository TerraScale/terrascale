using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private static readonly TimeSpan MaxAdoptionRetryDelay = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, AdoptionRetry> _adoptionRetries = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(string Node, long Epoch), AdoptionRetry>> _outdatedCopies = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, byte> _takingOlder = new(StringComparer.Ordinal);

    private readonly record struct AdoptionRetry(int Attempts, DateTimeOffset NotBefore, DateTimeOffset Since = default);

    public int ActiveDatabaseCount => _active.Count;

    public async ValueTask<LocalColdOutcome> CheckLocalColdAsync(string databaseKey, CancellationToken cancellationToken) =>
        !PlatformReplication.IsStore(databaseKey) && Volatile.Read(ref _coldChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : new LocalNotCold(databaseKey);

    public void SetColdDatabaseChecker(Func<string, CancellationToken, ValueTask<LocalColdOutcome>>? checker) =>
        Volatile.Write(ref _coldChecker, checker);

    public void SetRestoreEpochChecker(Func<string, CancellationToken, ValueTask<PeerCursorOutcome>>? checker) =>
        Volatile.Write(ref _restoreEpochChecker, checker);

    public void SetRestoreAdoptedListener(Func<string, CancellationToken, ValueTask>? listener) =>
        Volatile.Write(ref _restoreAdoptedListener, listener);

    public bool ShouldWaitForBookmark(string databaseKey, CausalBookmark bookmark) =>
        (IsReplicableDatabaseKey(databaseKey)
            && (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
                || _discovery.Find(bookmark.OriginNode) is not null
                || _engine.DatabaseExists(databaseKey)))
        || (string.Equals(databaseKey, FileCatalogStore.BookmarkDatabaseKey, StringComparison.Ordinal)
            && (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
                || _discovery.Find(bookmark.OriginNode) is not null));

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
        _outdatedCopies.TryRemove(databaseKey, out _);
        ForgetPushCursors([databaseKey]);
        ForgetRemoteProgress(databaseKey);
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

        if (_engine.HotCache.Peek(databaseKey) is { State: HotState.Hot } hotSlot)
        {
            return new RestoreEpochView(databaseKey, hotSlot.RestoreEpoch, authoritativeEpoch, LocallyCold: false, HasPendingTie(databaseKey, hotSlot.RestoreEpoch));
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

        var cold = !PlatformReplication.IsStore(databaseKey) && Volatile.Read(ref _coldChecker) is { } coldChecker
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
        if (!IsReplicableDatabaseKey(batch.DatabaseKey))
        {
            return;
        }

        _active.Touch(batch.DatabaseKey);
        if (batch.Entries.Count == 0)
        {
            return;
        }

        NoteActivity();

        if (string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            var seq = 0L;
            var maxHlc = 0L;
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                seq = Math.Max(seq, batch.Entries[i].Seq);
                maxHlc = Math.Max(maxHlc, batch.Entries[i].Hlc);
            }

            NoteSystemSummary(seq, maxHlc);
            InvalidateRegionsIfSystemChanged(batch.Entries);
        }
        else if (IsTenantKey(batch.DatabaseKey) && !_unfinished.Contains(batch.DatabaseKey))
        {
            _index.NoteChange(batch.DatabaseKey, batch.Entries);
        }

        Pulse(batch.DatabaseKey);
    }

    private void OnDatabaseOpened(DatabaseOpenedEvent opened)
    {
        if (!IsReplicableDatabaseKey(opened.DatabaseKey))
        {
            return;
        }

        if (opened.Hydrated)
        {
            _index.NoteResidency(opened.DatabaseKey, cold: false);
            _active.RequestCatchUp(opened.DatabaseKey);
        }
        else if (_index.Ready)
        {
            _active.Touch(opened.DatabaseKey);
        }
    }

    private void OnDatabaseCreated(DatabaseCreatedEvent created)
    {
        if (!IsTenantKey(created.DatabaseKey))
        {
            return;
        }

        ClearUnfinished(created.DatabaseKey);
        _index.NoteCreated(created.DatabaseKey);
    }

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        NoteFetchDeleted(deleted.DatabaseKey);
        _refusedPushes.TryRemove(deleted.DatabaseKey, out _);
        foreach (var failed in _queueCopyFailures.Keys)
        {
            if (failed.EndsWith($"\n{deleted.DatabaseKey}", StringComparison.Ordinal))
            {
                _queueCopyFailures.TryRemove(failed, out _);
            }
        }

        _missing.TryRemove(deleted.DatabaseKey, out _);
        ForgetDatabase(deleted.DatabaseKey);
        _index.Remove(deleted.DatabaseKey);
        OpLogHolds.Forget(deleted.DatabaseKey);
        ForgetPendingTie(deleted.DatabaseKey);
        ForgetAwaitingAdoption(deleted.DatabaseKey);
        InvalidateRegionCache(deleted.DatabaseKey);
        Pulse(deleted.DatabaseKey);
        OweAllPeers();
        NoteActivity();
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent restored)
    {
        OpLogHolds.Forget(restored.DatabaseKey);
        if (IsTenantKey(restored.DatabaseKey))
        {
            _index.NoteRestored(restored.DatabaseKey, restored.RestoreEpoch, restored.LastSeq);
            ClearAdoptedIfCurrent(restored.DatabaseKey, restored.RestoreEpoch);
        }

        OweAllPeers();
        NoteActivity();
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

    private async ValueTask<bool> SyncDatabaseFromPeerAsync(PeerDescriptor peer, DatabaseReplicationSummary remote, CancellationToken cancellationToken)
    {
        var databaseKey = remote.DatabaseKey;
        var row = ToRow(remote);
        RecordRemoteProgress(peer.Node, row);
        var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        var epochs = view switch
        {
            RestoreEpochView found => found,
            StorageFailure failure => RecordEpochFailure(peer, failure),
        };
        if (epochs is not { } current)
        {
            NoteRemoteRow(peer.Node, row);
            return false;
        }

        TrackAdoption(current, peer.Node, remote.RestoreEpoch);
        if (remote.RestoreEpoch < Math.Max(current.LocalApplied, current.Authoritative))
        {
            _index.RemoveBehind(databaseKey, peer.Node);
            return true;
        }

        if (remote.RestoreEpoch > current.LocalApplied)
        {
            if (!await AdoptPeerRestoreAsync(peer, databaseKey, remote.RestoreEpoch, current.LocallyCold, cancellationToken))
            {
                NoteRemoteRow(peer.Node, row);
                return false;
            }

            if (HoldsOutdatedCopy(peer.Node, databaseKey, remote.RestoreEpoch))
            {
                if (!_engine.DatabaseExists(databaseKey) && !current.LocallyCold)
                {
                    NoteRemoteRow(peer.Node, row);
                    return false;
                }

                _index.RemoveBehind(databaseKey, peer.Node);
                return true;
            }
        }
        else if (current.PendingTieBreak)
        {
            if (!await RetryPendingTieAsync(peer, databaseKey, current.LocallyCold, cancellationToken))
            {
                NoteRemoteRow(peer.Node, row);
                return false;
            }
        }
        else if (current.LocallyCold)
        {
            NoteRemoteRow(peer.Node, row);
            return true;
        }

        var pulled = await PullDatabaseAsync(peer, databaseKey, remote.LastSeq, cancellationToken);
        if (pulled.CaughtUp)
        {
            _index.RemoveBehind(databaseKey, peer.Node);
        }
        else
        {
            NoteRemoteRow(peer.Node, row);
        }

        return pulled.CaughtUp;
    }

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

    private void DelayAdoption(string databaseKey)
    {
        _adoptionRetries[databaseKey] = NextAdoptionRetry(_adoptionRetries.TryGetValue(databaseKey, out var previous) ? previous.Attempts + 1 : 1);
    }

    private bool TakesOlder(string databaseKey) => _takingOlder.ContainsKey(databaseKey);

    private bool HoldsOutdatedCopy(string node, string databaseKey, long restoreEpoch) =>
        !TakesOlder(databaseKey)
        && _outdatedCopies.TryGetValue(databaseKey, out var copies)
        && copies.TryGetValue((node, restoreEpoch), out var retry)
        && _timeProvider.GetUtcNow() < retry.NotBefore;

    private bool RefusedCopyOf(string node, string databaseKey) =>
        _outdatedCopies.TryGetValue(databaseKey, out var copies)
        && copies.Any(copy => string.Equals(copy.Key.Node, node, StringComparison.Ordinal) && _timeProvider.GetUtcNow() < copy.Value.NotBefore);

    private void NoteOutdatedCopy(string node, string databaseKey, long restoreEpoch)
    {
        var copies = _outdatedCopies.GetOrAdd(databaseKey, static _ => new());
        var known = copies.TryGetValue((node, restoreEpoch), out var previous);
        copies[(node, restoreEpoch)] = NextAdoptionRetry(previous.Attempts + 1) with { Since = known ? previous.Since : _timeProvider.GetUtcNow() };
        ForgetPendingTie(databaseKey);
    }

    private long RefuseOutdated(string node, string databaseKey)
    {
        NoteOutdatedCopy(node, databaseKey, 0);
        return -1L;
    }

    private AdoptionRetry NextAdoptionRetry(int attempts) =>
        new(attempts, _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(MaxAdoptionRetryDelay.TotalSeconds, 5 * Math.Pow(2, Math.Min(attempts - 1, 10)))));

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
        if (IsTenantKey(databaseKey) && !await IsLocalRegionAllowedAsync(databaseKey, cancellationToken))
        {
            ForgetAwaitingAdoption(databaseKey);
            return true;
        }

        if (HoldsOutdatedCopy(peer.Node, databaseKey, restoreEpoch))
        {
            return true;
        }

        if (_adoptionRetries.TryGetValue(databaseKey, out var retry) && _timeProvider.GetUtcNow() < retry.NotBefore)
        {
            _active.RequestCatchUp(databaseKey);
            return false;
        }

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
                        RecordUnreachable(unreachable);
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

            var restored = await _engine.RestoreFromBackupAsync(databaseKey, file.FilePath, restoreEpoch, RestoreAdmission.Adoption(tieWinner: force) with { TakesOlder = TakesOlder(databaseKey) }, cancellationToken);
            if (restored is RestoreOutdated)
            {
                NoteOutdatedCopy(peer.Node, databaseKey, restoreEpoch);
                return true;
            }

            var (error, settledEpoch, discarded) = restored switch
            {
                DatabaseRestored done => ((string?)null, restoreEpoch, done.DiscardedWrites),
                RestoreSuperseded superseded => (null, superseded.CurrentEpoch, 0L),
                RestoreOutdated => (null, restoreEpoch, 0L),
                RestoreBusy busy => ($"Restore of {busy.DatabaseKey} deferred: {busy.ActiveReaders} active reader(s).", restoreEpoch, 0L),
                StorageFailure failure => (failure.Detail, restoreEpoch, 0L),
            };
            if (error is not null)
            {
                _discovery.RecordLocalIssue(peer.Node, error);
                DelayAdoption(databaseKey);
                _active.RequestCatchUp(databaseKey);
                return false;
            }

            _adoptionRetries.TryRemove(databaseKey, out _);
            if (adoptingCold && Volatile.Read(ref _restoreAdoptedListener) is { } adopted)
            {
                await adopted(databaseKey, CancellationToken.None);
            }

            RecordAdoptionDiscard(databaseKey, settledEpoch, discarded);
            SettleTieAdoption(databaseKey, peer.Node, settledEpoch);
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
