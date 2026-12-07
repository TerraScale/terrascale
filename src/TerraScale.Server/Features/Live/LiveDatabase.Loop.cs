using TerraScale.Engine;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveDatabase
{
    private const double EwmaWeight = 0.25;
    private const double IntervalFactor = 4;

    private double _ewmaMs;
    private long _lastTickEnd;
    private bool _backoff;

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
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                while (reader.TryRead(out _))
                {
                }

                if (!HasDirty())
                {
                    continue;
                }

                await PaceAsync(cancellationToken);
                while (HasDirty())
                {
                    await TickAsync(cancellationToken);
                    if (HasDirty())
                    {
                        await Task.Delay(NextInterval(), _timeProvider, cancellationToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private bool HasDirty()
    {
        lock (_lock)
        {
            return _dirty > 0 && !_deleted;
        }
    }

    private TimeSpan NextInterval()
    {
        if (_backoff)
        {
            return _config.MaxTickInterval;
        }

        var millis = Math.Clamp(IntervalFactor * _ewmaMs, _config.MinTickInterval.TotalMilliseconds, _config.MaxTickInterval.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(millis);
    }

    private async ValueTask PaceAsync(CancellationToken cancellationToken)
    {
        if (_lastTickEnd == 0)
        {
            return;
        }

        var wait = NextInterval() - _timeProvider.GetElapsedTime(_lastTickEnd);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _timeProvider, cancellationToken);
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        await _registry.RequerySlots.WaitAsync(cancellationToken);
        var started = _timeProvider.GetTimestamp();
        LiveTick? tick = null;
        try
        {
            tick = Collect();
            if (tick.Unresolved.Count > 0)
            {
                await ResolveDependenciesAsync(tick.Unresolved, cancellationToken);
            }

            if (tick.Batch.Count == 0)
            {
                return;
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
                LiveBatchResult result => Apply(current, result.Watermark, result.Results),
                DatabaseAbsent => ApplyAbsent(current),
                StorageFailure storage => ApplyFailure(current, storage.Detail),
            };
            _backoff = failure is not null;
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

            _backoff = true;
        }
        finally
        {
            _registry.RequerySlots.Release();
            var elapsed = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            _ewmaMs = _ewmaMs == 0 ? elapsed : (EwmaWeight * elapsed) + ((1 - EwmaWeight) * _ewmaMs);
            _lastTickEnd = _timeProvider.GetTimestamp();
        }
    }

    private LiveTick Collect()
    {
        var tick = new LiveTick();
        lock (_lock)
        {
            tick.RestoreGen = _restoreGen;
            var stale = _dependenciesStale;
            _dependenciesStale = false;
            foreach (var query in _queries.Values)
            {
                if (stale || !query.DependenciesResolved)
                {
                    tick.Unresolved.Add(query);
                }

                if (query.Dirty)
                {
                    ClearDirty(query);
                    tick.Batch[query.Key] = query.Spec;
                    tick.Members.Add(query);
                }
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
                if (!_queries.TryGetValue(query.Key, out var current) || !ReferenceEquals(current, query))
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
                TopUp(tick, cutSeq);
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

            if (_restoreGen != tick.RestoreGen)
            {
                return;
            }

            if (_notifiedSeq >= cutSeq)
            {
                TopUp(tick, cutSeq);
                return;
            }

            _notifiedSeq = cutSeq;
            MarkAllDirty(cutSeq, force: true);
        }
    }

    private void TopUp(LiveTick tick, long cutSeq)
    {
        if (_dirty == 0)
        {
            return;
        }

        foreach (var query in _queries.Values)
        {
            if (!query.Dirty || !query.DependenciesResolved || tick.Batch.ContainsKey(query.Key))
            {
                continue;
            }

            if (query.DirtySeq <= cutSeq)
            {
                ClearDirty(query);
            }

            tick.Batch[query.Key] = query.Spec;
            tick.Members.Add(query);
        }
    }

    private string? Apply(LiveTick tick, LiveWatermark watermark, IReadOnlyDictionary<string, LiveQueryItemOutcome> results)
    {
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            if (_restoreGen != tick.RestoreGen)
            {
                return null;
            }

            _watermark = watermark;
            foreach (var (key, outcome) in results)
            {
                if (_queries.TryGetValue(key, out var query))
                {
                    query.Apply(outcome);
                    notify = SubscribersOf(query, notify);
                }
            }
        }

        Notify(notify);
        return null;
    }

    private string? ApplyAbsent(LiveTick tick)
    {
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            _watermark ??= _registry.EmptyWatermark;
            foreach (var query in tick.Members)
            {
                if (IsCurrent(query) && query.Apply(EmptySnapshot(query.Spec)))
                {
                    notify = SubscribersOf(query, notify);
                }
            }
        }

        Notify(notify);
        return null;
    }

    private string? ApplyFailure(LiveTick tick, string detail)
    {
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            foreach (var query in tick.Members)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                MarkDirty(query);
                if (query.Latest is null && query.Apply(new LiveQueryError(LiveErrorCodes.StorageFailure, detail, Retryable: true)))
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
