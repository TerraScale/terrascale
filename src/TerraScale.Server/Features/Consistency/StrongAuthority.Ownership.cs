using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private const int ApplyChunk = 256;
    private const long ForeignWritesDuringJoin = 10_000;

    private async ValueTask<StrongEntryOutcome> RefreshAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        if (_owners is null)
        {
            return new StrongStoreUnreachable("Ownership coordination needs the message broker.");
        }

        await state.Transition.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshLockedAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.Transition.Release();
        }
    }

    private async ValueTask<StrongEntryOutcome> RefreshLockedAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        var read = await _owners!.GetAsync(state.Key, cancellationToken).ConfigureAwait(false);
        if (read is not StrongEntryFound found || (state.Serving && state.Entry is { } known && found.Entry.Term < known.Term))
        {
            return read;
        }

        if (state.Serving && found.Entry != state.Entry)
        {
            StepDown(state, $"{found.Entry.Owner} owns term {found.Entry.Term}");
        }

        if (found.Entry != state.Entry)
        {
            state.Entry = found.Entry;
        }

        state.Revision = found.Revision;
        return read;
    }

    private async ValueTask<StrongOwner?> CreateOwnerAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        if (_owners is null || !AllowsHere(state) || !AcceptsRoles || IsChanging(state.EngineKey))
        {
            return null;
        }

        await state.Transition.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await RefreshLockedAsync(state, cancellationToken).ConfigureAwait(false);
            if (read is not StrongEntryMissing missing)
            {
                return read is StrongEntryFound ? state.Entry : null;
            }

            if (await RecoverKnownAsync(state, cancellationToken).ConfigureAwait(false) is not { } recovery)
            {
                return null;
            }

            var first = recovery.Known is null;
            if (first && await _replication.ReadRestoreEpochViewAsync(state.EngineKey, cancellationToken).ConfigureAwait(false) is not RestoreEpochView { AwaitingAdoption: false })
            {
                return null;
            }

            var next = recovery.Known ?? new StrongOwner(1, _config.Node, _incarnation, null, state.ProjectId, state.DatabaseId, state.Name, Region: state.Region, Epoch: state.Epoch);
            if (first)
            {
                await state.LogTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    LogOf(state).Join(next, 0);
                    state.Index = 0;
                }
                finally
                {
                    state.LogTurn.Release();
                }

                if (!_engine.DatabaseExists(state.EngineKey)
                    && await _replication.CheckMayMakeFileAsync(state.EngineKey, cancellationToken).ConfigureAwait(false) is { } refused)
                {
                    LogTakeOverFailed(_logger, state.EngineKey, state.Mode, refused.Detail);
                    return null;
                }

                if (!_engine.DatabaseExists(state.EngineKey)
                    && await _engine.CreateEmptyDatabaseAsync(state.EngineKey, cancellationToken).ConfigureAwait(false) is StorageFailure failed)
                {
                    LogTakeOverFailed(_logger, state.EngineKey, state.Mode, failed.Detail);
                    return null;
                }
            }

            if (await _engine.GetRestoreEpochAsync(state.EngineKey, cancellationToken).ConfigureAwait(false) is not long restoreEpoch)
            {
                return null;
            }

            var written = await _owners.SwapAsync(state.Key, next, missing.TombstoneRevision, CancellationToken.None).ConfigureAwait(false);
            if (written.Seen is not { } found)
            {
                return null;
            }

            state.Entry = found.Entry;
            state.Revision = found.Revision;
            if (first && found.Entry == next)
            {
                Serve(state, restoreEpoch);
            }

            return found.Entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "create", ex.Message);
            return null;
        }
        finally
        {
            state.Transition.Release();
        }
    }

    private async ValueTask<(StrongOwner? Known, bool Asked)?> RecoverKnownAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        var known = new List<StrongKnown> { await KnownHereAsync(state).ConfigureAwait(false) };
        var peers = _discovery.GetPeers().Where(peer => DatabaseRegions.AllowsRegion(state.Regions ?? [], peer.Region)).ToArray();
        var answers = await Task.WhenAll(peers.Select(peer => _peers.KnownAsync(peer, state.Key, cancellationToken).AsTask())).ConfigureAwait(false);
        foreach (var answer in answers)
        {
            if (answer is null)
            {
                return null;
            }

            known.Add(answer);
        }

        var confirmed = known.Select(static item => item.Entry).Where(static entry => entry is not null).MaxBy(static entry => entry!.Term);
        var proposed = known.Select(static item => item.Candidate).Where(static entry => entry is not null).MaxBy(static entry => entry!.Term);
        return (proposed is not null && proposed.Term > (confirmed?.Term ?? 0) ? proposed : confirmed, true);
    }

    internal async ValueTask<StrongKnown> KnownHereAsync(StrongDatabase state)
    {
        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            return File.Exists(Path.Combine(_directory, state.Key + LogSuffix)) && LogOf(state) is { } log
                ? new StrongKnown(log.Entry, log.Next)
                : new StrongKnown(null, null);
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    internal async ValueTask<bool> TakeOverAsync(StrongDatabase state, StrongTakeOverRequest? release, CancellationToken cancellationToken)
    {
        if (_owners is null || !AcceptsRoles || IsChanging(state.EngineKey) || !AllowsHere(state) || !await state.Turn.WaitAsync(TurnTimeout, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            await state.Transition.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await TakeOverInTurnAsync(state, release, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                state.Transition.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogStoreFault(_logger, "take over", ex.Message);
            return false;
        }
        finally
        {
            state.Turn.Release();
        }
    }

    private async ValueTask<bool> TakeOverInTurnAsync(StrongDatabase state, StrongTakeOverRequest? release, CancellationToken cancellationToken)
    {
        if (state.Serving)
        {
            return true;
        }

        var read = await RefreshLockedAsync(state, cancellationToken).ConfigureAwait(false);
        if (read is not StrongEntryFound { Entry: var current, Revision: var revision } || !current.Includes(_config.Node)
            || (release is not null && (release.Current != current || release.Revision != revision)))
        {
            return false;
        }

        if (IsMine(current))
        {
            return await ResumeAsync(state, current, cancellationToken).ConfigureAwait(false);
        }

        if (await SealAsync(state, current, release).ConfigureAwait(false) is not { } next)
        {
            return false;
        }

        var written = await _owners!.SwapAsync(state.Key, next, revision, CancellationToken.None).ConfigureAwait(false);
        if (written.Seen is not { } found || found.Entry != next)
        {
            if (written.Seen is { } other)
            {
                state.Entry = other.Entry;
                state.Revision = other.Revision;
                if (other.Entry != current && other.Entry.Term >= current.Term)
                {
                    LogTakeOverYielded(_logger, state.EngineKey, state.Mode, other.Entry.Owner, other.Entry.Term);
                }
                else
                {
                    LogTakeOverFailed(_logger, state.EngineKey, state.Mode, $"the ownership store still holds {other.Entry.Owner} at term {other.Entry.Term}");
                }

                return false;
            }

            LogTakeOverFailed(_logger, state.EngineKey, state.Mode, written is StrongEntryMissing ? "the ownership entry is missing" : "the ownership store did not answer");
            return false;
        }

        state.Entry = next;
        state.Revision = found.Revision;
        return await RecoverAsync(state, next, promised: false, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> ResumeAsync(StrongDatabase state, StrongOwner current, CancellationToken cancellationToken)
    {
        if (await _owners!.SwapAsync(state.Key, current, state.Revision, CancellationToken.None).ConfigureAwait(false) is not StrongEntryWritten written)
        {
            return false;
        }

        state.Revision = written.Revision;
        return await RecoverAsync(state, current, promised: true, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StrongOwner?> SealAsync(StrongDatabase state, StrongOwner current, StrongTakeOverRequest? release)
    {
        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            var log = LogOf(state);
            var isOwner = string.Equals(current.Owner, _config.Node, StringComparison.Ordinal);
            var isFormer = string.Equals(current.Former, _config.Node, StringComparison.Ordinal);
            if (log.Entry != current && log.Next != current && !IsUnfinishedJoin(log.Entry, current) && !IsJoinFromFormer(log.Entry, current) && !IsOwnUnconfirmed(log, current)
                && !(isFormer && log.Entry?.Term == current.FormerTerm && await HoldsAsync(state, log, current.FormerNeeds).ConfigureAwait(false)))
            {
                LogTakeOverFailed(_logger, state.EngineKey, state.Mode, $"this server's copy belongs to term {log.Entry?.Term ?? 0}, not {current.Term}");
                return null;
            }

            if (release is null && !isOwner && _time.GetElapsedTime(Volatile.Read(ref state.PromisedAt)) < Promise)
            {
                return null;
            }

            if (release is not null)
            {
                if (log.LastIndex < release.Index)
                {
                    LogTakeOverFailed(_logger, state.EngineKey, state.Mode, $"this server holds index {log.LastIndex}, and the owner committed {release.Index}");
                    return null;
                }

                if (log.LastIndex > release.Index)
                {
                    log.Withdraw(release.Index + 1);
                }
            }

            var keepsFormer = isOwner && current.Backup is null;
            var former = keepsFormer ? current.Former : isOwner ? current.Backup : current.Owner;
            var next = current with
            {
                Term = NextTerm(state, current, log),
                Owner = _config.Node,
                Incarnation = _incarnation,
                Backup = null,
                Former = former,
                FormerTerm = former is null ? 0 : keepsFormer ? current.FormerTerm : current.Term,
                FormerNeeds = former is null ? null : keepsFormer ? current.FormerNeeds : log.LastHeldOpId,
            };
            state.TriedTerm = next.Term;
            state.Sealed = true;
            log.Propose(next);
            return next;
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    private bool IsUnfinishedJoin(StrongOwner? held, StrongOwner current) =>
        held is not null
        && held.Term > current.Term
        && string.Equals(held.Backup, _config.Node, StringComparison.Ordinal)
        && string.Equals(held.Owner, current.Owner, StringComparison.Ordinal)
        && string.Equals(held.Incarnation, current.Incarnation, StringComparison.Ordinal);

    private bool IsJoinFromFormer(StrongOwner? held, StrongOwner entry) =>
        held is not null
        && held.Term >= entry.Term
        && entry.Former is { } former
        && string.Equals(held.Owner, former, StringComparison.Ordinal)
        && string.Equals(held.Backup, _config.Node, StringComparison.Ordinal);

    private bool IsOwnUnconfirmed(StrongLog log, StrongOwner entry) =>
        entry is { Backup: null, Former: null }
        && log is { Entry: { } confirmed, Next: { } proposed }
        && confirmed.Term < entry.Term
        && proposed.Term > entry.Term
        && Array.TrueForAll([confirmed, proposed, entry], each =>
            string.Equals(each.Owner, _config.Node, StringComparison.Ordinal) && string.Equals(each.Incarnation, entry.Incarnation, StringComparison.Ordinal));

    private static bool CannotResume(StrongDatabase state, StrongOwner current) =>
        !state.Serving && (state.Served == current || state.Adoption == current) && state.Log is { Faulted: true };

    private async ValueTask<bool> HoldsAsync(StrongDatabase state, StrongLog log, string? opId) =>
        opId is not { Length: > 0 } || log.HoldsOperation(opId) || await _engine.HoldsOperationAsync(state.EngineKey, opId).ConfigureAwait(false);

    private static long NextTerm(StrongDatabase state, StrongOwner current, StrongLog? log) =>
        Math.Max(Math.Max(current.Term, state.TriedTerm), Math.Max(log?.Next?.Term ?? 0, log?.Entry?.Term ?? 0)) + 1;

    private async ValueTask<bool> RecoverAsync(StrongDatabase state, StrongOwner entry, bool promised, CancellationToken cancellationToken)
    {
        await state.LogTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var log = LogOf(state);
            if (log.Entry != entry && log.Next != entry && !IsJoinFromFormer(log.Entry, entry) && !IsOwnUnconfirmed(log, entry))
            {
                LogTakeOverFailed(_logger, state.EngineKey, state.Mode, "this server has no copy for the current term");
                return false;
            }

            if (promised && string.Equals(log.Entry?.Backup, _config.Node, StringComparison.Ordinal)
                && _time.GetElapsedTime(Volatile.Read(ref state.PromisedAt)) < Promise)
            {
                return false;
            }

            if (state.Served == entry || state.Adoption == entry)
            {
                log.Confirm(entry);
                Serve(state, state.RestoreEpoch);
                return true;
            }

            foreach (var record in log.ReadHeld())
            {
                if (await ApplyAsync(state, record).ConfigureAwait(false) is { } problem)
                {
                    LogTakeOverFailed(_logger, state.EngineKey, state.Mode, problem);
                    return false;
                }
            }

            var summary = await _engine.GetHeldLastPositionAsync(state.EngineKey, cancellationToken).ConfigureAwait(false);
            if (summary is not DatabaseReplicationSummary held)
            {
                return false;
            }

            _engine.FlushDatabaseToDisk(state.EngineKey);
            log.Join(entry, log.LastIndex);
            state.Index = log.LastIndex;
            Serve(state, held.RestoreEpoch);
            return true;
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    private async ValueTask<string?> ApplyAsync(StrongDatabase state, StrongRecord record)
    {
        var source = string.Equals(record.Owner, _config.Node, StringComparison.Ordinal) ? null : record.Owner;
        for (var offset = 0; offset < record.Entries.Count; offset += ApplyChunk)
        {
            var chunk = record.Entries.Skip(offset).Take(ApplyChunk).ToArray();
            var applied = source is not null
                ? await _engine.ApplyWithoutDroppedFieldsAsync(state.EngineKey, chunk, record.RestoreEpoch, source, oneOrder: state.Region is null, CancellationToken.None).ConfigureAwait(false)
                : await _engine.ApplyRemoteBatchAsync(state.EngineKey, chunk, record.RestoreEpoch, source, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            var problem = applied switch
            {
                ApplyRemoteBatchResult { DeferredCount: 0, ParkedCount: 0, InvalidCount: 0 } done when done.AppliedCount + done.DuplicateCount + done.SupersededCount >= chunk.Length => null,
                ApplyRemoteBatchResult stalled => stalled.StallReason ?? "A confirmed write waits for another one.",
                ApplyRemoteBatchPartial partial => partial.Failure.Detail,
                StorageFailure failure => failure.Detail,
            };
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private void Serve(StrongDatabase state, long restoreEpoch)
    {
        state.RestoreEpoch = restoreEpoch;
        state.Sealed = false;
        state.BackupLost = false;
        state.CannotStage = false;
        state.BackupSuspect = state.Entry?.Backup is not null;
        state.BackupDownSince = 0;
        state.Leased = false;
        state.Proven = false;
        state.Served = state.Entry;
        state.LastOwnSeq = 0;
        state.StuckSince = 0;
        state.BehindSince = 0;
        state.Adoption = null;
        Volatile.Write(ref state.AdoptingSince, 0);
        state.LastRebalanceAt = _time.GetTimestamp();
        state.SeeksSince = _time.GetTimestamp();
        Volatile.Write(ref state.SeeksCopy, state.Entry?.Backup is null);
        state.Serving = true;
        LogServing(_logger, state.EngineKey, state.Mode, state.Entry?.Term ?? 0, state.Entry?.Backup ?? "none");
    }

    private async ValueTask<bool> RecruitAsync(StrongDatabase state, Func<PeerDescriptor, bool> accepts, CancellationToken cancellationToken)
    {
        if (_owners is null || !state.Serving)
        {
            return false;
        }

        var candidates = DatabaseRegionProxyMiddleware.SelectTargetPeers(_discovery, state.Regions ?? [])
            .Where(accepts)
            .OrderByDescending(peer => string.Equals(peer.Region, _config.Region, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var reached = false;
        foreach (var peer in candidates)
        {
            if (!state.Serving)
            {
                return false;
            }

            if (await _peers.PingAsync(peer, cancellationToken).ConfigureAwait(false) is not { Accepts: true })
            {
                continue;
            }

            reached = true;
            if (await PrepareBackupAsync(state, peer, cancellationToken).ConfigureAwait(false)
                && await AdoptBackupAsync(state, peer, cancellationToken).ConfigureAwait(false))
            {
                Volatile.Write(ref state.SeeksCopy, false);
                return true;
            }
        }

        if (!reached)
        {
            Volatile.Write(ref state.SeeksCopy, false);
        }

        return false;
    }

    private async ValueTask<bool> PrepareBackupAsync(StrongDatabase state, PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var read = await ReadPeerChangesAsync(state, peer).ConfigureAwait(false);
        if (read is null)
        {
            state.NoCopyReason = $"this server still reads the changes of {peer.Node}";
            return false;
        }

        var reread = false;
        if (await _engine.ReadLogLifeAsync(state.EngineKey, cancellationToken: cancellationToken).ConfigureAwait(false) is not long life)
        {
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (state.Entry is not { } entry || await LastSeqAsync(state, cancellationToken).ConfigureAwait(false) is not { } lastSeq)
            {
                return false;
            }

            var answer = await _peers.PostAsync(
                peer, "sync", new StrongSyncRequest(state.Key, entry, lastSeq, state.SequenceFloor, state.RestoreEpoch, 0, Join: false, life, reread), StrongPeerClient.SyncTimeout, cancellationToken).ConfigureAwait(false);
            if (answer is { Ok: true })
            {
                if (!await FollowLogAsync(peer.Node, state.EngineKey, answer.LogLife, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                if (!read.Ok)
                {
                    _replication.PeerReadQueueChanges(peer, state.EngineKey);
                    state.NoCopyReason = $"this server has not caught up with {peer.Node} yet";
                    return false;
                }

                return true;
            }

            if (answer is { Reason: StrongReasons.CursorAhead } moved && await LastSeqAsync(state, cancellationToken).ConfigureAwait(false) is { } now && moved.Cursor <= now)
            {
                return read.Ok;
            }

            if (answer is not { Reason: StrongReasons.CursorAhead } ahead
                || await _engine.SkipOpLogSequenceAsync(state.EngineKey, 0, ahead.Cursor, cancellationToken).ConfigureAwait(false) is not null)
            {
                state.NoCopyReason = $"{peer.Node}: {answer?.Reason ?? "no answer"}";
                return false;
            }

            state.SequenceFloor = ahead.Cursor;
            reread = true;
        }

        return false;
    }

    private async ValueTask<bool> AdoptBackupAsync(StrongDatabase state, PeerDescriptor peer, CancellationToken cancellationToken)
    {
        if (!await state.Turn.WaitAsync(TurnTimeout, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            await state.Transition.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!state.Serving || state.Entry is not { } current || await LastSeqAsync(state, cancellationToken).ConfigureAwait(false) is not { } lastSeq)
                {
                    return false;
                }

                var next = current with { Term = NextTerm(state, current, null), Backup = peer.Node, Former = null, FormerTerm = 0, FormerNeeds = null };
                state.TriedTerm = next.Term;
                if (await _engine.ReadLogLifeAsync(state.EngineKey, cancellationToken: cancellationToken).ConfigureAwait(false) is not long life)
                {
                    return false;
                }

                var joinedAt = _time.GetTimestamp();
                var answer = await _peers.PostAsync(
                    peer, "sync", new StrongSyncRequest(state.Key, next, lastSeq, state.Region is null ? state.SequenceFloor : Math.Max(state.SequenceFloor, lastSeq + ForeignWritesDuringJoin), state.RestoreEpoch, state.Index, Join: true, life), StrongPeerClient.JoinTimeout, cancellationToken).ConfigureAwait(false);
                if (answer is not { Ok: true })
                {
                    state.TriedTerm = Math.Max(state.TriedTerm, answer?.Entry?.Term ?? 0);
                    return false;
                }

                state.Adoption = next;
                Volatile.Write(ref state.AdoptingSince, joinedAt);
                await WriteLogAsync(state, log => log.Propose(next)).ConfigureAwait(false);
                var written = await _owners!.SwapAsync(state.Key, next, state.Revision, CancellationToken.None).ConfigureAwait(false);
                if (written.Seen is not { } found || found.Entry != next)
                {
                    StepDown(state, "the new backup server was not confirmed by the ownership store");
                    if (written.Seen is { } other)
                    {
                        state.Entry = other.Entry;
                        state.Revision = other.Revision;
                    }

                    return false;
                }

                state.Revision = found.Revision;
                await WriteLogAsync(state, log => log.Confirm(next)).ConfigureAwait(false);
                state.Entry = next;
                state.Served = next;
                state.Adoption = null;
                state.LeaseAt = joinedAt;
                state.Leased = true;
                state.BackupLost = false;
                state.BackupDownSince = 0;
                state.BackupSuspect = false;
                state.BehindSince = 0;
                Volatile.Write(ref state.AdoptingSince, 0);
                LogServing(_logger, state.EngineKey, state.Mode, next.Term, peer.Node);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StepDown(state, "the local strong log cannot be written");
                LogStoreFault(_logger, "adopt", ex.Message);
                return false;
            }
            finally
            {
                state.Transition.Release();
            }
        }
        finally
        {
            state.Turn.Release();
        }
    }

    private async ValueTask WriteLogAsync(StrongDatabase state, Action<StrongLog> write)
    {
        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            write(LogOf(state));
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    private async ValueTask<long?> LastSeqAsync(StrongDatabase state, CancellationToken cancellationToken) =>
        await _engine.GetHeldLastPositionAsync(state.EngineKey, cancellationToken).ConfigureAwait(false) switch
        {
            DatabaseReplicationSummary summary => summary.LastSeq,
            StorageFailure => null,
        };

    private ValueTask<bool> HandOffAsync(StrongDatabase state, CancellationToken cancellationToken) =>
        state.Entry?.Backup is { } backup ? HandOffAsync(state, backup, cancellationToken) : ValueTask.FromResult(false);

    private async ValueTask<bool> HandOffAsync(StrongDatabase state, string backup, CancellationToken cancellationToken)
    {
        if (_discovery.Find(backup) is not { } peer)
        {
            return false;
        }

        if (!await state.Turn.WaitAsync(TurnTimeout, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            await state.Transition.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (state.Entry is not { } current || !string.Equals(current.Backup, backup, StringComparison.Ordinal)
                    || (!state.Serving && !CannotResume(state, current)))
                {
                    return false;
                }

                StepDown(state, $"handing over to {backup}", expected: true);
                var answer = await _peers.PostAsync(peer, "take-over", new StrongTakeOverRequest(state.Key, current, state.Revision, state.Index), StrongPeerClient.TakeOverTimeout, cancellationToken).ConfigureAwait(false);
                if (answer is { Ok: true, Entry: { } next })
                {
                    state.Entry = next;
                    await RefreshLockedAsync(state, cancellationToken).ConfigureAwait(false);
                    return true;
                }

                return false;
            }
            finally
            {
                state.Transition.Release();
            }
        }
        finally
        {
            state.Turn.Release();
        }
    }

    private async Task HandOffAllAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7), _time);
        try
        {
            await Parallel.ForEachAsync(
                _databases.Values.Where(static state => state.Serving),
                new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = limit.Token },
                async (state, ct) =>
                {
                    if (!state.HasBackup)
                    {
                        await RecruitAsync(state, static _ => true, ct).ConfigureAwait(false);
                    }

                    await HandOffAsync(state, ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LogHandoffUnfinished(_logger);
        }
    }

    internal async ValueTask<StrongPeerAnswer> MoveAsync(StrongDatabase state, string toNode, CancellationToken cancellationToken)
    {
        if (!state.Serving)
        {
            return new StrongPeerAnswer(false, "This server does not serve the database.", Entry: state.Entry);
        }

        if (string.Equals(toNode, _config.Node, StringComparison.Ordinal))
        {
            return new StrongPeerAnswer(true, Entry: state.Entry);
        }

        var isCopy = false;
        for (var attempt = 0; attempt < 3 && state.Serving; attempt++)
        {
            isCopy = string.Equals(state.Entry?.Backup, toNode, StringComparison.Ordinal)
                || await RecruitAsync(state, peer => string.Equals(peer.Node, toNode, StringComparison.Ordinal), cancellationToken).ConfigureAwait(false);
            if (isCopy && await HandOffAsync(state, toNode, cancellationToken).ConfigureAwait(false))
            {
                return new StrongPeerAnswer(true, Entry: state.Entry);
            }
        }

        return new StrongPeerAnswer(
            false, isCopy ? "The handover did not finish; the owner is decided again within seconds." : $"Server '{toNode}' cannot take a copy of this database now.", Entry: state.Entry);
    }
}
