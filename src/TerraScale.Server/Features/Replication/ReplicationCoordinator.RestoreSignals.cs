using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private static readonly TimeSpan AwaitingAdoptionWarnInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, long> _staleEpochDropLogged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AwaitingAdoption> _awaitingAdoption = new(StringComparer.Ordinal);
    private readonly Lock _awaitingGate = new();
    private int _awaitingAdoptionCount;
    private long _droppedStaleEpochOps;
    private long _restoreDiscardedWrites;

    private readonly record struct AwaitingAdoption(long Authoritative, long Since, long WarnedAt, string? Holder);

    public long DroppedStaleEpochOps => Interlocked.Read(ref _droppedStaleEpochOps);

    public long RestoreDiscardedWrites => Interlocked.Read(ref _restoreDiscardedWrites);

    private void RecordAdoptionDiscard(string databaseKey, long restoreEpoch, long discarded)
    {
        if (discarded <= 0)
        {
            return;
        }

        Interlocked.Add(ref _restoreDiscardedWrites, discarded);
        LogAdoptionDiscarded(_logger, discarded, databaseKey, restoreEpoch);
    }

    private void RecordStaleEpochDrop(string databaseKey, long batchEpoch, long currentEpoch, int count)
    {
        Interlocked.Add(ref _droppedStaleEpochOps, count);
        bool transition;
        lock (_pushedLock)
        {
            transition = !_staleEpochDropLogged.TryGetValue(databaseKey, out var logged) || logged != currentEpoch;
            _staleEpochDropLogged[databaseKey] = currentEpoch;
        }

        if (transition)
        {
            LogStaleEpochDropped(_logger, count, databaseKey, batchEpoch, currentEpoch);
        }
    }

    private void ForgetStaleEpochDrops(List<string> databaseKeys)
    {
        lock (_pushedLock)
        {
            for (var i = 0; i < databaseKeys.Count; i++)
            {
                _staleEpochDropLogged.Remove(databaseKeys[i]);
            }
        }
    }

    public long KnownDeletionHlc(string databaseKey) => _engine.GetCachedTombstoneHlc(databaseKey);

    public void ForgetOutdatedCopies(string databaseKey) => _outdatedCopies.TryRemove(databaseKey, out _);

    public void NoteAuthoritativeRestoreEpoch(string databaseKey, long epoch, string? holder)
    {
        if (epoch <= 0 || !IsTenantKey(databaseKey))
        {
            return;
        }

        if (_engine.GetCachedRestoreEpoch(databaseKey) >= epoch)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        lock (_awaitingGate)
        {
            if (!_awaitingAdoption.TryGetValue(databaseKey, out var existing) || existing.Authoritative < epoch)
            {
                _awaitingAdoption[databaseKey] = new AwaitingAdoption(epoch, now, now, holder);
            }
            else if (existing.Authoritative == epoch && holder is { Length: > 0 } && existing.Holder is null)
            {
                _awaitingAdoption[databaseKey] = existing with { Holder = holder };
            }

            Volatile.Write(ref _awaitingAdoptionCount, _awaitingAdoption.Count);
        }
    }

    internal bool HasAwaitingAdoption(string databaseKey)
    {
        if (Volatile.Read(ref _awaitingAdoptionCount) == 0)
        {
            return false;
        }

        lock (_awaitingGate)
        {
            return _awaitingAdoption.ContainsKey(databaseKey);
        }
    }

    private void ClearAdoptedIfCurrent(string databaseKey, long restoreEpoch)
    {
        lock (_awaitingGate)
        {
            if (_awaitingAdoption.TryGetValue(databaseKey, out var existing) && restoreEpoch >= existing.Authoritative)
            {
                _awaitingAdoption.Remove(databaseKey);
                Volatile.Write(ref _awaitingAdoptionCount, _awaitingAdoption.Count);
            }
        }
    }

    private void ForgetAwaitingAdoption(string databaseKey)
    {
        lock (_awaitingGate)
        {
            if (_awaitingAdoption.Remove(databaseKey))
            {
                Volatile.Write(ref _awaitingAdoptionCount, _awaitingAdoption.Count);
            }
        }
    }

    private async ValueTask CheckAwaitingAdoptionsAsync(CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        lock (_awaitingGate)
        {
            keys.UnionWith(_awaitingAdoption.Keys);
        }

        foreach (var behindKey in _index.BehindKeys)
        {
            if (IsTenantKey(behindKey))
            {
                keys.Add(behindKey);
            }
        }

        foreach (var databaseKey in keys)
        {
            if (IsTenantKey(databaseKey) && !await IsLocalRegionAllowedAsync(databaseKey, cancellationToken))
            {
                ForgetAwaitingAdoption(databaseKey);
                continue;
            }

            var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
            if (view is RestoreEpochView current)
            {
                TrackAdoption(current, peerNode: null, remoteEpoch: 0);
            }
        }
    }

    private async ValueTask<List<RestoreEpochStatus>?> ReadRestoreStatusAsync(List<DatabaseReplicationSummary> summaries, CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < summaries.Count; i++)
        {
            if (summaries[i].RestoreEpoch > 0 && IsTenantKey(summaries[i].DatabaseKey))
            {
                keys.Add(summaries[i].DatabaseKey);
            }
        }

        lock (_awaitingGate)
        {
            keys.UnionWith(_awaitingAdoption.Keys);
        }

        foreach (var behindKey in _index.BehindKeys)
        {
            if (IsTenantKey(behindKey))
            {
                keys.Add(behindKey);
            }
        }

        if (keys.Count == 0)
        {
            return null;
        }

        var restores = new List<RestoreEpochStatus>(keys.Count);
        foreach (var databaseKey in keys.Order(StringComparer.Ordinal))
        {
            var view = await ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
            var status = view switch
            {
                RestoreEpochView found when found.LocalApplied > 0 || found.Authoritative > 0 || found.PendingTieBreak =>
                    new RestoreEpochStatus(found.DatabaseKey, found.LocalApplied, found.Authoritative, found.AwaitingAdoption),
                RestoreEpochView => null,
                StorageFailure => null,
            };
            if (status is not null)
            {
                restores.Add(status);
            }
        }

        return restores.Count == 0 ? null : restores;
    }

    private void TrackAdoption(RestoreEpochView current, string? peerNode, long remoteEpoch)
    {
        if (!current.AwaitingAdoption || current.LocallyCold)
        {
            lock (_awaitingGate)
            {
                if (_awaitingAdoption.Remove(current.DatabaseKey))
                {
                    Volatile.Write(ref _awaitingAdoptionCount, _awaitingAdoption.Count);
                }
            }

            return;
        }

        var now = _timeProvider.GetTimestamp();
        AwaitingAdoption entry;
        bool due;
        lock (_awaitingGate)
        {
            entry = _awaitingAdoption.TryGetValue(current.DatabaseKey, out var existing) && existing.Authoritative == current.Authoritative
                ? existing
                : new AwaitingAdoption(current.Authoritative, now, now, null);
            if (peerNode is { Length: > 0 } && remoteEpoch >= current.Authoritative)
            {
                entry = entry with { Holder = peerNode };
            }

            due = _timeProvider.GetElapsedTime(entry.WarnedAt, now) >= AwaitingAdoptionWarnInterval;
            _awaitingAdoption[current.DatabaseKey] = due ? entry with { WarnedAt = now } : entry;
            Volatile.Write(ref _awaitingAdoptionCount, _awaitingAdoption.Count);
        }

        if (due)
        {
            LogAwaitingAdoption(
                _logger,
                current.DatabaseKey,
                current.LocalApplied,
                current.Authoritative,
                (long)_timeProvider.GetElapsedTime(entry.Since, now).TotalSeconds,
                entry.Holder ?? "none");
        }
    }

    [LoggerMessage(EventId = 7160, Level = LogLevel.Warning, Message = "Replication dropped {Count} op(s) of {DatabaseKey} committed at restore epoch {BatchEpoch}: the database was restored to epoch {CurrentEpoch} and the restore wins; further drops until the next restore are only counted (droppedStaleEpochOps)")]
    private static partial void LogStaleEpochDropped(ILogger logger, int count, string databaseKey, long batchEpoch, long currentEpoch);

    [LoggerMessage(EventId = 7162, Level = LogLevel.Warning, Message = "Adopting restore epoch {RestoreEpoch} of {DatabaseKey} discarded {Count} write(s) this node accepted after that restore; the restore wins (restoreDiscardedWrites)")]
    private static partial void LogAdoptionDiscarded(ILogger logger, long count, string databaseKey, long restoreEpoch);

    [LoggerMessage(EventId = 7161, Level = LogLevel.Warning, Message = "Database {DatabaseKey} is at restore epoch {LocalEpoch} but epoch {AuthoritativeEpoch} is authoritative and has not been adopted for {Seconds}s; last peer seen holding it: {Holder}. Its writes are not replicated until it adopts; if no region holds that epoch, restore a backup again")]
    private static partial void LogAwaitingAdoption(ILogger logger, string databaseKey, long localEpoch, long authoritativeEpoch, long seconds, string holder);
}
