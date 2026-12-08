using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct DatabaseRecorded(string DatabaseKey, string RecordId);

public readonly record struct DatabaseUnrecorded(string DatabaseKey);

public readonly union DatabaseRecordOutcome(DatabaseRecorded, DatabaseUnrecorded, StorageFailure);

public readonly record struct PeerHolds(PeerDescriptor Peer, ChangeIndexRow Row);

public readonly record struct PeerHoldsNothing(string Node);

public readonly record struct PeerCannotTell(string Node);

public readonly union PeerHoldAnswer(PeerHolds, PeerHoldsNothing, PeerCannotTell);

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan HoldsQuestionTimeout = TimeSpan.FromSeconds(2);

    private readonly UnfinishedCopies _unfinished;
    private readonly ConcurrentDictionary<string, StrongBox<int>> _fetchDeletes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, long>> _refusedPushes = new(StringComparer.Ordinal);
    private Func<string, CancellationToken, ValueTask<DatabaseRecordOutcome>>? _recordChecker;

    public bool IsUnfinished(string databaseKey) => _unfinished.Contains(databaseKey);

    public bool HoldsCompleteCopy(string databaseKey) => !IsTenantKey(databaseKey) || HoldsCopy(databaseKey);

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

    public void SetDatabaseRecordChecker(Func<string, CancellationToken, ValueTask<DatabaseRecordOutcome>>? checker) =>
        Volatile.Write(ref _recordChecker, checker);

    private async ValueTask<DatabaseRecordOutcome> CheckRecordedAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _recordChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : new DatabaseRecorded(databaseKey, string.Empty);

    private void NoteFetchDeleted(string databaseKey)
    {
        if (_fetchDeletes.TryGetValue(databaseKey, out var deletes))
        {
            Interlocked.Increment(ref deletes.Value);
        }
    }

    private async ValueTask<ReadGateOutcome> FetchMissingAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded record => await FetchRecordedAsync(record, cancellationToken),
            DatabaseUnrecorded => await ForgetUnrecordedAsync(databaseKey, cancellationToken),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private async ValueTask<ReadGateOutcome> ForgetUnrecordedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_unfinished.Contains(databaseKey) && !await DiscardUnfinishedAsync(databaseKey, cancellationToken))
        {
            return new GateCatchingUp(databaseKey);
        }

        _index.Remove(databaseKey);
        return new GateOpen(databaseKey);
    }

    private async ValueTask<ReadGateOutcome> FetchRecordedAsync(DatabaseRecorded record, CancellationToken cancellationToken)
    {
        var databaseKey = record.DatabaseKey;
        if (_unfinished.RecordOf(databaseKey) is { } markedFor
            && !string.Equals(markedFor, record.RecordId, StringComparison.Ordinal)
            && !await DiscardUnfinishedAsync(databaseKey, cancellationToken))
        {
            return new GateCatchingUp(databaseKey);
        }

        if (!_unfinished.Contains(databaseKey))
        {
            var cold = await CheckLocalColdAsync(databaseKey, cancellationToken);
            var localCold = cold switch
            {
                LocalColdDatabase found => (ReadGateOutcome?)await ServeLocalColdAsync(found, cancellationToken),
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
            return await FetchFromPeersAsync(record, deletes, cancellationToken);
        }
        finally
        {
            _fetchDeletes.TryRemove(new KeyValuePair<string, StrongBox<int>>(databaseKey, deletes));
        }
    }

    private async ValueTask<ReadGateOutcome> ServeLocalColdAsync(LocalColdDatabase found, CancellationToken cancellationToken)
    {
        _index.NoteState(found.DatabaseKey, found.LastSeq, found.MaxHlc, found.RestoreEpoch, null, cold: true);
        return await CatchUpHeldAsync(found.DatabaseKey, cancellationToken);
    }

    private async ValueTask<ReadGateOutcome> FetchFromPeersAsync(DatabaseRecorded record, StrongBox<int> deletes, CancellationToken cancellationToken)
    {
        var databaseKey = record.DatabaseKey;
        var peers = _discovery.GetPeers();
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var asks = new Task<PeerHoldAnswer>[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            asks[i] = AskHoldsAsync(peers[i], databaseKey, abandon.Token);
        }

        var run = new FetchRun(record);
        await foreach (var finished in Task.WhenEach(asks).WithCancellation(cancellationToken))
        {
            var answer = await finished;
            run.Seen.Add(NodeOf(answer));
            var step = answer switch
            {
                PeerHolds holds => await FetchFromHolderAsync(run, holds, cancellationToken),
                PeerHoldsNothing nothing => HoldsNothing(databaseKey, nothing.Node),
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
        if (!EnsureUnfinished(run.Record))
        {
            return run.Unanswer(holds.Peer.Node);
        }

        if (!await CatchUpRowAsync(holds.Peer, databaseKey, holds.Row, cancellationToken))
        {
            return run.Unanswer(holds.Peer.Node);
        }

        _index.RemoveBehind(databaseKey, holds.Peer.Node);
        return holds.Peer;
    }

    private PeerDescriptor? HoldsNothing(string databaseKey, string node)
    {
        _index.RemoveBehind(databaseKey, node);
        return null;
    }

    private bool EnsureUnfinished(DatabaseRecorded record)
    {
        if (string.Equals(_unfinished.RecordOf(record.DatabaseKey), record.RecordId, StringComparison.Ordinal))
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
        var catalog = await PullDatabaseAsync(holder, SystemStore.SystemDb, highWaterHint: -1, cancellationToken);
        if (!catalog.CaughtUp)
        {
            run.Unanswered.Add(holder.Node);
            return await EndWithoutCopyAsync(run, cancellationToken);
        }

        var current = await CheckRecordedAsync(databaseKey, cancellationToken);
        var sameIncarnation = Volatile.Read(ref deletes.Value) == 0;
        return current switch
        {
            DatabaseRecorded same when sameIncarnation && string.Equals(same.RecordId, run.Record.RecordId, StringComparison.Ordinal) =>
                await AdoptFetchedAsync(databaseKey, run, cancellationToken),
            DatabaseRecorded => await RestartAfterDiscardAsync(databaseKey, cancellationToken),
            DatabaseUnrecorded => await ForgetUnrecordedAsync(databaseKey, cancellationToken),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private async ValueTask<ReadGateOutcome> RestartAfterDiscardAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await DiscardUnfinishedAsync(databaseKey, cancellationToken);
        return new GateCatchingUp(databaseKey);
    }

    private async ValueTask<ReadGateOutcome> EndWithoutCopyAsync(FetchRun run, CancellationToken cancellationToken)
    {
        var databaseKey = run.Record.DatabaseKey;
        if (run.Holders == 0 && run.Unanswered.Count == 0)
        {
            return _unfinished.Contains(databaseKey) && !await DiscardUnfinishedAsync(databaseKey, cancellationToken)
                ? new GateCatchingUp(databaseKey)
                : await AdoptFetchedAsync(databaseKey, run, cancellationToken);
        }

        for (var i = 0; i < run.Unanswered.Count; i++)
        {
            _index.AddBehind(databaseKey, run.Unanswered[i]);
        }

        return run.Unanswered.Exists(_discovery.IsReachable) ? new GateCatchingUp(databaseKey) : new GateUnavailable(databaseKey);
    }

    private async ValueTask<bool> DiscardUnfinishedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var discarded = await _engine.DiscardLocalCopyAsync(databaseKey, cancellationToken);
        var removed = discarded switch
        {
            LocalCopyDiscarded => true,
            LocalCopyBusy => false,
            StorageFailure => false,
        };
        if (!removed)
        {
            return false;
        }

        _index.Remove(databaseKey);
        var cleared = _unfinished.Clear(databaseKey);
        LogUnfinishedDiscarded(_logger, databaseKey);
        return cleared switch
        {
            UnfinishedRecorded => true,
            UnfinishedWriteFailed failed => LogUnfinishedFailed(databaseKey, failed.Detail),
        };
    }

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
                ChangeIndexPage { Certain: true } => new PeerHoldsNothing(peer.Node),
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
                found.Entries.Count > 0 || found.HasMore ? Math.Max(1, found.HighWaterSeq) : 0,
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
        _discovery.Record(peer.Node, unreachable.Reason);
        return new PeerCannotTell(peer.Node);
    }

    private async ValueTask<ReadGateOutcome> AdoptFetchedAsync(string databaseKey, FetchRun run, CancellationToken cancellationToken)
    {
        if (!_engine.DatabaseExists(databaseKey))
        {
            var created = await _engine.CreateEmptyDatabaseAsync(databaseKey, cancellationToken);
            var failed = created switch
            {
                DbCreatedEmpty => false,
                DbAlreadyLocal => false,
                StorageFailure => true,
            };
            if (failed)
            {
                return new GateUnavailable(databaseKey);
            }
        }

        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        var found = summary switch
        {
            DatabaseReplicationSummary held => held,
            StorageFailure => null,
        };
        if (found is null)
        {
            return new GateUnavailable(databaseKey);
        }

        var cleared = _unfinished.Clear(databaseKey);
        var complete = cleared switch
        {
            UnfinishedRecorded => true,
            UnfinishedWriteFailed failed => LogUnfinishedFailed(databaseKey, failed.Detail),
        };
        return complete ? Adopted(found, run) : new GateUnavailable(databaseKey);
    }

    private ReadGateOutcome Adopted(DatabaseReplicationSummary found, FetchRun run)
    {
        NoteHeld(found);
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

        if (_refusedPushes.TryRemove(found.DatabaseKey, out var refused))
        {
            foreach (var (sender, throughSeq) in refused)
            {
                if (row.CursorFor(sender) < throughSeq)
                {
                    _index.AddBehind(found.DatabaseKey, sender);
                }
            }
        }

        RecordCatchUp(found.DatabaseKey, caughtUp: true);
        return _index.Peek(found.DatabaseKey).Behind.Length == 0 ? new GateOpen(found.DatabaseKey) : new GateStale(found.DatabaseKey);
    }

    private sealed class FetchRun(DatabaseRecorded record)
    {
        public DatabaseRecorded Record { get; } = record;

        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public List<string> Unanswered { get; } = [];

        public int Holders { get; set; }

        public PeerDescriptor? CompletedFrom { get; set; }

        public List<PeerHolds> LateHolders { get; } = [];

        public PeerDescriptor? Unanswer(string node)
        {
            Unanswered.Add(node);
            return null;
        }

        public void Late(PeerHoldAnswer answer)
        {
            switch (answer)
            {
                case PeerHolds holds:
                    LateHolders.Add(holds);
                    break;
                case PeerHoldsNothing:
                    break;
                case PeerCannotTell unknown:
                    Unanswered.Add(unknown.Node);
                    break;
            }
        }
    }

    [LoggerMessage(EventId = 7106, Level = LogLevel.Warning, Message = "Replication could not record the unfinished copy state of {DatabaseKey}: {Detail}")]
    private static partial void LogUnfinishedWriteFailed(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7107, Level = LogLevel.Information, Message = "Replication discarded the unfinished copy of {DatabaseKey}; it no longer matches the database record")]
    private static partial void LogUnfinishedDiscarded(ILogger logger, string databaseKey);
}
