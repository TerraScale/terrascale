using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public const int HandoffItemLimit = 50;

    public static readonly TimeSpan HandoffAckFreshness = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan StayingSilence = TimeSpan.FromSeconds(5);

    private const int HandoffConfirmationsPerRound = 64;

    private static readonly TimeSpan HandoffNudgeSpacing = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, string> _handoffCopies = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string DatabaseKey, string Node), long> _handoffNudgedAt = new();
    private readonly ConcurrentDictionary<string, FilePullAck> _filePullAcks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _retiringPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pendingForgottenPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _heldWhenSealed = new(StringComparer.Ordinal);
    private int _unacknowledgedDatabases;
    private bool _handedOver;

    private readonly record struct FilePullAck(long Seq, DateTimeOffset At);

    private readonly record struct HandoffSubject(ChangeIndexRow Row, bool Readable);

    private sealed record HandoffVerdict(HandoffSubject Subject, IReadOnlyList<PeerDescriptor> Eligible, string? BestPeer, long BestPeerSeq, bool Acknowledged);

    private sealed record HandoffEvaluation(HandoffReport Report, List<HandoffVerdict> Pending);

    public NodeRetirement Retirement { get; }

    public int UnacknowledgedDatabases => Retirement.Sealed ? Volatile.Read(ref _unacknowledgedDatabases) : 0;

    public RetirementOutcome SealLocalWrites()
    {
        var outcome = Retirement.Seal();
        if (outcome is LocalWritesSealed)
        {
            OweAllPeers();
            NoteActivity();
        }

        return outcome;
    }

    public RetirementOutcome UnsealLocalWrites()
    {
        var outcome = Retirement.Unseal();
        if (outcome is LocalWritesOpen)
        {
            _handoffCopies.Clear();
            _handoffNudgedAt.Clear();
            _heldWhenSealed.Clear();
            Volatile.Write(ref _unacknowledgedDatabases, 0);
            Volatile.Write(ref _handedOver, false);
            NoteActivity();
        }

        return outcome;
    }

    public void NoteFilesPulled(string peerNode, long afterSeq)
    {
        if (peerNode.Length > 0 && !string.Equals(peerNode, _config.NodeId, StringComparison.Ordinal))
        {
            _filePullAcks[peerNode] = new FilePullAck(afterSeq, _timeProvider.GetUtcNow());
        }
    }

    public async ValueTask<HandoffReport> DescribeHandoffAsync(CancellationToken cancellationToken)
    {
        var evaluation = await EvaluateHandoffAsync(cancellationToken);
        if (evaluation.Report is { Sealed: true, Complete: false })
        {
            OweAllPeers();
            RequestRound();
        }

        return evaluation.Report;
    }

    private void NotePeerRetiring(string peerNode, bool retiring, bool handedOver)
    {
        if (retiring)
        {
            _retiringPeers[peerNode] = handedOver;
        }
        else
        {
            _retiringPeers.TryRemove(peerNode, out _);
        }
    }

    private bool RetiredCleanly(string peerNode) =>
        _retiringPeers.ContainsKey(peerNode) && WalkComplete(peerNode) && _index.BehindCountFor(peerNode) == 0;

    bool IClusterCopies.MembershipKnown => _index.Ready && _discovery.GetPeers().Count > 0;

    bool IClusterCopies.IsMember(string node) =>
        string.Equals(node, _config.NodeId, StringComparison.Ordinal) || _discovery.Find(node) is not null;

    bool IClusterCopies.Covers(string node, TieredManifest copy) =>
        !_unfinished.Contains(copy.DatabaseKey)
        && _index.Get(copy.DatabaseKey) is { } mine
        && (mine.RestoreEpoch > copy.RestoreEpoch
            || InSyncWith(mine, node, new ChangeIndexRow(copy.DatabaseKey, 0, copy.LastSeq, copy.Hlc, copy.RestoreEpoch, Cold: true)));

    public HashSet<string>? GetTrackedPeerNodes()
    {
        if (!_index.Ready)
        {
            return null;
        }

        var tracked = new HashSet<string>(StringComparer.Ordinal);
        var configured = _discovery.GetPeers();
        for (var i = 0; i < configured.Count; i++)
        {
            tracked.Add(configured[i].Node);
        }

        var indexed = _index.Peers();
        for (var i = 0; i < indexed.Count; i++)
        {
            tracked.Add(indexed[i].Node);
        }

        return tracked;
    }

    private void ForgetDepartedPeer(string peerNode)
    {
        _index.ForgetPeer(peerNode);
        _walks.TryRemove(peerNode, out _);
        _retiringPeers.TryRemove(peerNode, out _);
        _filePullAcks.TryRemove(peerNode, out _);
        _peerLayouts.TryRemove(peerNode, out _);
        _verifiedPeers.TryRemove(peerNode, out _);
        _unverifiedWarnings.TryRemove(peerNode, out _);
        foreach (var key in _knownRemoteProgress.Keys)
        {
            if (string.Equals(key.Node, peerNode, StringComparison.Ordinal))
            {
                _knownRemoteProgress.TryRemove(key, out _);
            }
        }

        lock (_settleLock)
        {
            _platformSettled.RemoveWhere(entry => string.Equals(entry.Node, peerNode, StringComparison.Ordinal));
        }

        foreach (var key in _handoffNudgedAt.Keys)
        {
            if (string.Equals(key.Node, peerNode, StringComparison.Ordinal))
            {
                _handoffNudgedAt.TryRemove(key, out _);
            }
        }

        OpLogHolds.ForgetPeer(peerNode);
        _pendingForgottenPeers.TryAdd(peerNode, 0);
    }

    private async ValueTask DrainForgottenPeersAsync(CancellationToken cancellationToken)
    {
        foreach (var peerNode in _pendingForgottenPeers.Keys)
        {
            if (IsBeingRead(peerNode) || !_pendingForgottenPeers.TryRemove(peerNode, out _) || _discovery.Find(peerNode) is not null)
            {
                continue;
            }

            try
            {
                await PruneForgottenPeerCursorsAsync(peerNode, cancellationToken);
                var outcome = await _blobSync.ForgetPeerAsync(peerNode, cancellationToken);
                var error = outcome switch
                {
                    bool => null,
                    FileCatalogStorageError failure => failure.Message,
                };
                if (error is not null)
                {
                    _pendingForgottenPeers.TryAdd(peerNode, 0);
                    LogForgetPeerFilesFailed(_logger, peerNode, error);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _pendingForgottenPeers.TryAdd(peerNode, 0);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _pendingForgottenPeers.TryAdd(peerNode, 0);
                LogForgetPeerFilesFailed(_logger, peerNode, ex.Message);
            }
        }
    }

    private async ValueTask PruneForgottenPeerCursorsAsync(string peerNode, CancellationToken cancellationToken)
    {
        var cutoff = _timeProvider.GetUtcNow() - DocumentEngine.SettledOpRetention;
        for (var i = 0; i < PlatformReplication.Stores.Count; i++)
        {
            _ = await _engine.DeletePeerCursorAsync(PlatformReplication.Stores[i], peerNode, cutoff, cancellationToken);
        }

        foreach (var (databaseKey, _, _) in _engine.ListHotDatabases())
        {
            _ = await _engine.DeletePeerCursorAsync(databaseKey, peerNode, cutoff, cancellationToken);
        }
    }

    private async ValueTask DriveHandoffAsync(CancellationToken cancellationToken)
    {
        if (!Retirement.Sealed)
        {
            return;
        }

        var evaluation = await EvaluateHandoffAsync(cancellationToken);
        if (evaluation.Report.Complete)
        {
            return;
        }

        OweAllPeers();
        var work = new List<(ChangeIndexRow Row, PeerDescriptor Peer)>();
        var confirmed = 0;
        for (var i = 0; i < evaluation.Pending.Count && confirmed < HandoffConfirmationsPerRound; i++)
        {
            var verdict = evaluation.Pending[i];
            if (!verdict.Subject.Readable || string.Equals(verdict.Subject.Row.DatabaseKey, FileCatalogStore.BookmarkDatabaseKey, StringComparison.Ordinal))
            {
                continue;
            }

            confirmed++;
            for (var p = 0; p < verdict.Eligible.Count; p++)
            {
                if (_discovery.IsReachable(verdict.Eligible[p].Node))
                {
                    work.Add((verdict.Subject.Row, verdict.Eligible[p]));
                }
            }
        }

        await Parallel.ForEachAsync(
            work,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
            async (item, token) => await ConfirmHandoffAsync(item.Row, item.Peer, token));
        RequestRound();
    }

    private async ValueTask ConfirmHandoffAsync(ChangeIndexRow local, PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(local.DatabaseKey), cancellationToken);
        switch (answered)
        {
            case ChangeIndexPage page when string.Equals(page.Node, peer.Node, StringComparison.Ordinal):
                await NoteHandoffAnswerAsync(local, peer, page.Rows.Count > 0 ? page.Rows[0] : null, cancellationToken);
                break;
            case ChangeIndexPage:
                break;
            case PeerUnreachable unreachable:
                RecordUnreachable(unreachable);
                break;
            case PeerRejected:
                break;
        }
    }

    private async ValueTask NoteHandoffAnswerAsync(ChangeIndexRow local, PeerDescriptor peer, ChangeIndexRow? remote, CancellationToken cancellationToken)
    {
        if (remote is null)
        {
            await NudgeAdoptionAsync(local, peer, cancellationToken);
            return;
        }

        _handoffCopies[local.DatabaseKey] = peer.Node;
        if (remote.RestoreEpoch != local.RestoreEpoch)
        {
            return;
        }

        if (!remote.Cold)
        {
            if (remote.CursorFor(_config.NodeId) is >= 0 and var cursor)
            {
                OpLogHolds.Report(local.DatabaseKey, peer.Node, cursor, local.RestoreEpoch);
            }

            return;
        }

        var target = HandoffTarget(local, peer.Node);
        var views = OpLogHolds.Describe(local.DatabaseKey, local.RestoreEpoch, TimeSpan.MaxValue);
        for (var i = 0; i < views.Count; i++)
        {
            if (string.Equals(views[i].PeerNode, peer.Node, StringComparison.Ordinal)
                && views[i].RestoreEpoch == local.RestoreEpoch
                && views[i].Seq >= target)
            {
                OpLogHolds.Report(local.DatabaseKey, peer.Node, views[i].Seq, local.RestoreEpoch);
            }
        }
    }

    private async ValueTask NudgeAdoptionAsync(ChangeIndexRow local, PeerDescriptor peer, CancellationToken cancellationToken)
    {
        if (!IsTenantKey(local.DatabaseKey))
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        var key = (local.DatabaseKey, peer.Node);
        if (_handoffNudgedAt.TryGetValue(key, out var last) && _timeProvider.GetElapsedTime(last, now) < HandoffNudgeSpacing)
        {
            return;
        }

        _handoffNudgedAt[key] = now;
        var request = new ReplicationPushRequest(_config.NodeId, local.DatabaseKey, []) { RestoreEpoch = local.RestoreEpoch };
        var pushed = await _client.PushOpsAsync(peer, request, cancellationToken);
        if (pushed is PeerUnreachable unreachable)
        {
            RecordUnreachable(unreachable);
        }
    }

    private async ValueTask<HandoffEvaluation> EvaluateHandoffAsync(CancellationToken cancellationToken)
    {
        var sealedAtMs = Retirement.SealedAtMs;
        var sealedAt = sealedAtMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.MaxValue;
        var peers = _discovery.GetPeers();
        var subjects = await CollectHandoffSubjectsAsync(cancellationToken);
        var pending = new List<HandoffVerdict>();
        var sole = new List<string>();
        var coldSole = new List<string>();
        for (var i = 0; i < subjects.Count; i++)
        {
            var subject = subjects[i];
            var key = subject.Row.DatabaseKey;
            var eligible = await FilterPeersForDatabaseAsync(key, peers, cancellationToken);
            var verdict = Judge(subject, eligible, sealedAt);
            if (verdict.Acknowledged)
            {
                continue;
            }

            pending.Add(verdict);
            if (subject.Row.Cold && (eligible.Count == 0 || !_handoffCopies.ContainsKey(key)))
            {
                coldSole.Add(key);
            }
            else if (!subject.Row.Cold && eligible.Count == 0)
            {
                sole.Add(key);
            }
        }

        var files = await JudgeFilesAsync(peers, sealedAt, cancellationToken);
        if (!files.Acknowledged)
        {
            pending.Add(files);
            if (peers.Count == 0)
            {
                sole.Add(FileCatalogStore.BookmarkDatabaseKey);
            }
        }

        pending.Sort(static (a, b) => string.CompareOrdinal(a.Subject.Row.DatabaseKey, b.Subject.Row.DatabaseKey));
        var items = new List<HandoffDatabase>(Math.Min(pending.Count, HandoffItemLimit));
        for (var i = 0; i < pending.Count && i < HandoffItemLimit; i++)
        {
            var verdict = pending[i];
            items.Add(new HandoffDatabase(verdict.Subject.Row.DatabaseKey, verdict.Subject.Row.LastSeq, verdict.BestPeer, verdict.BestPeerSeq));
        }

        Volatile.Write(ref _unacknowledgedDatabases, pending.Count);
        var complete = sealedAtMs is not null && _index.Ready && pending.Count == 0 && sole.Count == 0 && coldSole.Count == 0;
        if (complete && !Volatile.Read(ref _handedOver))
        {
            Volatile.Write(ref _handedOver, true);
            OweAllPeers();
            NoteActivity();
        }

        var report = new HandoffReport(
            sealedAtMs is not null,
            sealedAtMs,
            subjects.Count + 1,
            new HandoffUnacknowledged(pending.Count, items),
            sole,
            coldSole,
            new HandoffFiles(files.Subject.Row.LastSeq, files.BestPeerSeq),
            complete);
        return new HandoffEvaluation(report, pending);
    }

    private async ValueTask<List<HandoffSubject>> CollectHandoffSubjectsAsync(CancellationToken cancellationToken)
    {
        var subjects = new List<HandoffSubject>();
        var stores = PlatformReplication.Stores;
        for (var i = 0; i < stores.Count; i++)
        {
            var summary = await _engine.GetHeldReplicationSummaryAsync(stores[i], cancellationToken);
            subjects.Add(summary switch
            {
                DatabaseReplicationSummary found => new HandoffSubject(ToRow(found), Readable: true),
                StorageFailure => new HandoffSubject(new ChangeIndexRow(stores[i], 0, 0, 0, 0, Cold: false), Readable: false),
            });
        }

        var rows = _index.HeldRows();
        for (var i = 0; i < rows.Count; i++)
        {
            if (IsTenantKey(rows[i].DatabaseKey) && !_unfinished.Contains(rows[i].DatabaseKey))
            {
                subjects.Add(new HandoffSubject(rows[i], Readable: true));
            }
        }

        return subjects;
    }

    private HandoffVerdict Judge(HandoffSubject subject, IReadOnlyList<PeerDescriptor> eligible, DateTimeOffset sealedAt)
    {
        if (!subject.Readable)
        {
            return new HandoffVerdict(subject, eligible, null, 0, Acknowledged: false);
        }

        var local = subject.Row;
        var views = OpLogHolds.Describe(local.DatabaseKey, local.RestoreEpoch, HandoffAckFreshness);
        string? bestPeer = null;
        var bestSeq = 0L;
        var acknowledged = false;
        for (var i = 0; i < views.Count; i++)
        {
            var view = views[i];
            if (view.Stale || view.ReportedAt <= sealedAt || view.RestoreEpoch != local.RestoreEpoch || !Lists(eligible, view.PeerNode) || !IsStaying(view.PeerNode))
            {
                continue;
            }

            if (bestPeer is null || view.Seq > bestSeq)
            {
                bestPeer = view.PeerNode;
                bestSeq = view.Seq;
            }

            acknowledged |= view.Seq >= HandoffTarget(local, view.PeerNode);
        }

        return new HandoffVerdict(subject, eligible, bestPeer, bestSeq, eligible.Count > 0 && (acknowledged || local.LastSeq <= 0));
    }

    private async ValueTask<HandoffVerdict> JudgeFilesAsync(IReadOnlyList<PeerDescriptor> peers, DateTimeOffset sealedAt, CancellationToken cancellationToken)
    {
        var head = await _blobSync.FileCatalog.ReadOpLogHeadAsync(cancellationToken);
        var headSeq = head switch
        {
            FileOpLogPage page => page.HeadSeq,
            FileCatalogStorageError => -1L,
        };
        string? bestPeer = null;
        var bestSeq = 0L;
        for (var i = 0; i < peers.Count; i++)
        {
            if (_filePullAcks.TryGetValue(peers[i].Node, out var ack) && IsStaying(peers[i].Node) && ack.At > sealedAt && (bestPeer is null || ack.Seq > bestSeq))
            {
                bestPeer = peers[i].Node;
                bestSeq = ack.Seq;
            }
        }

        var target = headSeq > 0 ? await FilesTargetAsync(headSeq, cancellationToken) : headSeq;
        var row = new ChangeIndexRow(FileCatalogStore.BookmarkDatabaseKey, 0, Math.Max(headSeq, 0), 0, 0, Cold: false);
        var acknowledged = headSeq == 0 || (headSeq > 0 && bestPeer is not null && bestSeq >= target);
        return new HandoffVerdict(new HandoffSubject(row, headSeq >= 0), peers, bestPeer, bestSeq, acknowledged);
    }

    private async ValueTask<long> FilesTargetAsync(long headSeq, CancellationToken cancellationToken)
    {
        var held = HeldWhenSealed(FileCatalogStore.BookmarkDatabaseKey, headSeq);
        if (headSeq <= held)
        {
            return headSeq;
        }

        var read = await _blobSync.FileCatalog.ReadOpLogAuthorsAsync(held, cancellationToken);
        return read switch
        {
            IReadOnlyList<FileOpLogAuthor> authors => authors.Where(author => !IsStaying(author.Node)).Select(static author => author.LastSeq).Append(held).Max(),
            FileCatalogStorageError => headSeq,
        };
    }

    private long HandoffTarget(ChangeIndexRow local, string peerNode)
    {
        if (local.LastSeq <= 0)
        {
            return 0;
        }

        if (local.Origins is not { } origins || local.ForeignHighWater(peerNode) is null)
        {
            return local.LastSeq;
        }

        var held = HeldWhenSealed(local.DatabaseKey, local.LastSeq);
        var target = 0L;
        foreach (var (author, seq) in origins)
        {
            if (!string.Equals(author, peerNode, StringComparison.Ordinal))
            {
                target = Math.Max(target, IsStaying(author) ? Math.Min(seq, held) : seq);
            }
        }

        return target;
    }

    private long HeldWhenSealed(string databaseKey, long lastSeq) =>
        Retirement.Sealed ? _heldWhenSealed.GetOrAdd(databaseKey, lastSeq) : lastSeq;

    private bool IsStaying(string node) =>
        !string.Equals(node, _config.NodeId, StringComparison.Ordinal)
        && !_retiringPeers.ContainsKey(node)
        && _discovery.Find(node) is not null
        && _discovery.HasAnsweredWithin(node, StayingSilence);

    private static bool Lists(IReadOnlyList<PeerDescriptor> peers, string node)
    {
        for (var i = 0; i < peers.Count; i++)
        {
            if (string.Equals(peers[i].Node, node, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(EventId = 7195, Level = LogLevel.Warning, Message = "Clearing file catalog state for departed peer {PeerNode} failed and will retry: {Reason}")]
    private static partial void LogForgetPeerFilesFailed(ILogger logger, string peerNode, string reason);
}
