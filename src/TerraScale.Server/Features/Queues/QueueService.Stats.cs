using System.Collections.Concurrent;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private static readonly TimeSpan StatsCacheTtl = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<(string DatabaseKey, string Queue), CachedStatsEntry> _statsCache = new();
    private readonly ConcurrentDictionary<(string DatabaseKey, string Queue), Task<QueueOutcome>> _statsInFlight = new();

    private readonly record struct StatsLoadToken(long Epoch, int ActiveMutations);

    private readonly record struct StatsMutationToken(string DatabaseKey, string Queue, long Epoch);

    private sealed class CachedStatsEntry
    {
        public readonly Lock Gate = new();
        public QueueStats? Stats;
        public long ComputedAtTimestamp;
        public long NextTransitionAtMs;
        public long Epoch;
        public int ActiveMutations;
        public bool Dirty = true;
        public bool CanApplyDeltas;
    }

    private CachedStatsEntry GetOrAddStatsEntry((string DatabaseKey, string Queue) key)
    {
        if (_statsCache.TryGetValue(key, out var existing)) { return existing; }
        if (_statsCache.Count >= MaxCachedQueues)
        {
            var removed = 0;
            foreach (var pair in _statsCache)
            {
                if (pair.Value.ActiveMutations == 0 && _statsCache.TryRemove(pair.Key, out _) && ++removed >= 64) { break; }
            }
        }
        return _statsCache.GetOrAdd(key, static _ => new CachedStatsEntry());
    }

    private StatsMutationToken BeginStatsMutation(string databaseKey, string queue)
    {
        var entry = GetOrAddStatsEntry((databaseKey, queue));
        long epoch;
        lock (entry.Gate)
        {
            entry.ActiveMutations++;
            entry.Epoch++;
            epoch = entry.Epoch;
        }
        return new StatsMutationToken(databaseKey, queue, epoch);
    }

    private void EndStatsMutationNoChange(StatsMutationToken token)
    {
        if (!_statsCache.TryGetValue((token.DatabaseKey, token.Queue), out var entry)) { return; }
        lock (entry.Gate)
        {
            if (entry.ActiveMutations > 0) { entry.ActiveMutations--; }
        }
    }

    private void EndStatsMutationInvalidate(StatsMutationToken token)
    {
        if (!_statsCache.TryGetValue((token.DatabaseKey, token.Queue), out var entry)) { return; }
        lock (entry.Gate)
        {
            if (entry.ActiveMutations > 0) { entry.ActiveMutations--; }
            entry.Dirty = true;
            entry.CanApplyDeltas = false;
        }
    }

    private void EndStatsMutationSent(StatsMutationToken token, long added, bool immediateOnly, long minDueMs)
    {
        if (!_statsCache.TryGetValue((token.DatabaseKey, token.Queue), out var entry)) { return; }
        lock (entry.Gate)
        {
            if (entry.ActiveMutations > 0) { entry.ActiveMutations--; }
            if (added == 0) { return; }
            if (!immediateOnly || entry.Dirty || !entry.CanApplyDeltas || entry.Stats is null
                || entry.ActiveMutations != 0 || entry.Epoch != token.Epoch)
            {
                entry.Dirty = true;
                entry.CanApplyDeltas = false;
                return;
            }
            var stats = entry.Stats;
            entry.Stats = stats with
            {
                Ready = stats.Ready + added,
                Enqueued = stats.Enqueued + added,
                OldestReadyAt = stats.OldestReadyAt ?? DateTimeOffset.FromUnixTimeMilliseconds(minDueMs),
            };
        }
    }

    private void EndStatsMutationReceivedSummary(StatsMutationToken token, int deliveredCount, bool anyAttemptGt1, long minExpiresMs, int deadLettered)
    {
        if (deliveredCount > 0)
        {
            RecordLastReceivedAt(token.DatabaseKey, token.Queue, _time.GetUtcNow().ToUnixTimeMilliseconds());
        }
        if (!_statsCache.TryGetValue((token.DatabaseKey, token.Queue), out var entry)) { return; }
        var canDelta = deadLettered == 0 && deliveredCount > 0 && !anyAttemptGt1;
        lock (entry.Gate)
        {
            if (entry.ActiveMutations > 0) { entry.ActiveMutations--; }
            if (deliveredCount == 0 && deadLettered == 0) { return; }
            if (!canDelta || entry.Dirty || !entry.CanApplyDeltas || entry.Stats is null
                || entry.ActiveMutations != 0 || entry.Epoch != token.Epoch)
            {
                entry.Dirty = true;
                entry.CanApplyDeltas = false;
                return;
            }
            var stats = entry.Stats;
            var newReady = Math.Max(0L, stats.Ready - deliveredCount);
            if (newReady > 0)
            {
                entry.Dirty = true;
                entry.CanApplyDeltas = false;
                return;
            }
            entry.Stats = stats with
            {
                Ready = 0L,
                InFlight = stats.InFlight + deliveredCount,
                OldestReadyAt = null,
            };
            if (minExpiresMs < long.MaxValue && (entry.NextTransitionAtMs == 0 || minExpiresMs < entry.NextTransitionAtMs))
            {
                entry.NextTransitionAtMs = minExpiresMs;
            }
        }
    }

    private void EndStatsMutationReceived(StatsMutationToken token, IReadOnlyList<QueueDelivery> deliveries, int deadLettered)
    {
        var minExpires = long.MaxValue;
        var anyAttemptGt1 = false;
        for (var i = 0; i < deliveries.Count; i++)
        {
            if (deliveries[i].Attempt > 1)
            {
                anyAttemptGt1 = true;
                break;
            }
            var expMs = deliveries[i].ExpiresAt.ToUnixTimeMilliseconds();
            if (expMs < minExpires) { minExpires = expMs; }
        }
        EndStatsMutationReceivedSummary(token, deliveries.Count, anyAttemptGt1, minExpires, deadLettered);
    }

    private void EndStatsMutationAcked(StatsMutationToken token, int count)
    {
        if (!_statsCache.TryGetValue((token.DatabaseKey, token.Queue), out var entry)) { return; }
        lock (entry.Gate)
        {
            if (entry.ActiveMutations > 0) { entry.ActiveMutations--; }
            if (count <= 0) { return; }
            if (entry.Dirty || !entry.CanApplyDeltas || entry.Stats is null
                || entry.ActiveMutations != 0 || entry.Epoch != token.Epoch)
            {
                entry.Dirty = true;
                entry.CanApplyDeltas = false;
                return;
            }
            var stats = entry.Stats;
            entry.Stats = stats with
            {
                InFlight = Math.Max(0L, stats.InFlight - count),
                Acknowledged = stats.Acknowledged + count,
            };
        }
    }

    private async ValueTask<QueueOutcome> GetQueueStatsCachedAsync(string databaseKey, string queue, CancellationToken ct)
    {
        var key = (databaseKey, queue);
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (_statsCache.TryGetValue(key, out var cached))
        {
            lock (cached.Gate)
            {
                if (cached.Stats is { } snapshot
                    && _time.GetElapsedTime(cached.ComputedAtTimestamp) < StatsCacheTtl
                    && (cached.NextTransitionAtMs == 0 || nowMs < cached.NextTransitionAtMs)
                    && (!cached.Dirty || cached.ActiveMutations > 0))
                {
                    return EnrichStats(databaseKey, snapshot);
                }
            }
        }

        var task = _statsInFlight.GetOrAdd(key, k => LoadAndCacheStatsAsync(k.DatabaseKey, k.Queue));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _statsInFlight.TryRemove(new KeyValuePair<(string DatabaseKey, string Queue), Task<QueueOutcome>>(key, task));
        }
    }

    private async Task<QueueOutcome> LoadAndCacheStatsAsync(string databaseKey, string queue)
    {
        var key = (databaseKey, queue);
        var entry = GetOrAddStatsEntry(key);
        StatsLoadToken start;
        lock (entry.Gate)
        {
            start = new StatsLoadToken(entry.Epoch, entry.ActiveMutations);
        }
        var sampledAtTimestamp = _time.GetTimestamp();
        var sampleOutcome = await _engine.GetQueueStatsSampleAsync(databaseKey, queue, CancellationToken.None).ConfigureAwait(false);
        return sampleOutcome switch
        {
            QueueStatsSample sample => StoreStatsSample(databaseKey, entry, sample, sampledAtTimestamp, start),
            QueueFailure failure => HandleStatsMiss(databaseKey, queue, entry, failure, start),
            StorageFailure storage => storage,
        };
    }

    private QueueOutcome StoreStatsSample(string databaseKey, CachedStatsEntry entry, QueueStatsSample sample, long sampledAtTimestamp, StatsLoadToken start)
    {
        lock (entry.Gate)
        {
            var clean = start.ActiveMutations == 0 && entry.ActiveMutations == 0 && entry.Epoch == start.Epoch;
            entry.Stats = sample.Stats;
            entry.ComputedAtTimestamp = sampledAtTimestamp;
            entry.NextTransitionAtMs = sample.NextTransitionAtMs;
            entry.Dirty = !clean;
            entry.CanApplyDeltas = clean;
        }
        return EnrichStats(databaseKey, sample.Stats);
    }

    private QueueFailure HandleStatsMiss(string databaseKey, string queue, CachedStatsEntry entry, QueueFailure failure, StatsLoadToken start)
    {
        if (failure.Status == 404)
        {
            lock (entry.Gate)
            {
                if (start.ActiveMutations == 0 && entry.ActiveMutations == 0 && entry.Epoch == start.Epoch)
                {
                    _statsCache.TryRemove((databaseKey, queue), out _);
                }
            }
        }
        return failure;
    }

    private async ValueTask<QueueOutcome> ListQueuesCachedAsync(string databaseKey, ListQueues command, CancellationToken ct)
    {
        var namesOutcome = await _engine.ListQueueNamesAsync(databaseKey, command.Limit, command.Cursor, ct).ConfigureAwait(false);
        if (namesOutcome is QueueFailure failure) { return failure; }
        if (namesOutcome is StorageFailure storage) { return storage; }
        if (namesOutcome is not QueueNamesPage page) { return new QueueList([]); }

        if (page.Names.Count == 0)
        {
            return new QueueList([], page.NextCursor);
        }

        List<QueueStats> list = new(page.Names.Count);
        for (var i = 0; i < page.Names.Count; i++)
        {
            var outcome = await GetQueueStatsCachedAsync(databaseKey, page.Names[i], ct).ConfigureAwait(false);
            switch (outcome)
            {
                case QueueStats stats:
                    list.Add(stats);
                    break;
                case QueueFailure { Status: 404 }:
                    break;
                case QueueFailure err:
                    return err;
                case StorageFailure st:
                    return st;
            }
        }
        return new QueueList(list, page.NextCursor);
    }

    internal void RecordTransactionEnqueues(string databaseKey, IReadOnlyList<(string Queue, long Bytes)> enqueues)
    {
        if (_metrics is not { } metrics)
        {
            return;
        }

        for (var i = 0; i < enqueues.Count; i++)
        {
            metrics.RecordTransactionEnqueue(databaseKey, enqueues[i].Queue, enqueues[i].Bytes);
        }
    }

    internal void RecordTransactionAcks(string databaseKey, IReadOnlyList<(string Queue, string Lease)> acks)
    {
        if (_metrics is not { } metrics)
        {
            return;
        }

        for (var i = 0; i < acks.Count; i++)
        {
            metrics.RecordTransactionAck(databaseKey, acks[i].Queue, acks[i].Lease);
        }
    }

    internal bool TryGetCachedStats(string databaseKey, string queue, out QueueStats stats, out bool fresh)
    {
        stats = null!;
        fresh = false;
        if (!_statsCache.TryGetValue((databaseKey, queue), out var entry))
        {
            return false;
        }

        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (entry.Gate)
        {
            if (entry.Stats is not { } snapshot)
            {
                return false;
            }

            stats = EnrichStats(databaseKey, snapshot);
            fresh = _time.GetElapsedTime(entry.ComputedAtTimestamp) < StatsCacheTtl
                && (entry.NextTransitionAtMs == 0 || nowMs < entry.NextTransitionAtMs)
                && (!entry.Dirty || entry.ActiveMutations > 0);
            return true;
        }
    }

    private void InvalidateStats(string databaseKey, string queue)
    {
        if (_statsCache.TryGetValue((databaseKey, queue), out var entry))
        {
            lock (entry.Gate)
            {
                entry.Epoch++;
                entry.Dirty = true;
                entry.CanApplyDeltas = false;
            }
        }
    }

    private void InvalidateDatabaseStats(string databaseKey)
    {
        foreach (var key in _statsCache.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                _statsCache.TryRemove(key, out _);
            }
        }
    }
}
