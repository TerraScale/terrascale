using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveDatabase
{
    private const double EwmaWeight = 0.25;
    private const double IntervalFactor = 4;

    private long _lastTickEnd;
    private long _retryAfter;
    private long _heavyNotBefore;

    private sealed class LiveTick
    {
        public Dictionary<string, LiveQuerySpec> Batch { get; } = new(StringComparer.Ordinal);

        public List<LiveSharedQuery> Members { get; } = [];

        public List<LiveSharedQuery> Unresolved { get; } = [];

        public bool All { get; set; }

        public long RestoreGen { get; set; }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var reader = _wake.Reader;
        try
        {
            while (true)
            {
                while (reader.TryRead(out _))
                {
                }

                var wait = NextWork();
                if (wait is null)
                {
                    if (!await reader.WaitToReadAsync(cancellationToken))
                    {
                        return;
                    }
                }
                else if (wait.Value > TimeSpan.Zero)
                {
                    if (!await SleepAsync(reader, wait.Value, cancellationToken))
                    {
                        return;
                    }
                }
                else
                {
                    await TickAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<bool> SleepAsync(ChannelReader<bool> reader, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var woken = reader.WaitToReadAsync(stop.Token).AsTask();
        var elapsed = Task.Delay(wait, _timeProvider, stop.Token);
        var first = await Task.WhenAny(woken, elapsed);
        await stop.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return !ReferenceEquals(first, woken) || !woken.IsCompletedSuccessfully || woken.Result;
    }

    private TimeSpan? NextWork()
    {
        lock (_lock)
        {
            if (_deleted)
            {
                return null;
            }

            var now = _timeProvider.GetTimestamp();
            long? due = _watermarkDue ? Math.Max(_lastTickEnd + Ticks(_config.MinTickInterval), _retryAfter) : null;
            if (_dirty > 0)
            {
                foreach (var query in _queries.Values)
                {
                    if (query.Dirty && DueAt(query) is var queryDue && (due is null || queryDue < due))
                    {
                        due = queryDue;
                    }
                }
            }

            return due is { } at ? Until(now, at) : null;
        }
    }

    private long DueAt(LiveSharedQuery query) =>
        Heavy(query) ? Math.Max(query.NextDue, _heavyNotBefore) : query.NextDue;

    private bool Heavy(LiveSharedQuery query) => query.CostMs >= _config.TickSlice.TotalMilliseconds;

    private TimeSpan Until(long now, long at) => at <= now ? TimeSpan.Zero : _timeProvider.GetElapsedTime(now, at);

    private long Ticks(TimeSpan interval) => (long)(interval.TotalSeconds * _timeProvider.TimestampFrequency);

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var slot = await _registry.Scheduler.AcquireAsync(ProjectId, cancellationToken);
        LiveTick? tick = null;
        try
        {
            tick = Collect();
            if (tick.Unresolved.Count > 0)
            {
                await ResolveDependenciesAsync(tick.Unresolved, cancellationToken);
            }

            var current = tick;
            var outcome = await _engine.ExecuteLiveBatchAsync(
                DatabaseKey,
                current.Batch,
                _config.Limits,
                (seq, token) => WaitForNotifiedSeqAsync(current, seq, token),
                cancellationToken);
            var failure = outcome switch
            {
                LiveBatchResult result => Apply(current, result),
                DatabaseAbsent => ApplyAbsent(current),
                StorageFailure storage => ApplyFailure(current, storage.Detail),
            };
            if (failure is { } detail)
            {
                LogBatchFailure(_logger, DatabaseKey, detail);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogBatchCrash(_logger, DatabaseKey, exception);
            if (tick is not null)
            {
                ApplyFailure(tick, "Live evaluation failed; retrying.");
            }
        }
        finally
        {
            _lastTickEnd = _timeProvider.GetTimestamp();
        }
    }

    private LiveTick Collect()
    {
        var tick = new LiveTick();
        var due = new List<LiveSharedQuery>();
        lock (_lock)
        {
            var now = _timeProvider.GetTimestamp();
            tick.RestoreGen = _restoreGen;
            var stale = _dependenciesStale;
            _dependenciesStale = false;
            _watermarkDue = false;
            foreach (var query in _queries.Values)
            {
                if (stale || !query.DependenciesResolved)
                {
                    tick.Unresolved.Add(query);
                }

                if (query.Dirty && DueAt(query) <= now)
                {
                    due.Add(query);
                }
            }

            due.Sort(static (a, b) => a.Deferred != b.Deferred ? (a.Deferred ? -1 : 1) : a.CostMs.CompareTo(b.CostMs));
            foreach (var query in due)
            {
                query.Deferred = false;
                tick.Batch[query.Key] = query.Spec;
                tick.Members.Add(query);
            }

            tick.All = tick.Members.Count == _queries.Count;
        }

        return tick;
    }

    private async ValueTask ResolveDependenciesAsync(List<LiveSharedQuery> queries, CancellationToken cancellationToken)
    {
        foreach (var query in queries)
        {
            var single = new Dictionary<string, LiveQuerySpec>(1, StringComparer.Ordinal) { [query.Key] = query.Spec };
            var outcome = await _engine.ResolveLiveDependenciesAsync(DatabaseKey, single, cancellationToken);
            lock (_lock)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                switch (outcome)
                {
                    case LiveDependencies dependencies:
                        Reindex(
                            query,
                            new HashSet<string>(dependencies.Collections, StringComparer.Ordinal),
                            new HashSet<string>(dependencies.ReplicatedCollections, StringComparer.Ordinal));
                        break;
                    case DatabaseAbsent:
                        Reindex(query, new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case StorageFailure:
                        query.DependenciesResolved = false;
                        MarkDirty(query);
                        break;
                }
            }
        }
    }

    private async ValueTask WaitForNotifiedSeqAsync(LiveTick tick, long cutSeq, CancellationToken cancellationToken)
    {
        TaskCompletionSource waiter;
        lock (_lock)
        {
            if (_restoreGen != tick.RestoreGen)
            {
                return;
            }

            if (tick.All || _notifiedSeq >= cutSeq)
            {
                _notifiedSeq = Math.Max(_notifiedSeq, cutSeq);
                return;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _seqWaiter = waiter;
            _seqTarget = cutSeq;
        }

        await Task.WhenAny(waiter.Task, Task.Delay(_config.WatermarkWaitTimeout, _timeProvider, cancellationToken));
        lock (_lock)
        {
            if (ReferenceEquals(_seqWaiter, waiter))
            {
                _seqWaiter = null;
            }

            if (_restoreGen != tick.RestoreGen || _notifiedSeq >= cutSeq)
            {
                return;
            }

            _notifiedSeq = cutSeq;
            MarkAllDirty(cutSeq);
        }
    }

    private string? Apply(LiveTick tick, LiveBatchResult result)
    {
        var watermark = result.Watermark;
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            if (_restoreGen != tick.RestoreGen)
            {
                return null;
            }

            var now = _timeProvider.GetTimestamp();
            var heavy = 0.0;
            foreach (var query in tick.Members)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                if (!result.Results.TryGetValue(query.Key, out var outcome))
                {
                    query.Deferred = true;
                    continue;
                }

                var cost = result.Costs.TryGetValue(query.Key, out var spent) ? spent.TotalMilliseconds : 0;
                query.CostMs = query.CostMs == 0 ? cost : (EwmaWeight * cost) + ((1 - EwmaWeight) * query.CostMs);
                if (Heavy(query))
                {
                    heavy += cost;
                }

                query.NextDue = now + Ticks(Pace(query.CostMs));
                if (query.DirtySeq <= watermark.Seq)
                {
                    ClearDirty(query);
                }
                else
                {
                    query.MinDirtySeq = watermark.Seq + 1;
                }

                if (Store(query, outcome))
                {
                    notify = SubscribersOf(query, notify);
                }
            }

            if (heavy > 0)
            {
                _heavyNotBefore = now + Ticks(Pace(heavy));
            }

            notify = Advance(watermark, notify);
        }

        Notify(notify);
        return null;
    }

    private TimeSpan Pace(double costMs) => TimeSpan.FromMilliseconds(Math.Clamp(
        IntervalFactor * costMs,
        _config.MinTickInterval.TotalMilliseconds,
        _config.MaxTickInterval.TotalMilliseconds));

    private HashSet<LiveStreamSession>? Advance(LiveWatermark watermark, HashSet<LiveStreamSession>? notify)
    {
        var advanced = _watermark is null || !LiveWire.SameWatermark(_watermark, watermark);
        _watermark = watermark;
        foreach (var query in _queries.Values)
        {
            if (query.Latest is not null && (!query.Dirty || query.MinDirtySeq > watermark.Seq))
            {
                query.CurrentThrough = watermark;
            }
        }

        if (!advanced || _streams.Count == 0)
        {
            return notify;
        }

        notify ??= new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
        notify.UnionWith(_streams);
        return notify;
    }

    private string? ApplyAbsent(LiveTick tick)
    {
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            if (_restoreGen != tick.RestoreGen)
            {
                return null;
            }

            foreach (var query in tick.Members)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                ClearDirty(query);
                if (Store(query, EmptySnapshot(query.Spec)))
                {
                    notify = SubscribersOf(query, notify);
                }
            }

            notify = Advance(_watermark ?? _registry.EmptyWatermark, notify);
        }

        Notify(notify);
        return null;
    }

    private string? ApplyFailure(LiveTick tick, string detail)
    {
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            var retryAt = _timeProvider.GetTimestamp() + Ticks(_config.MaxTickInterval);
            _watermarkDue = true;
            _retryAfter = retryAt;
            foreach (var query in tick.Members)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                MarkDirty(query);
                query.NextDue = retryAt;
                if (query.Latest is null && Store(query, new LiveQueryError(LiveErrorCodes.StorageFailure, detail, Retryable: true)))
                {
                    notify = SubscribersOf(query, notify);
                }
            }
        }

        Notify(notify);
        return detail;
    }

    private bool IsCurrent(LiveSharedQuery query) =>
        _queries.TryGetValue(query.Key, out var current) && ReferenceEquals(current, query);

    private static LiveQuerySnapshot EmptySnapshot(LiveQuerySpec spec)
    {
        if (spec.Aggregate is not null)
        {
            return new LiveQuerySnapshot(LiveCanonical.AggregateDigest([]), [], null, []);
        }

        long? total = spec.IncludeTotal && spec.DocumentId is null ? 0 : null;
        return new LiveQuerySnapshot(LiveCanonical.QueryDigest(total, []), [], total);
    }

    private static void Notify(HashSet<LiveStreamSession>? streams)
    {
        if (streams is null)
        {
            return;
        }

        foreach (var stream in streams)
        {
            stream.Signal();
        }
    }
}
