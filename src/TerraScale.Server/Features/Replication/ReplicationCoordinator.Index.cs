using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed record ChangeIndexQuery(string? Key, long Since, int Limit)
{
    public static ChangeIndexQuery ForKey(string databaseKey) => new(databaseKey, 0, 1);

    public static ChangeIndexQuery Page(long since, int limit) => new(null, since, limit);

    public string ToRelativePath() => Key is { } key
        ? $"internal/replication/index?key={Uri.EscapeDataString(key)}"
        : string.Create(CultureInfo.InvariantCulture, $"internal/replication/index?since={Since}&limit={Limit}");
}

public readonly record struct ChangeIndexKeyUnknown(string Detail);

public readonly union ChangeIndexKeyOutcome(ChangeIndexPage, ChangeIndexKeyUnknown);

public readonly record struct PeersConfirmed(long ThroughSeq);

public readonly record struct PeersUnconfirmed(string Reason);

public readonly union PeerConfirmationOutcome(PeersConfirmed, PeersUnconfirmed);

public sealed partial class ReplicationCoordinator
{
    private static readonly TimeSpan PeerConfirmWaitBudget = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan PeerConfirmInitialBackoff = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan PeerConfirmBackoffStep = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan PeerConfirmMaxBackoff = TimeSpan.FromMilliseconds(25);

    private readonly Lock _pushWaiterGate = new();
    private readonly Dictionary<string, PulseSlot> _pushWaiters = new(StringComparer.Ordinal);

    private readonly record struct PeerConfirmCheck(string? Reason, bool Retryable);

    public async ValueTask<ChangeIndexPageOutcome> ReadChangeIndexPageAsync(
        long since,
        int limit,
        CancellationToken cancellationToken,
        string? peerRegion = null)
    {
        var outcome = await _index.ReadPageAsync(_config.NodeId, since, Math.Clamp(limit, 1, MaxIndexPage), cancellationToken);
        if (peerRegion is null || outcome is not ChangeIndexPage page || page.Rows.Count == 0)
        {
            return outcome;
        }

        var filtered = new List<ChangeIndexRow>(page.Rows.Count);
        for (var i = 0; i < page.Rows.Count; i++)
        {
            if (await IsRegionAllowedForPeerAsync(page.Rows[i].DatabaseKey, peerRegion, cancellationToken))
            {
                filtered.Add(page.Rows[i]);
            }
        }

        if (filtered.Count == 0 && page.More)
        {
            return page with { Rows = [], Generation = page.Rows[^1].Generation, More = false };
        }

        return filtered.Count == page.Rows.Count ? page : page with { Rows = filtered };
    }

    public async ValueTask<ChangeIndexKeyOutcome> AnswerHoldsAsync(
        string databaseKey,
        CancellationToken cancellationToken,
        string? peerRegion = null)
    {
        if (peerRegion is not null && IsTenantKey(databaseKey) && !await IsRegionAllowedForPeerAsync(databaseKey, peerRegion, cancellationToken))
        {
            return KeyAnswer(null);
        }

        if (_unfinished.Contains(databaseKey))
        {
            return KeyAnswer(null);
        }

        if (_index.Ready && !LostFile(databaseKey) && _index.Get(databaseKey) is { } indexed)
        {
            return HasPendingTie(databaseKey, indexed.RestoreEpoch) ? PendingTie(databaseKey) : KeyAnswer(indexed);
        }

        if (_engine.DatabaseExists(databaseKey))
        {
            var local = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken);
            return local switch
            {
                DatabaseReplicationSummary found when HasPendingTie(databaseKey, found.RestoreEpoch) => PendingTie(databaseKey),
                DatabaseReplicationSummary found => KeyAnswer(ToRow(found)),
                StorageFailure failure => new ChangeIndexKeyUnknown(failure.Detail),
            };
        }

        if (Volatile.Read(ref _coldChecker) is not { } checker)
        {
            return new ChangeIndexKeyUnknown("Object storage is not wired on this node yet.");
        }

