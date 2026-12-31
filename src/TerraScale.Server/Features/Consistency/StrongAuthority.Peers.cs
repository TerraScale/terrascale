using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private static readonly TimeSpan JoinWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BasisWait = TimeSpan.FromMilliseconds(1200);

    internal async ValueTask<StrongPeerAnswer> AcceptAppendAsync(StrongAppendRequest request)
    {
        if (Find(request.Key) is not { } state)
        {
            return new StrongPeerAnswer(false, StrongReasons.NotMember);
        }

        var record = request.Record;
        if (record.BasedOn > 0 && !await HasBasisAsync(state, record).ConfigureAwait(false))
        {
            return new StrongPeerAnswer(false, StrongReasons.Behind);
        }

        var held = 0;
        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            var log = LogOf(state);
            if (state.Sealed)
            {
                return new StrongPeerAnswer(false, StrongReasons.Sealed);
            }

            if (log.Entry is not { } entry || entry.Term != record.Term || !string.Equals(entry.Backup, _config.Node, StringComparison.Ordinal))
            {
                return new StrongPeerAnswer(false, StrongReasons.NotMember);
            }

            if (record.Index > log.LastIndex + 1)
            {
                return new StrongPeerAnswer(false, StrongReasons.Gap);
            }

            var repeated = record.Attempt == log.LastAttempt && record.Index == log.LastIndex;
            if (!repeated)
            {
                if (record.Attempt < log.LastAttempt)
                {
                    return new StrongPeerAnswer(false, StrongReasons.Stale);
                }

                log.Append(record);
            }

            Volatile.Write(ref state.PromisedAt, _time.GetTimestamp());
            held = log.HeldCount > CompactAfterRecords || log.HeldBytes > CompactAfterBytes ? log.HeldCount : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "accept", ex.Message);
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }
        finally
        {
            state.LogTurn.Release();
        }

        if (held > 0 && Interlocked.Exchange(ref state.Ticking, 1) == 0)
        {
            _ = Task.Run(() => CompactAsync(state, record.Owner), CancellationToken.None);
        }

        return new StrongPeerAnswer(true);
    }

    private async ValueTask<bool> HasBasisAsync(StrongDatabase state, StrongRecord record)
    {
        using var limit = new CancellationTokenSource(BasisWait, _time);
        try
        {
            return await _replication.SyncQueueFromPeerAsync(record.Owner, state.EngineKey, record.BasedOn, record.RestoreEpoch, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async ValueTask<bool> IsAppliedAsync(StrongDatabase state, IReadOnlyList<StrongRecord> records)
    {
        foreach (var record in records)
        {
            string[] opIds = [.. record.Entries.Select(static entry => entry.OpId)];
            if (await _engine.HasUnappliedAsync(state.EngineKey, opIds).ConfigureAwait(false)
                && await ApplyAsync(state, record).ConfigureAwait(false) is not null)
            {
                return false;
            }
        }

        return true;
    }

    private async Task CompactAsync(StrongDatabase state, string owner)
    {
        try
        {
            if (await _engine.GetPeerCursorAsync(state.EngineKey, owner, CancellationToken.None).ConfigureAwait(false) is not long applied || applied <= 0)
            {
                return;
            }

            _engine.FlushDatabaseToDisk(state.EngineKey);
            await state.LogTurn.WaitAsync().ConfigureAwait(false);
            try
            {
                var log = LogOf(state);
                var count = string.Equals(log.Entry?.Owner, owner, StringComparison.Ordinal) ? log.CountThrough(applied) : 0;
                if (count > 0 && await IsAppliedAsync(state, [.. log.ReadHeld().Take(count)]).ConfigureAwait(false))
                {
                    _engine.FlushDatabaseToDisk(state.EngineKey);
                    log.DropFirst(count);
                }
            }
            finally
            {
                state.LogTurn.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogStoreFault(_logger, "compact", ex.Message);
        }
        finally
        {
            Volatile.Write(ref state.Ticking, 0);
        }
    }

    internal async ValueTask<StrongPeerAnswer> AcceptRenewAsync(StrongRenewRequest request)
    {
        if (Find(request.Key) is not { } state)
        {
            return new StrongPeerAnswer(false, StrongReasons.NotMember);
        }

        await state.LogTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (state.Sealed)
            {
                return new StrongPeerAnswer(false, StrongReasons.Sealed);
            }

            var log = LogOf(state);
            if (log.Entry is not { } entry || entry.Term != request.Term || !string.Equals(entry.Backup, _config.Node, StringComparison.Ordinal))
            {
                return new StrongPeerAnswer(false, StrongReasons.NotMember);
            }

            if (log.Faulted)
            {
                log.Confirm(entry);
            }

            Volatile.Write(ref state.PromisedAt, _time.GetTimestamp());
            return new StrongPeerAnswer(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "renew", ex.Message);
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    internal async ValueTask<StrongPeerAnswer> AcceptSyncAsync(StrongSyncRequest request, CancellationToken cancellationToken)
    {
        var next = request.Next;
        if (!AcceptsRoles)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        if (await ResolveAsync(next, cancellationToken).ConfigureAwait(false) is not { } state || !AllowsHere(state) || state.Key != request.Key)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        if (state.Serving && next.Term > (state.Entry?.Term ?? 0))
        {
            await RefreshAsync(state, cancellationToken).ConfigureAwait(false);
        }

        if (state.Serving)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        if (request.Join)
        {
            return await AcceptJoinAsync(state, request, cancellationToken).ConfigureAwait(false);
        }

        return await CopyApartAsync($"sync\n{next.Owner}\n{state.EngineKey}", token => CatchUpWithAsync(state, request, token)).ConfigureAwait(false) switch
        {
            null => new StrongPeerAnswer(false, StrongReasons.Copying),
            { Ok: false } refused => refused,
            _ => await _engine.ReadLogLifeAsync(state.EngineKey, cancellationToken: cancellationToken).ConfigureAwait(false) is long life
                ? new StrongPeerAnswer(true, LogLife: life)
                : new StrongPeerAnswer(false, StrongReasons.Refused),
        };
    }

    private async ValueTask<StrongPeerAnswer> AcceptJoinAsync(StrongDatabase state, StrongSyncRequest request, CancellationToken cancellationToken)
    {
        if (await CatchUpWithAsync(state, request, cancellationToken).ConfigureAwait(false) is { Ok: false } refused)
        {
            return refused;
        }

        if (!await state.Transition.WaitAsync(JoinWait, cancellationToken).ConfigureAwait(false))
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        try
        {
            return state.Serving
                ? new StrongPeerAnswer(false, StrongReasons.Refused)
                : await JoinAsync(state, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.Transition.Release();
        }
    }

    private async Task<StrongPeerAnswer> CatchUpWithAsync(StrongDatabase state, StrongSyncRequest request, CancellationToken cancellationToken)
    {
        var next = request.Next;
        var held = _engine.DatabaseExists(state.EngineKey);
        if (held && await _replication.TrackLogLifeAsync(next.Owner, state.EngineKey, request.LogLife, cancellationToken).ConfigureAwait(false) is null)
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        if (request.Reread && !await _replication.RereadPeerAsync(next.Owner, state.EngineKey, cancellationToken).ConfigureAwait(false))
        {
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }

        var synced = await _replication.SyncQueueFromPeerAsync(next.Owner, state.EngineKey, request.LastSeq, request.RestoreEpoch, cancellationToken).ConfigureAwait(false);
        if (!held)
        {
            switch (await _replication.TrackLogLifeAsync(next.Owner, state.EngineKey, request.LogLife, cancellationToken).ConfigureAwait(false))
            {
                case null:
                    return new StrongPeerAnswer(false, StrongReasons.Refused);
                case true:
                    synced = await _replication.SyncQueueFromPeerAsync(next.Owner, state.EngineKey, request.LastSeq, request.RestoreEpoch, cancellationToken).ConfigureAwait(false);
                    break;
                case false:
                    break;
            }
        }

        if (await _engine.GetPeerCursorAsync(state.EngineKey, next.Owner, cancellationToken).ConfigureAwait(false) is long cursor && cursor > Math.Max(request.LastSeq, request.SequenceFloor))
        {
            return new StrongPeerAnswer(false, StrongReasons.CursorAhead, cursor);
        }

        if (!synced)
        {
            return new StrongPeerAnswer(false, StrongReasons.NotSynced);
        }

        if (!await HasNothingOpenAsync(state.EngineKey, state.Region, request.RestoreEpoch, cancellationToken).ConfigureAwait(false))
        {
            LogTakeOverFailed(_logger, state.EngineKey, state.Mode, "operations of this group still wait here, so this server cannot be the second copy yet");
            return new StrongPeerAnswer(false, StrongReasons.NotSynced);
        }

        return new StrongPeerAnswer(true);
    }

    private async ValueTask<bool> HasNothingOpenAsync(string engineKey, string? region, long restoreEpoch, CancellationToken cancellationToken)
    {
        string[] elsewhere = region is null
            ? []
            : [.. _discovery.GetPeers().Where(peer => !DatabaseRegions.AllowsRegion([region], peer.Region)).Select(static peer => peer.Node)];
        if (await _engine.ReadOpenOperationsAsync(engineKey, elsewhere, cancellationToken).ConfigureAwait(false) is not { } open)
        {
            return false;
        }

        if (open.Count == 0)
        {
            return true;
        }

        foreach (var operation in open)
        {
            await _engine.ApplyWithoutDroppedFieldsAsync(engineKey, [operation], restoreEpoch, null, oneOrder: region is null, cancellationToken).ConfigureAwait(false);
        }

        return await _engine.ReadOpenOperationsAsync(engineKey, elsewhere, cancellationToken).ConfigureAwait(false) is { Count: 0 };
    }

    private async ValueTask<StrongPeerAnswer> JoinAsync(StrongDatabase state, StrongSyncRequest request, CancellationToken cancellationToken)
    {
        var next = request.Next;
        await state.LogTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var log = LogOf(state);
            if (log.Entry is { } known && known.Term >= next.Term)
            {
                return new StrongPeerAnswer(false, StrongReasons.Stale, Entry: known);
            }

            _engine.FlushDatabaseToDisk(state.EngineKey);
            log.Join(next, request.Index);
            state.Sealed = false;
            state.Entry = null;
            state.Served = null;
            state.Adoption = null;
            Volatile.Write(ref state.PromisedAt, _time.GetTimestamp());
            return new StrongPeerAnswer(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFault(_logger, "join", ex.Message);
            return new StrongPeerAnswer(false, StrongReasons.Refused);
        }
        finally
        {
            state.LogTurn.Release();
        }
    }

    internal async ValueTask<StrongPeerAnswer> AcceptTakeOverAsync(StrongTakeOverRequest request, CancellationToken cancellationToken)
    {
        if (Find(request.Key) is not { } state)
        {
            return new StrongPeerAnswer(false, StrongReasons.NotMember);
        }

        await ResolveAsync(request.Current, cancellationToken).ConfigureAwait(false);
        return await TakeOverAsync(state, request.GivenUp ? null : request, cancellationToken).ConfigureAwait(false)
            ? new StrongPeerAnswer(true, Entry: state.Entry)
            : new StrongPeerAnswer(false, StrongReasons.Refused, Entry: state.Entry);
    }

    private async ValueTask<StrongDatabase?> ResolveAsync(StrongOwner entry, CancellationToken cancellationToken)
    {
        var found = await _systemStore.GetDatabaseByNameAsync(entry.ProjectId, entry.DatabaseName, cancellationToken).ConfigureAwait(false);
        return found is DatabaseInfo { IsStrong: true } database && string.Equals(database.Id, entry.DatabaseId, StringComparison.Ordinal) && Note(database)
            && entry.Epoch == database.ConsistencyEpoch && string.Equals(entry.Region, ScopeOf(database), StringComparison.OrdinalIgnoreCase)
            ? StateFor(database)
            : null;
    }
}
