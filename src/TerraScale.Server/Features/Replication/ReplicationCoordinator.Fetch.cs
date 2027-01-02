using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct DatabaseRecorded(
    string DatabaseKey,
    string RecordId,
    IReadOnlyList<string>? Regions = null,
    bool PendingTemplate = false,
    bool NeverUsed = false);

public readonly record struct DatabaseUnrecorded(string DatabaseKey);

public readonly union DatabaseRecordOutcome(DatabaseRecorded, DatabaseUnrecorded, StorageFailure);

public readonly record struct PeerHolds(PeerDescriptor Peer, ChangeIndexRow Row);

public readonly record struct PeerHoldsNothing(string Node, bool LostData = false);

public readonly record struct PeerCannotTell(string Node);

public readonly union PeerHoldAnswer(PeerHolds, PeerHoldsNothing, PeerCannotTell);

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan HoldsQuestionTimeout = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan OlderCopyAfter = TimeSpan.FromMinutes(1);

    private readonly UnfinishedCopies _unfinished;
    private string? _startupFailure;
    private readonly ConcurrentDictionary<string, StrongBox<int>> _fetchDeletes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, long>> _refusedPushes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _smallFetches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PeerSystemSeen> _peerSystemSeq = new(StringComparer.Ordinal);
    private Func<string, CancellationToken, ValueTask<DatabaseRecordOutcome>>? _recordChecker;

    public bool IsUnfinished(string databaseKey) => _unfinished.Contains(databaseKey);

    public bool HoldsCompleteCopy(string databaseKey) => !IsTenantKey(databaseKey) || (Volatile.Read(ref _startupFailure) is null && HoldsCopy(databaseKey));

    public bool RefusePush(string databaseKey, string sourceNode, long throughSeq)
    {
        if (HoldsCompleteCopy(databaseKey))
        {
            return false;
        }

        var refused = _refusedPushes.GetOrAdd(databaseKey, static _ => new ConcurrentDictionary<string, long>(StringComparer.Ordinal));
        refused.AddOrUpdate(sourceNode, static (_, seq) => seq, static (_, current, seq) => Math.Max(current, seq), throughSeq);
        _ = SharedCatchUp(databaseKey);
        if (!HoldsCompleteCopy(databaseKey))
        {
            return true;
        }

        refused.TryRemove(new KeyValuePair<string, long>(sourceNode, throughSeq));
        return false;
    }

    public void SetDatabaseRecordChecker(Func<string, CancellationToken, ValueTask<DatabaseRecordOutcome>>? checker)
    {
        Volatile.Write(ref _recordChecker, checker);
        InvalidateRegionCache();
    }

    private async ValueTask<DatabaseRecordOutcome> CheckRecordedAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _recordChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : new DatabaseRecorded(databaseKey, string.Empty);

    public string? StartupFailure => Volatile.Read(ref _startupFailure);

    private void AccountForLedger()
    {
        if (_unfinished.FormatWriteFailure is { } formatFailure)
        {
            LogLedgerFormatFailed(_logger, formatFailure);
        }

        var lostAt = _unfinished.Start switch
        {
            LedgerOpened => null,
            LedgerCreated created => NoteLedgerCreated(created),
            LedgerLost lost => lost.LedgerPath,
            LedgerSetAside aside => NoteLedgerSetAside(aside),
            LedgerUnusable unusable => FailStartup(
                $"the unfinished copy ledger at '{unusable.LedgerPath}' cannot be read ({unusable.Detail}) and the format marker '{UnfinishedCopies.FormatFileName}' "
                + "that proves this node kept a ledger before is missing, so partial copies cannot be told from complete ones. Rename the ledger (and its -wal and -shm) "
                + $"within the same directory, create an empty file named '{UnfinishedCopies.FormatFileName}' next to it, and start the node again; it then fetches "
                + "every local copy it cannot prove complete from its peers"),
        };
        if (lostAt is null)
        {
            return;
        }

        var marked = 0;
        foreach (var (databaseKey, _) in _engine.EnumerateDatabaseFiles())
        {
            if (!IsTenantKey(databaseKey) || _index.Get(databaseKey) is not null || _unfinished.Contains(databaseKey))
            {
                continue;
            }

            if (_unfinished.Mark(databaseKey, UnfinishedCopies.UnknownRecord) is UnfinishedWriteFailed failed)
            {
                FailStartup(
                    $"the unfinished copy ledger at '{lostAt}' was missing and {databaseKey} could not be recorded as unfinished ({failed.Detail}). "
                    + "Make the replication state directory writable (disk space, permissions) and start the node again; it then records the copies again");
                return;
            }

            marked++;
        }

        if (_unfinished.CompleteRecovery() is UnfinishedWriteFailed failure)
        {
            FailStartup($"the unfinished copy ledger at '{lostAt}' could not finish recovery ({failure.Detail}). Recovery will resume on the next start");
            return;
        }

        LogLedgerLost(_logger, lostAt, marked);
    }

    private string? NoteLedgerSetAside(LedgerSetAside aside)
    {
        LogLedgerSetAside(_logger, aside.LedgerPath, aside.Detail, aside.CorruptPath);
        return aside.LedgerPath;
    }

    private string? FailStartup(string detail)
    {
        Volatile.Write(ref _startupFailure, detail);
        LogStartupFailed(_logger, detail);
        return null;
    }

    private string? NoteLedgerCreated(LedgerCreated created)
    {
        LogLedgerCreated(_logger, created.LedgerPath);
        return null;
    }

    private void NoteFetchDeleted(string databaseKey)
    {
        if (_fetchDeletes.TryGetValue(databaseKey, out var deletes))
        {
            Interlocked.Increment(ref deletes.Value);
        }
    }

    private async ValueTask<ReadGateOutcome> FetchMissingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var startedAt = _index.Changes;
        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => await FetchRecordedAsync(record, startedAt, cancellationToken),
            DatabaseUnrecorded => await ForgetUnrecordedAsync(databaseKey, startedAt, cancellationToken),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private async ValueTask<ReadGateOutcome> ForgetUnrecordedAsync(string databaseKey, long startedAt, CancellationToken cancellationToken)
    {
        _refusedPushes.TryRemove(databaseKey, out _);
        if (_unfinished.Contains(databaseKey) && !await DiscardUnfinishedAsync(databaseKey, startedAt, cancellationToken))
        {
            return new GateCatchingUp(databaseKey);
        }

        _index.Remove(databaseKey, startedAt);
        return new GateOpen(databaseKey);
    }

    private async ValueTask<ReadGateOutcome> FetchRecordedAsync(DatabaseRecorded record, long startedAt, CancellationToken cancellationToken)
    {
        var databaseKey = record.DatabaseKey;
        if (!DatabaseRegions.AllowsRegion(record.Regions, _config.Region))
        {
            return await ForgetUnrecordedAsync(databaseKey, startedAt, cancellationToken);
        }

        if (_unfinished.RecordOf(databaseKey) is { } markedFor
            && !MarkedFor(markedFor, record)
            && !await DiscardUnfinishedAsync(databaseKey, startedAt, cancellationToken))
        {
            return new GateCatchingUp(databaseKey);
        }

        if (!_unfinished.Contains(databaseKey))
        {
            var cold = await CheckLocalColdAsync(databaseKey, cancellationToken);
            var localCold = cold switch
            {
                LocalColdDatabase found => (ReadGateOutcome?)await ServeLocalColdAsync(found, startedAt, cancellationToken),
                LocalNotCold => null,
                StorageFailure => new GateUnavailable(databaseKey),
            };
            if (localCold is { } served)
            {
                return served;
            }
        }

        var deletes = new StrongBox<int>();
        _fetchDeletes[databaseKey] = deletes;
        try
        {
            return await FetchFromPeersAsync(record, startedAt, deletes, cancellationToken);
        }
        finally
        {
            _fetchDeletes.TryRemove(new KeyValuePair<string, StrongBox<int>>(databaseKey, deletes));
            _smallFetches.TryRemove(databaseKey, out _);
        }
    }

    private async ValueTask<ReadGateOutcome> ServeLocalColdAsync(LocalColdDatabase found, long readAt, CancellationToken cancellationToken)
    {
        _index.NoteState(found.DatabaseKey, found.LastSeq, found.MaxHlc, found.RestoreEpoch, null, null, cold: true, readAt);
        return await CatchUpHeldAsync(found.DatabaseKey, cancellationToken);
    }

    private async ValueTask<ReadGateOutcome> FetchFromPeersAsync(DatabaseRecorded record, long startedAt, StrongBox<int> deletes, CancellationToken cancellationToken)
    {
        var databaseKey = record.DatabaseKey;
        var peers = FilterPeersForRegions(_discovery.GetPeers(), record.Regions);
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var asks = new Task<PeerHoldAnswer>[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            asks[i] = AskHoldsAsync(peers[i], databaseKey, abandon.Token);
        }

        var run = new FetchRun(record, startedAt, _timeProvider.GetTimestamp());
        await foreach (var finished in Task.WhenEach(asks).WithCancellation(cancellationToken))
        {
            var answer = await finished;
            run.Seen.Add(NodeOf(answer));
            var step = answer switch
            {
                PeerHolds holds => await FetchFromHolderAsync(run, holds, cancellationToken),
                PeerHoldsNothing nothing => HoldsNothing(run, nothing),
                PeerCannotTell unknown => run.Unanswer(unknown.Node),
            };
            if (step is { } completedFrom)
            {
                run.CompletedFrom = completedFrom;
                break;
            }
        }

        for (var i = 0; i < asks.Length; i++)
        {
            if (!run.Seen.Contains(peers[i].Node))
            {
                run.Late(asks[i].IsCompletedSuccessfully ? asks[i].Result : new PeerCannotTell(peers[i].Node));
            }
        }

        await abandon.CancelAsync();
        if (run.CompletedFrom is null && MayTakeOlder(run))
        {
            await TakeNewestOlderAsync(run, cancellationToken);
        }

        return run.CompletedFrom is { } holder
            ? await FinishFetchAsync(run, holder, deletes, cancellationToken)
            : await EndWithoutCopyAsync(run, cancellationToken);
    }

    private static string NodeOf(PeerHoldAnswer answer) => answer switch
    {
        PeerHolds holds => holds.Peer.Node,
        PeerHoldsNothing nothing => nothing.Node,
        PeerCannotTell unknown => unknown.Node,
    };

    private async ValueTask<PeerDescriptor?> FetchFromHolderAsync(FetchRun run, PeerHolds holds, CancellationToken cancellationToken)
    {
        run.Holders++;
        var databaseKey = run.Record.DatabaseKey;
        if (holds.Row.LastSeq <= _config.SnapshotBootstrapThreshold)
        {
            _smallFetches[databaseKey] = true;
        }

        if (!EnsureUnfinished(run.Record))
        {
            return run.Unanswer(holds.Peer.Node);
        }

        if (LostFile(databaseKey))
        {
            _index.Remove(databaseKey, run.ChangesSeen);
        }

        if (!await CatchUpRowAsync(holds.Peer, databaseKey, holds.Row, cancellationToken))
        {
            if (RefusedCopyOf(holds.Peer.Node, databaseKey))
            {
                run.Outdated.Add(holds);
            }

            return run.Unanswer(holds.Peer.Node);
        }

        _index.RemoveBehind(databaseKey, holds.Peer.Node);
        run.HolderIsEmpty = holds.Row.LastSeq == 0;
        return holds.Peer;
    }

    private bool MayTakeOlder(FetchRun run)
    {
        var databaseKey = run.Record.DatabaseKey;
        var before = _timeProvider.GetUtcNow() - OlderCopyAfter;
        return run.Outdated.Count > 0
            && !run.Record.NeverUsed
            && !_engine.DatabaseExists(databaseKey)
            && !(Ulid.TryParse(run.Record.RecordId, out var recorded) && recorded.Time > before)
            && _outdatedCopies.TryGetValue(databaseKey, out var copies)
            && copies.Values.Any(copy => copy.Since <= before)
            && run.Unanswered.TrueForAll(node => run.Outdated.Exists(copy => string.Equals(copy.Peer.Node, node, StringComparison.Ordinal)));
    }

    private async ValueTask TakeNewestOlderAsync(FetchRun run, CancellationToken cancellationToken)
    {
        var databaseKey = run.Record.DatabaseKey;
        var newest = run.Outdated.MaxBy(static copy => copy.Row.MaxHlc);
        _takingOlder[databaseKey] = 0;
        try
        {
            run.CompletedFrom = await FetchFromHolderAsync(run, newest, cancellationToken);
        }
        finally
        {
            _takingOlder.TryRemove(databaseKey, out _);
        }

        if (run.CompletedFrom is not null)
        {
            run.Unanswered.RemoveAll(node => string.Equals(node, newest.Peer.Node, StringComparison.Ordinal));
        }

        if (_engine.DatabaseExists(databaseKey))
        {
            LogOlderTaken(_logger, databaseKey, newest.Peer.Node);
        }
    }

    [LoggerMessage(EventId = 7199, Level = LogLevel.Warning, Message = "{DatabaseKey} is taken from {Node} although that copy was restored or begun before a deletion of this name: this server has no copy of its own and every other server answered that it has no newer one")]
    private static partial void LogOlderTaken(ILogger logger, string databaseKey, string node);

    private PeerDescriptor? HoldsNothing(FetchRun run, PeerHoldsNothing nothing)
    {
        run.NoteLost(nothing);
        _index.RemoveBehind(run.Record.DatabaseKey, nothing.Node);
        return null;
    }

    private static bool MarkedFor(string markedFor, DatabaseRecorded record) =>
        string.Equals(markedFor, UnfinishedCopies.UnknownRecord, StringComparison.Ordinal)
        || string.Equals(markedFor, record.RecordId, StringComparison.Ordinal);

    private bool EnsureUnfinished(DatabaseRecorded record)
    {
        if (_unfinished.RecordOf(record.DatabaseKey) is { } markedFor && MarkedFor(markedFor, record))
        {
            return true;
        }

        var marked = _unfinished.Mark(record.DatabaseKey, record.RecordId);
        return marked switch
        {
            UnfinishedRecorded => true,
            UnfinishedWriteFailed failed => LogUnfinishedFailed(record.DatabaseKey, failed.Detail),
        };
    }

    private bool LogUnfinishedFailed(string databaseKey, string detail)
    {
        LogUnfinishedWriteFailed(_logger, databaseKey, detail);
        return false;
    }

    private async ValueTask<ReadGateOutcome> FinishFetchAsync(FetchRun run, PeerDescriptor holder, StrongBox<int> deletes, CancellationToken cancellationToken)
    {
        var databaseKey = run.Record.DatabaseKey;
        if (!await CatalogCoversAsync(holder, run.StartedAt, cancellationToken)
            && !(await PullDatabaseAsync(holder, SystemStore.SystemDb, highWaterHint: -1, cancellationToken)).CaughtUp)
        {
            run.Unanswered.Add(holder.Node);
            return await EndWithoutCopyAsync(run, cancellationToken);
        }

        var deletesSeen = _engine.DatabaseDeletesSeen(databaseKey);
        var current = await CheckRecordedAsync(databaseKey, cancellationToken);
        var sameIncarnation = Volatile.Read(ref deletes.Value) == 0;
        return current switch
        {
            DatabaseRecorded same when sameIncarnation && string.Equals(same.RecordId, run.Record.RecordId, StringComparison.Ordinal) =>
                await AdoptFetchedAsync(databaseKey, run, deletesSeen, cancellationToken),
            DatabaseRecorded => await RestartAfterDiscardAsync(databaseKey, run.ChangesSeen, cancellationToken),
            DatabaseUnrecorded => await ForgetUnrecordedAsync(databaseKey, run.ChangesSeen, cancellationToken),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private void NotePeerSystemSeq(string node, long? systemSeq)
    {
        if (systemSeq is not { } seq)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        _peerSystemSeq.AddOrUpdate(
            node,
            static (_, state) => new PeerSystemSeen(state.Seq, state.Now),
            static (_, current, state) => new PeerSystemSeen(Math.Max(current.Seq, state.Seq), state.Now),
            (Seq: seq, Now: now));
    }

    private async ValueTask<bool> CatalogCoversAsync(PeerDescriptor holder, long fetchStartedAt, CancellationToken cancellationToken)
    {
        if (!_peerSystemSeq.TryGetValue(holder.Node, out var seen) || seen.At < fetchStartedAt)
        {
            return false;
        }

        var cursor = await _engine.GetPeerCursorAsync(SystemStore.SystemDb, holder.Node, cancellationToken);
        return cursor switch
        {
            long through => through >= seen.Seq,
            StorageFailure => false,
        };
    }

    private async ValueTask<ReadGateOutcome> RestartAfterDiscardAsync(string databaseKey, long startedAt, CancellationToken cancellationToken)
    {
        await DiscardUnfinishedAsync(databaseKey, startedAt, cancellationToken);
        return new GateCatchingUp(databaseKey);
    }

    private async ValueTask<ReadGateOutcome> EndWithoutCopyAsync(FetchRun run, CancellationToken cancellationToken)
    {
        var databaseKey = run.Record.DatabaseKey;
        if (run.Holders == 0 && run.Unanswered.Count == 0)
        {
            if (run.Record.PendingTemplate && !_unfinished.Contains(databaseKey) && !_engine.DatabaseExists(databaseKey))
            {
                return _refusedPushes.ContainsKey(databaseKey) ? new GateCatchingUp(databaseKey) : new GateOpen(databaseKey);
            }

            var onlyCopy = string.Equals(_unfinished.RecordOf(databaseKey), UnfinishedCopies.UnknownRecord, StringComparison.Ordinal);
            return !onlyCopy && _unfinished.Contains(databaseKey) && !await DiscardUnfinishedAsync(databaseKey, run.ChangesSeen, cancellationToken)
                ? new GateCatchingUp(databaseKey)
                : await AdoptUnheldAsync(run, cancellationToken);
        }

        _refusedPushes.TryRemove(databaseKey, out _);
        for (var i = 0; i < run.Unanswered.Count; i++)
        {
            _index.AddBehind(databaseKey, run.Unanswered[i]);
        }

        RecordCatchUp(databaseKey, caughtUp: false);
        return run.Unanswered.Exists(_discovery.IsReachable) ? new GateCatchingUp(databaseKey) : new GateUnavailable(databaseKey);
    }

    private async ValueTask<ReadGateOutcome> AdoptUnheldAsync(FetchRun run, CancellationToken cancellationToken)
    {
        var databaseKey = run.Record.DatabaseKey;
        var deletesSeen = _engine.DatabaseDeletesSeen(databaseKey);
        var current = await CheckRecordedAsync(databaseKey, cancellationToken);
        return current switch
        {
            DatabaseRecorded same when string.Equals(same.RecordId, run.Record.RecordId, StringComparison.Ordinal) =>
                await AdoptFetchedAsync(databaseKey, run, deletesSeen, cancellationToken),
            DatabaseRecorded => new GateCatchingUp(databaseKey),
            DatabaseUnrecorded => await ForgetUnrecordedAsync(databaseKey, run.ChangesSeen, cancellationToken),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private async ValueTask<bool> DiscardUnfinishedAsync(string databaseKey, long startedAt, CancellationToken cancellationToken)
    {
        var discarded = await _engine.DiscardLocalCopyAsync(
            databaseKey,
            () => _unfinished.Contains(databaseKey) && !_index.CreatedSince(databaseKey, startedAt),
            cancellationToken);
        var removed = discarded switch
        {
            LocalCopyDiscarded => true,
            LocalCopyKept => KeepMadeHere(databaseKey, startedAt),
            LocalCopyBusy => false,
            StorageFailure => false,
        };
        if (!removed)
        {
            return false;
        }

        _index.Remove(databaseKey, startedAt);
        LogUnfinishedDiscarded(_logger, databaseKey);
        return ClearUnfinished(databaseKey);
    }

    private bool KeepMadeHere(string databaseKey, long startedAt)
    {
        if (_index.CreatedSince(databaseKey, startedAt))
        {
            ClearUnfinished(databaseKey);
        }

        return false;
    }

    private bool ClearUnfinished(string databaseKey) => _unfinished.Clear(databaseKey) switch
    {
        UnfinishedRecorded => true,
        UnfinishedWriteFailed failed => LogUnfinishedFailed(databaseKey, failed.Detail),
    };

    private async Task<PeerHoldAnswer> AskHoldsAsync(PeerDescriptor peer, string databaseKey, CancellationToken abandon)
    {
        if (!_discovery.IsReachable(peer.Node))
        {
            return new PeerCannotTell(peer.Node);
        }

        using var timeout = new CancellationTokenSource(HoldsQuestionTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(abandon, timeout.Token);
        try
        {
            var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(databaseKey), linked.Token);
            return answered switch
            {
                ChangeIndexPage page when !string.Equals(page.Node, peer.Node, StringComparison.Ordinal) => WrongNode(peer, page.Node),
                ChangeIndexPage { Rows.Count: > 0 } page => new PeerHolds(peer, page.Rows[0]),
                ChangeIndexPage { Certain: true } page => new PeerHoldsNothing(peer.Node, page.LostData),
                ChangeIndexPage => new PeerCannotTell(peer.Node),
                PeerUnreachable unreachable => Unreachable(peer, unreachable),
                PeerRejected { StatusCode: StatusCodes.Status404NotFound } => await ProbePullAsync(peer, databaseKey, linked.Token),
                PeerRejected => new PeerCannotTell(peer.Node),
            };
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return new PeerCannotTell(peer.Node);
        }
    }

    private async ValueTask<PeerHoldAnswer> ProbePullAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var pulled = await _client.PullOpsAsync(peer, databaseKey, 0, 1, cancellationToken);
        return pulled switch
        {
            ReplicationPullResponse { Exists: true } found => new PeerHolds(peer, new ChangeIndexRow(
                databaseKey,
                0,
                Math.Max(found.HighWaterSeq, found.Entries.Count > 0 || found.HasMore ? 1 : 0),
                found.MaxHlc,
                found.RestoreEpoch,
                Cold: false)),
            ReplicationPullResponse { Exists: false } => new PeerHoldsNothing(peer.Node),
            ReplicationPullResponse => new PeerCannotTell(peer.Node),
            PeerUnreachable unreachable => Unreachable(peer, unreachable),
            PeerRejected => new PeerCannotTell(peer.Node),
        };
    }

    private PeerCannotTell WrongNode(PeerDescriptor peer, string answeredBy)
    {
        _discovery.RecordLocalIssue(peer.Node, $"Change index answered by {answeredBy}.");
        return new PeerCannotTell(peer.Node);
    }

    private PeerCannotTell Unreachable(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return new PeerCannotTell(peer.Node);
    }

    private async ValueTask<ReadGateOutcome> AdoptFetchedAsync(string databaseKey, FetchRun run, long deletesSeen, CancellationToken cancellationToken)
    {
        if (!_engine.DatabaseExists(databaseKey))
        {
            if (await _engine.DeleteNamesRecordAsync(databaseKey, SystemStore.DatabasesCol, run.Record.RecordId, cancellationToken) is true)
            {
                return await ForgetUnrecordedAsync(databaseKey, run.ChangesSeen, cancellationToken);
            }

            if (await RefuseSecondFileAsync(run, cancellationToken) is { } refused)
            {
                return refused;
            }

            var created = await _engine.CreateEmptyDatabaseAsync(databaseKey, deletesSeen, cancellationToken);
            ReadGateOutcome? stopped = created switch
            {
                DbCreatedEmpty => null,
                DbAlreadyLocal => null,
                StorageFailure { Kind: StorageContended } => new GateCatchingUp(databaseKey),
                StorageFailure => new GateUnavailable(databaseKey),
            };
            if (stopped is { } unready)
            {
                return unready;
            }
        }

        var readAt = _index.Changes;
        var summary = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken);
        var found = summary switch
        {
            DatabaseReplicationSummary held => held,
            StorageFailure => null,
        };
        if (found is null)
        {
            return new GateUnavailable(databaseKey);
        }

        NoteFetchBehind(found, run);
        return ClearUnfinished(databaseKey) ? Adopted(found, readAt) : new GateUnavailable(databaseKey);
    }

    private ReadGateOutcome Adopted(DatabaseReplicationSummary found, long readAt)
    {
        NoteHeld(found, readAt);
        NoteRefusedPushes(found.DatabaseKey, ToRow(found));
        RecordCatchUp(found.DatabaseKey, caughtUp: true);
        return _index.Peek(found.DatabaseKey).Behind.Length == 0 ? new GateOpen(found.DatabaseKey) : new GateStale(found.DatabaseKey);
    }

    private void NoteFetchBehind(DatabaseReplicationSummary found, FetchRun run)
    {
        var row = ToRow(found);
        for (var i = 0; i < run.Unanswered.Count; i++)
        {
            _index.AddBehind(found.DatabaseKey, run.Unanswered[i]);
        }

        for (var i = 0; i < run.LateHolders.Count; i++)
        {
            if (!InSyncWith(row, run.LateHolders[i].Peer.Node, run.LateHolders[i].Row))
            {
                _index.AddBehind(found.DatabaseKey, run.LateHolders[i].Peer.Node);
            }
        }

        NoteRefusedPushes(found.DatabaseKey, row);
    }

    private void NoteRefusedPushes(string databaseKey, ChangeIndexRow row)
    {
        if (!_refusedPushes.TryRemove(databaseKey, out var refused))
        {
            return;
        }

        foreach (var (sender, throughSeq) in refused)
        {
            if (row.CursorFor(sender) < throughSeq)
            {
                _index.AddBehind(databaseKey, sender);
            }
        }
    }

    private readonly record struct PeerSystemSeen(long Seq, long At);

    private sealed class FetchRun(DatabaseRecorded record, long changesSeen, long startedAt)
    {
        public DatabaseRecorded Record { get; } = record;

        public long ChangesSeen { get; } = changesSeen;

        public long StartedAt { get; } = startedAt;

        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public List<string> Unanswered { get; } = [];

        public List<PeerHolds> Outdated { get; } = [];

        public int Holders { get; set; }

        public PeerDescriptor? CompletedFrom { get; set; }

        public bool HolderIsEmpty { get; set; }

        public string? LostOn { get; private set; }

        public bool NoteLost(PeerHoldsNothing nothing)
        {
            LostOn = nothing.LostData ? nothing.Node : LostOn;
            return false;
        }

        public List<PeerHolds> LateHolders { get; } = [];

        public PeerDescriptor? Unanswer(string node)
        {
            Unanswered.Add(node);
            return null;
        }

        public bool Late(PeerHoldAnswer answer) => answer switch
        {
            PeerHolds holds => Add(LateHolders, holds),
            PeerHoldsNothing nothing => NoteLost(nothing),
            PeerCannotTell unknown => Add(Unanswered, unknown.Node),
        };

        private static bool Add<T>(List<T> list, T item)
        {
            list.Add(item);
            return true;
        }
    }

    [LoggerMessage(EventId = 7106, Level = LogLevel.Warning, Message = "Replication could not record the unfinished copy state of {DatabaseKey}: {Detail}")]
    private static partial void LogUnfinishedWriteFailed(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7109, Level = LogLevel.Warning, Message = "Replication found no unfinished copy ledger at {LedgerPath} on a node that kept one before; {Marked} local database copies without a held row in the change index are fetched again before they are served")]
    private static partial void LogLedgerLost(ILogger logger, string ledgerPath, int marked);

    [LoggerMessage(EventId = 7122, Level = LogLevel.Information, Message = "Replication created the unfinished copy ledger at {LedgerPath}; database files already on this node are adopted as complete copies")]
    private static partial void LogLedgerCreated(ILogger logger, string ledgerPath);

    [LoggerMessage(EventId = 7127, Level = LogLevel.Error, Message = "Replication could not read the unfinished copy ledger at {LedgerPath} ({Detail}); it was set aside at {CorruptPath} and every local copy this node cannot prove complete is fetched again from its peers")]
    private static partial void LogLedgerSetAside(ILogger logger, string ledgerPath, string detail, string corruptPath);

    [LoggerMessage(EventId = 7128, Level = LogLevel.Critical, Message = "Replication cannot start and the node is stopping: {Detail}")]
    private static partial void LogStartupFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7123, Level = LogLevel.Warning, Message = "Replication could not write the unfinished copy ledger format marker: {Detail}")]
    private static partial void LogLedgerFormatFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7107, Level = LogLevel.Information, Message = "Replication discarded the unfinished copy of {DatabaseKey}; it no longer matches the database record")]
    private static partial void LogUnfinishedDiscarded(ILogger logger, string databaseKey);
}