        var cold = await checker(databaseKey, cancellationToken);
        return cold switch
        {
            LocalColdDatabase found when HasPendingTie(databaseKey, found.RestoreEpoch) => PendingTie(databaseKey),
            LocalColdDatabase found => KeyAnswer(new ChangeIndexRow(found.DatabaseKey, 0, found.LastSeq, found.MaxHlc, found.RestoreEpoch, Cold: true)),
            LocalNotCold => KeyAnswer(null) with { LostData = await LostDataAsync(databaseKey, cancellationToken) },
            StorageFailure failure => new ChangeIndexKeyUnknown(failure.Detail),
        };
    }

    private static ChangeIndexKeyUnknown PendingTie(string databaseKey) =>
        new($"Database '{databaseKey}' has a pending restore tie adoption.");

    private ChangeIndexPage KeyAnswer(ChangeIndexRow? row) =>
        new(_config.NodeId, _index.Incarnation, _index.DurableGeneration, row is null ? [] : [row], false)
        {
            Certain = true,
            Ready = IsQueueNodeReady,
        };

    public bool TryGetPushSummary(string databaseKey, ApplyRemoteBatchResult result, out long lastSeq, out long maxHlc)
    {
        var appliedSeq = 0L;
        var appliedHlc = 0L;
        var entries = result.AppliedEntries;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Seq > appliedSeq)
            {
                appliedSeq = entries[i].Seq;
            }

            if (entries[i].Hlc > appliedHlc)
            {
                appliedHlc = entries[i].Hlc;
            }
        }

        if (result.LastOutcome is RemoteOpApplied applied && applied.LocalSeq > appliedSeq)
        {
            appliedSeq = applied.LocalSeq;
        }

        if (IsTenantKey(databaseKey))
        {
            if (_index.Get(databaseKey) is { Cold: false } row && (row.LastSeq > 0 || appliedSeq > 0))
            {
                lastSeq = Math.Max(row.LastSeq, appliedSeq);
                maxHlc = Math.Max(row.MaxHlc, appliedHlc);
                return true;
            }
        }
        else if (string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            var sysSeq = Interlocked.Read(ref _systemSeq);
            var sysHlc = Interlocked.Read(ref _systemMaxHlc);
            if (sysSeq >= 0 && (sysHlc > 0 || appliedSeq > 0))
            {
                lastSeq = Math.Max(sysSeq, appliedSeq);
                maxHlc = Math.Max(sysHlc, appliedHlc);
                return true;
            }
        }

        lastSeq = 0;
        maxHlc = 0;
        return false;
    }

    public long IndexChanges => _index.Changes;

    public void NoteHeldSummary(DatabaseReplicationSummary summary, long readAt)
    {
        if (string.Equals(summary.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            NoteSystemSummary(summary.LastSeq, summary.MaxHlc);
            return;
        }

        if (IsTenantKey(summary.DatabaseKey) && !_unfinished.Contains(summary.DatabaseKey) && _engine.DatabaseExists(summary.DatabaseKey))
        {
            NoteHeld(summary, readAt);
        }
    }

    public void NoteEvicted(string databaseKey)
    {
        ForgetDatabase(databaseKey);
        _index.NoteResidency(databaseKey, cold: true);
    }

    public async ValueTask<PeerConfirmationOutcome> ConfirmPeersHoldAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_unfinished.Contains(databaseKey))
        {
            return new PeersUnconfirmed($"The local copy of {databaseKey} is an unfinished fetch.");
        }

        var readAt = _index.Changes;
        var local = await _engine.GetHeldReplicationSummaryAsync(databaseKey, cancellationToken);
        var summary = local switch
        {
            DatabaseReplicationSummary found => found,
            StorageFailure => null,
        };
        if (summary is null)
        {
            return new PeersUnconfirmed($"The local replication summary of {databaseKey} is unreadable.");
        }

        NoteHeldSummary(summary, readAt);
        if (summary.LastSeq <= 0)
        {
            return new PeersConfirmed(summary.LastSeq);
        }

        var peers = await FilterPeersForDatabaseAsync(databaseKey, _discovery.GetPeers(), cancellationToken);
        var pending = new List<PeerDescriptor>(peers.Count);
        for (var i = 0; i < peers.Count; i++)
        {
            if (_discovery.IsReachable(peers[i].Node))
            {
                pending.Add(peers[i]);
            }
        }

        if (pending.Count == 0)
        {
            return new PeersConfirmed(summary.LastSeq);
        }

        var started = _timeProvider.GetTimestamp();
        var backoff = PeerConfirmInitialBackoff;
        var checks = new PeerConfirmCheck[pending.Count];
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pushWaiter = RegisterPushWaiter(databaseKey);
            try
            {
                if (pending.Count == 1)
                {
                    checks[0] = _discovery.IsReachable(pending[0].Node)
                        ? await ConfirmPeerAsync(pending[0], summary, cancellationToken)
                        : default;
                }
                else
                {
                    await Parallel.ForAsync(
                        0,
                        pending.Count,
                        new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxPeerParallelism },
                        async (i, token) => checks[i] = _discovery.IsReachable(pending[i].Node)
                            ? await ConfirmPeerAsync(pending[i], summary, token)
                            : default);
                }

                string? lastReason = null;
                var nextCount = 0;
                for (var i = 0; i < pending.Count; i++)
                {
                    var check = checks[i];
                    if (check.Reason is null)
                    {
                        continue;
                    }

                    if (!check.Retryable)
                    {
                        return new PeersUnconfirmed(check.Reason);
                    }

                    lastReason ??= check.Reason;
                    pending[nextCount++] = pending[i];
                }

                if (nextCount == 0)
                {
                    return new PeersConfirmed(summary.LastSeq);
                }

                if (nextCount < pending.Count)
                {
                    pending.RemoveRange(nextCount, pending.Count - nextCount);
                }

                var remaining = PeerConfirmWaitBudget - _timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return new PeersUnconfirmed(lastReason!);
                }

                if (!pushWaiter.Task.IsCompleted)
                {
                    var wait = backoff < remaining ? backoff : remaining;
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delayTask = Task.Delay(wait, _timeProvider, delayCts.Token);
                    var completed = await Task.WhenAny(pushWaiter.Task, delayTask);
                    await delayCts.CancelAsync();
                    if (!ReferenceEquals(completed, pushWaiter.Task) && backoff < PeerConfirmMaxBackoff)
                    {
                        var nextBackoff = backoff + PeerConfirmBackoffStep;
                        backoff = nextBackoff < PeerConfirmMaxBackoff ? nextBackoff : PeerConfirmMaxBackoff;
                    }
                }
            }
            finally
            {
                ReleasePushWaiter(databaseKey, pushWaiter);
            }
        }

        return new PeersConfirmed(summary.LastSeq);
    }

    private PulseSlot RegisterPushWaiter(string databaseKey)
    {
        lock (_pushWaiterGate)
        {
            if (!_pushWaiters.TryGetValue(databaseKey, out var slot))
            {
                slot = new PulseSlot();
                _pushWaiters[databaseKey] = slot;
            }

            slot.Waiters++;
            return slot;
        }
    }

    private void ReleasePushWaiter(string databaseKey, PulseSlot slot)
    {
        lock (_pushWaiterGate)
        {
            slot.Waiters--;
            if (slot.Waiters <= 0 && _pushWaiters.TryGetValue(databaseKey, out var current) && ReferenceEquals(current, slot))
            {
                _pushWaiters.Remove(databaseKey);
            }
        }
    }

    private void SignalPushCompleted(string databaseKey)
    {
        PulseSlot? slot;
        lock (_pushWaiterGate)
        {
            _pushWaiters.Remove(databaseKey, out slot);
        }

        slot?.Completion.TrySetResult();
    }

    private async ValueTask<PeerConfirmCheck> ConfirmPeerAsync(PeerDescriptor peer, DatabaseReplicationSummary local, CancellationToken cancellationToken)
    {
        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(local.DatabaseKey), cancellationToken);
        return answered switch
        {
            ChangeIndexPage page when string.Equals(page.Node, peer.Node, StringComparison.Ordinal) =>
                CompareConfirmation(peer.Node, local, page.Rows.Count > 0 ? page.Rows[0] : null),
            ChangeIndexPage page => new PeerConfirmCheck($"Peer {peer.Node} answered as {page.Node}.", Retryable: false),
            PeerUnreachable unreachable => SkipUnreachable(peer, unreachable),
            PeerRejected rejected => new PeerConfirmCheck(ConfirmationRejected(peer, rejected), Retryable: false),
        };
    }

    private PeerConfirmCheck SkipUnreachable(PeerDescriptor peer, PeerUnreachable unreachable)
    {
        RecordUnreachable(unreachable);
        return default;
    }

    private string ConfirmationRejected(PeerDescriptor peer, PeerRejected rejected)
    {
        RecordRejected(peer, rejected);
        return $"Peer {peer.Node} could not confirm: {Describe(rejected)}";
    }

    private PeerConfirmCheck CompareConfirmation(string peerNode, DatabaseReplicationSummary local, ChangeIndexRow? remote)
    {
        if (remote is null)
        {
            return new PeerConfirmCheck($"Peer {peerNode} does not hold {local.DatabaseKey} yet.", Retryable: true);
        }

        if (remote.Cold)
        {
            return default;
        }

        if (remote.RestoreEpoch != local.RestoreEpoch)
        {
            return new PeerConfirmCheck($"Peer {peerNode} is at restore epoch {remote.RestoreEpoch}, not {local.RestoreEpoch}.", Retryable: true);
        }

        var cursor = remote.CursorFor(_config.NodeId);
        return cursor >= local.LastSeq
            ? default
            : new PeerConfirmCheck($"Peer {peerNode} holds {local.DatabaseKey} through seq {cursor} of {local.LastSeq}.", Retryable: true);
    }
}
