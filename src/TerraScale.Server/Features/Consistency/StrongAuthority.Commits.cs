using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private static readonly TimeSpan BehindMemory = TimeSpan.FromSeconds(10);

    private const int CompactAfterRecords = 512;
    private const long CompactAfterBytes = 4 * 1024 * 1024;

    public async ValueTask<StrongCommitVerdict> ReplicateAsync(string databaseKey, IReadOnlyList<OpLogEntry> entries, long previousSeq, CancellationToken cancellationToken)
    {
        if (Alone)
        {
            return new StrongCommitGranted(null);
        }

        if (!_byEngineKey.TryGetValue(databaseKey, out var state) || !state.Serving || IsChanging(databaseKey))
        {
            return new StrongCommitRefused();
        }

        if (!await state.Turn.WaitAsync(TurnTimeout, cancellationToken).ConfigureAwait(false))
        {
            return new StrongCommitRefused();
        }

        var granted = false;
        try
        {
            var verdict = await ReplicateInTurnAsync(state, entries, previousSeq).ConfigureAwait(false);
            granted = verdict is StrongCommitGranted;
            return verdict;
        }
        finally
        {
            if (!granted)
            {
                state.Turn.Release();
            }
        }
    }

    public void Settle(object? turn, bool committed)
    {
        if (turn is not StrongDatabase state)
        {
            return;
        }

        if (!committed)
        {
            state.Index--;
        }
        else
        {
            state.LastOwnSeq = state.PendingOwnSeq;
        }

        state.Turn.Release();
    }

    private async ValueTask<StrongCommitVerdict> ReplicateInTurnAsync(StrongDatabase state, IReadOnlyList<OpLogEntry> entries, long previousSeq)
    {
        if (!state.Serving || IsChanging(state.EngineKey) || !await HasCopyOrStandsAloneAsync(state).ConfigureAwait(false) || state.Entry is not { } entry)
        {
            return new StrongCommitRefused();
        }

        var record = new StrongRecord(entry.Term, state.Index + 1, ++state.Attempt, _config.Node, state.RestoreEpoch, entries, previousSeq == state.LastOwnSeq ? 0 : previousSeq);
        state.PendingOwnSeq = entries[^1].Seq;
        if (entry.Backup is not { } backup)
        {
            return await StageAsync(state, record).ConfigureAwait(false) ? GrantAlone(state, record.Index) : GiveUp(state);
        }

        if (_discovery.Find(backup) is not { } peer)
        {
            return new StrongCommitRefused();
        }

        var sentAt = _time.GetTimestamp();
        var staging = Task.Run(() => StageAsync(state, record));
        var outcome = await _peers.AppendAsync(peer, new StrongAppendRequest(state.Key, record), _stop.Token).ConfigureAwait(false);
        var staged = await staging.ConfigureAwait(false);
        if (staged && NeedsToStandAlone(outcome) && await StandAloneAsync(state).ConfigureAwait(false))
        {
            return GrantAlone(state, record.Index);
        }

        return outcome switch
        {
            StrongAppendAccepted when staged => Grant(state, record.Index, sentAt),
            StrongAppendAccepted => GiveUp(state),
            StrongAppendUnknown => Suspect(state),
            StrongAppendUnsent => await RefuseAsync(state, record.Index, staged, StrongReasons.Refused).ConfigureAwait(false),
            StrongAppendRejected rejected => await RefuseAsync(state, record.Index, staged, rejected.Reason).ConfigureAwait(false),
        };
    }

    private void NoteBehind(StrongDatabase state)
    {
        if (state.BehindSince == 0 || _time.GetElapsedTime(state.BehindSince) > BehindMemory)
        {
            state.BehindSince = _time.GetTimestamp();
        }
        else if (_time.GetElapsedTime(state.BehindSince) >= ReplaceBackupAfter)
        {
            state.BackupSuspect = true;
            state.BackupLost = true;
        }
    }

    private static StrongCommitVerdict Grant(StrongDatabase state, long index, long sentAt)
    {
        Volatile.Write(ref state.LeaseAt, sentAt);
        state.Leased = true;
        state.Index = index;
        state.BehindSince = 0;
        return new StrongCommitGranted(state);
    }

    private static StrongCommitVerdict GrantAlone(StrongDatabase state, long index)
    {
        state.Index = index;
        return new StrongCommitGranted(state);
    }

    private static StrongCommitVerdict GiveUp(StrongDatabase state)
    {
        state.CannotStage = true;
        return new StrongCommitUndecided();
    }

    private static StrongCommitVerdict Suspect(StrongDatabase state)
    {
        state.BackupSuspect = true;
        return new StrongCommitUndecided();
    }

    private ValueTask<StrongCommitVerdict> RefuseAsync(StrongDatabase state, long index, bool staged, string reason)
    {
        switch (reason)
        {
            case StrongReasons.Sealed:
                StepDown(state, "the backup server is taking over");
                break;
            case StrongReasons.Behind:
                NoteBehind(state);
                break;
            case StrongReasons.NotMember or StrongReasons.Gap or StrongReasons.Stale:
                state.BackupSuspect = true;
                state.BackupLost = true;
                break;
            default:
                state.BackupSuspect = true;
                break;
        }

        return WithdrawAsync(state, index, staged);
    }

    private async Task<bool> StageAsync(StrongDatabase state, StrongRecord record)
    {
        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            var log = LogOf(state);
            log.Append(record);
            CompactOwn(state, log);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "append", ex.Message);
            return false;
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    private void CompactOwn(StrongDatabase state, StrongLog log)
    {
        if (log.HeldCount <= CompactAfterRecords && log.HeldBytes <= CompactAfterBytes)
        {
            return;
        }

        try
        {
            _engine.FlushDatabaseToDisk(state.EngineKey);
            log.DropFirst(log.HeldCount - 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "compact", ex.Message);
        }
    }

    private async ValueTask<StrongCommitVerdict> WithdrawAsync(StrongDatabase state, long index, bool staged)
    {
        if (!staged)
        {
            return new StrongCommitRefused();
        }

        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            LogOf(state).Withdraw(index);
            return new StrongCommitRefused();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "withdraw", ex.Message);
            return new StrongCommitUndecided();
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    private async ValueTask<bool> CanReadAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        var askedAt = _time.GetTimestamp();
        if (!state.Serving || IsChanging(state.EngineKey))
        {
            return false;
        }

        if (IsAdoptionOverdue(state))
        {
            return false;
        }

        if (HasLease(state) || IsAlone(state.Entry))
        {
            return state.Serving;
        }

        await state.Proof.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!state.Serving || IsAdoptionOverdue(state))
            {
                return false;
            }

            if (HasLease(state) || (state.Proven && state.ProofAt >= askedAt))
            {
                return true;
            }

            return await RenewAsync(state, cancellationToken).ConfigureAwait(false) || await ProveAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.Proof.Release();
        }
    }

    private bool IsAdoptionOverdue(StrongDatabase state) =>
        Volatile.Read(ref state.AdoptingSince) is not 0 and var since && _time.GetElapsedTime(since) >= LeaseUse;

    private bool HasLease(StrongDatabase state) => state.Leased && _time.GetElapsedTime(Volatile.Read(ref state.LeaseAt)) < LeaseUse;

    private async ValueTask<bool> RenewAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        if (state.Entry is not { Backup: { } backup } entry || state.BackupLost || _discovery.Find(backup) is not { } peer)
        {
            return false;
        }

        var sentAt = _time.GetTimestamp();
        var answer = await _peers.PostAsync(peer, "renew", new StrongRenewRequest(state.Key, entry.Term), StrongPeerClient.ProbeTimeout, cancellationToken).ConfigureAwait(false);
        if (answer is not { Ok: true })
        {
            if (answer is { Reason: StrongReasons.NotMember })
            {
                state.BackupLost = true;
            }

            return false;
        }

        if (!ReferenceEquals(state.Entry, entry))
        {
            return false;
        }

        Volatile.Write(ref state.LeaseAt, sentAt);
        state.Leased = true;
        state.BackupSuspect = false;
        state.BackupDownSince = 0;
        return true;
    }

    private async ValueTask<bool> ProveAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        if (_owners is null || state.Entry is not { } entry)
        {
            return false;
        }

        if (!await state.Transition.WaitAsync(TurnTimeout, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            if (!state.Serving || !ReferenceEquals(state.Entry, entry))
            {
                return false;
            }

            var startedAt = _time.GetTimestamp();
            var written = await _owners.SwapAsync(state.Key, entry, state.Revision, CancellationToken.None).ConfigureAwait(false);
            return written switch
            {
                StrongEntryWritten proof => Prove(state, proof.Revision, startedAt),
                StrongEntryFound found when found.Entry == entry => Reread(state, found.Revision),
                StrongEntryFound other => Yield(state, other),
                StrongEntryMissing => false,
                StrongStoreUnreachable => false,
            };
        }
        finally
        {
            state.Transition.Release();
        }
    }

    private static bool Reread(StrongDatabase state, ulong revision)
    {
        state.Revision = revision;
        return false;
    }

    private static bool Prove(StrongDatabase state, ulong revision, long startedAt)
    {
        state.Revision = revision;
        state.ProofAt = startedAt;
        state.Proven = true;
        return true;
    }

    private bool Yield(StrongDatabase state, StrongEntryFound other)
    {
        StepDown(state, $"{other.Entry.Owner} owns term {other.Entry.Term}");
        state.Entry = other.Entry;
        state.Revision = other.Revision;
        return false;
    }
}
