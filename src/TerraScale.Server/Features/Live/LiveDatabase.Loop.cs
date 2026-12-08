using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveDatabase
{
    private const double EwmaWeight = 0.25;
    private const double IntervalFactor = 2;
    private const double BackoffFactor = 4;
    private const double UnknownCostMs = 1;

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private static readonly Dictionary<string, LiveQueryItemOutcome> NoResults = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, TimeSpan> NoCosts = new(StringComparer.Ordinal);

    private long _lastTickEnd;
    private long _lastPrompt;
    private long _retryAfter;
    private long _lightNotBefore;
    private long _heavyNotBefore;
    private long _lastBroadcast;
    private LiveWatermark? _broadcast;
    private double _lightEwmaMs;
    private double _lightRoundMs;
    private long _round;
    private bool _heavyTurn;

    private sealed class LiveTick
    {
        public Dictionary<string, LiveQuerySpec> Batch { get; } = new(StringComparer.Ordinal);

        public List<LiveSharedQuery> Members { get; } = [];

        public List<LiveSharedQuery> Unresolved { get; } = [];

        public HashSet<LiveStreamSession>? Prompt { get; set; }

        public bool Light { get; set; }

        public bool Carried { get; set; }

        public bool RoundOpen { get; set; }

        public bool Clamped { get; set; }

        public bool Urgent { get; set; }

        public bool Synthetic { get; set; }

        public bool All { get; set; }

        public long RestoreGen { get; set; }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var reader = _wake.Reader;
        using var alarm = _timeProvider.CreateTimer(static state => ((LiveDatabase)state!).Wake(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            while (true)
            {
                while (reader.TryRead(out _))
                {
                }

                var wait = NextWork();
                if (wait is { } due && due <= TimeSpan.Zero)
                {
                    await TickAsync(cancellationToken);
                    continue;
                }

                alarm.Change(wait ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (!await reader.WaitToReadAsync(cancellationToken))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan? NextWork()
    {
        lock (_lock)
        {
            if (_deleted)
            {
                return null;
            }

            long? due = WatermarkPending ? WatermarkDue() : null;
            if (_prompt.Count > 0 && PromptDue() is var prompt && (due is null || prompt < due))
            {
                due = prompt;
            }

            if (_dirty > 0)
            {
                var opening = Pressing();
                foreach (var query in _queries.Values)
                {
                    if (query.Dirty && DueAt(query, opening) is var queryDue && (due is null || queryDue < due))
                    {
                        due = queryDue;
                    }
                }
            }

            return due is { } at ? Until(_timeProvider.GetTimestamp(), at) : null;
        }
    }

    private bool WatermarkPending => _notifiedSeq > _broadcastSeq;

    private long WatermarkDue() => Math.Max(
        Math.Max(_lastTickEnd + Ticks(_config.MinTickInterval), _lastBroadcast == 0 ? 0 : _lastBroadcast + Ticks(_config.WatermarkInterval)),
        _retryAfter);

    private long PromptDue() => Math.Max(Math.Max(_lastTickEnd + Ticks(_config.MinTickInterval), _lastPrompt == 0 ? 0 : _lastPrompt + Ticks(_config.PromptInterval)), _retryAfter);

    private long DueAt(LiveSharedQuery query, HashSet<LiveSharedQuery>? opening) => Heavy(query)
        ? Math.Max(Math.Max(query.NextDue, _heavyNotBefore), query.RetryAt)
        : Math.Max(Urgent(query, opening) ? _lastTickEnd + Ticks(_config.MinTickInterval) : _lightNotBefore, query.RetryAt);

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
            if (Synthetic(tick) is { } advanced)
            {
                Apply(tick, new LiveBatchResult(advanced, NoResults, NoCosts));
                return;
            }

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
                StorageFailure storage => ApplyFailure(current, DocumentEngine.LiveStorageFailure(storage), storage.Detail),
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
                ApplyFailure(tick, new LiveQueryError(LiveErrorCodes.StorageFailure, "Live evaluation failed; retrying.", Retryable: true), exception.Message);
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
        var heavy = new List<LiveSharedQuery>();
        var light = new List<LiveSharedQuery>();
        lock (_lock)
        {
            var now = _timeProvider.GetTimestamp();
            tick.RestoreGen = _restoreGen;
            if (_prompt.Count > 0)
            {
                tick.Prompt = _prompt;
                _prompt = new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
                _lastPrompt = now;
            }

            var stale = _dependenciesStale;
            _dependenciesStale = false;
            var lightDue = now >= _lightNotBefore;
            var opening = Pressing();
            foreach (var query in _queries.Values)
            {
                if (stale || !query.DependenciesResolved)
                {
                    tick.Unresolved.Add(query);
                }

                if (!query.Dirty || DueAt(query, opening) > now)
                {
                    continue;
                }

                if (Heavy(query))
                {
                    heavy.Add(query);
                }
                else if (lightDue || Urgent(query, opening))
                {
                    light.Add(query);
                }
            }

            if (!_heavyTurn || heavy.Count == 0)
            {
                CollectLight(tick, light, opening);
                if (!lightDue && tick.Members.Count > 0)
                {
                    tick.Urgent = true;
                    tick.Carried = true;
                }
            }

            _heavyTurn = false;
            tick.Light = tick.Members.Count > 0;
            if (!tick.Light)
            {
                heavy.Sort(static (a, b) => a.Deferred != b.Deferred ? (a.Deferred ? -1 : 1) : a.CostMs.CompareTo(b.CostMs));
                foreach (var query in heavy)
                {
                    query.Deferred = false;
                    Add(tick, query);
                }
            }

            tick.All = tick.Members.Count == _queries.Count;
        }

        return tick;
    }

    private void CollectLight(LiveTick tick, List<LiveSharedQuery> due, HashSet<LiveSharedQuery>? opening)
    {
        if (due.Count == 0)
        {
            return;
        }

        var round = _round == 0 ? _dirtyOrder : _round;
        var light = due.FindAll(query => Urgent(query, opening) || query.DirtyOrder <= round);
        if (light.Count == 0)
        {
            round = _dirtyOrder;
            light = due;
        }

        _round = round;
        tick.Carried = light.Count < due.Count;
        var budget = _config.TickSlice.TotalMilliseconds;
        var total = 0.0;
        foreach (var query in light)
        {
            total += Estimate(query);
        }

        if (total <= budget)
        {
            foreach (var query in light)
            {
                Add(tick, query);
            }

            return;
        }

        light.Sort((a, b) => Urgent(a, opening) != Urgent(b, opening) ? (Urgent(a, opening) ? -1 : 1) : a.DirtyOrder.CompareTo(b.DirtyOrder));
        var waiting = new HashSet<LiveSharedQuery>(light, ReferenceEqualityComparer.Instance);
        var spent = 0.0;
        foreach (var query in light)
        {
            if (spent >= budget)
            {
                break;
            }

            if (!waiting.Contains(query) || (tick.Members.Count > 0 && spent + Estimate(query) > budget))
            {
                continue;
            }

            spent += Take(tick, waiting, query);
            if (!_subscribers.TryGetValue(query, out var streams))
            {
                continue;
            }

            foreach (var stream in streams)
            {
                var siblings = stream.Shared;
                for (var i = 0; i < siblings.Count && spent < budget; i++)
                {
                    if (waiting.Contains(siblings[i]) && spent + Estimate(siblings[i]) <= budget)
                    {
                        spent += Take(tick, waiting, siblings[i]);
                    }
                }

                if (spent >= budget)
                {
                    break;
                }
            }
        }

        tick.RoundOpen = waiting.Count > 0;
        tick.Carried |= tick.RoundOpen;
    }

    private HashSet<LiveSharedQuery>? Pressing()
    {
        if (_opening.Count == 0 && _awaiting.Count == 0)
        {
            return null;
        }

        var queries = new HashSet<LiveSharedQuery>(ReferenceEqualityComparer.Instance);
        foreach (var stream in _opening)
        {
            queries.UnionWith(stream.Shared);
        }

        foreach (var stream in _awaiting.Keys)
        {
            queries.UnionWith(stream.Shared);
        }

        return queries;
    }

    private static bool Urgent(LiveSharedQuery query, HashSet<LiveSharedQuery>? opening) =>
        query.Latest is null || (opening is not null && opening.Contains(query));

    private static double Take(LiveTick tick, HashSet<LiveSharedQuery> waiting, LiveSharedQuery query)
    {
        waiting.Remove(query);
        Add(tick, query);
        return Estimate(query);
    }

    private static void Add(LiveTick tick, LiveSharedQuery query)
    {
        tick.Batch[query.Key] = query.Spec;
        tick.Members.Add(query);
    }

    private static double Estimate(LiveSharedQuery query) => query.CostMs > 0 ? query.CostMs : UnknownCostMs;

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
                TopUp(tick);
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

            if (_notifiedSeq < cutSeq && tick.Members.Count == 0 && _watermark is not null && !Stalled())
            {
                tick.Clamped = true;
                return;
            }

            if (_notifiedSeq < cutSeq)
            {
                _notifiedSeq = cutSeq;
                MarkAllDirty(cutSeq);
            }

            _stallSeq = -1;
            TopUp(tick);
        }
    }

    private void TopUp(LiveTick tick)
    {
        if (!tick.Light || tick.Carried || _dirty == 0)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        foreach (var query in _queries.Values)
        {
            if (query.Dirty && query.DependenciesResolved && !Heavy(query) && query.RetryAt <= now && tick.Batch.TryAdd(query.Key, query.Spec))
            {
                tick.Members.Add(query);
            }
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
                Requeue(tick);
                return null;
            }

            if (Unannounced(watermark))
            {
                Requeue(tick);
                Wake();
                return null;
            }

            if (tick.Clamped)
            {
                watermark = Clamp(watermark);
            }

            var now = _timeProvider.GetTimestamp();
            var spent = 0.0;
            var roundOpen = tick.RoundOpen;
            foreach (var query in tick.Members)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                if (!result.Results.TryGetValue(query.Key, out var outcome))
                {
                    query.Deferred = true;
                    roundOpen = true;
                    continue;
                }

                var cost = result.Costs.TryGetValue(query.Key, out var elapsed) ? elapsed.TotalMilliseconds : 0;
                spent += cost;
                query.CostMs = query.CostMs == 0 ? cost : (EwmaWeight * cost) + ((1 - EwmaWeight) * query.CostMs);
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

                Settle(query, now, watermark.Seq + 1);
                query.Failing = false;
                if (query.Dirty)
                {
                    query.DirtyOrder = ++_dirtyOrder;
                }
            }

            if (tick.Light)
            {
                if (!tick.Urgent)
                {
                    PaceLight(spent, roundOpen, now);
                }
            }
            else if (spent > 0)
            {
                _heavyNotBefore = now + Ticks(Pace(spent));
            }

            notify = Advance(tick, watermark, now, notify);
            notify?.RemoveWhere(HoldsOtherEpoch);
        }

        Notify(notify);
        return null;
    }

    private void PaceLight(double spent, bool roundOpen, long now)
    {
        _lightRoundMs += spent;
        if (roundOpen)
        {
            _heavyTurn = true;
            _lightNotBefore = now + Ticks(_config.MinTickInterval);
            return;
        }

        _round = 0;
        _lightEwmaMs = _lightEwmaMs == 0 ? _lightRoundMs : (EwmaWeight * _lightRoundMs) + ((1 - EwmaWeight) * _lightEwmaMs);
        _lightRoundMs = 0;
        _lightNotBefore = now + Ticks(Pace(_lightEwmaMs));
    }

    private void Settle(LiveSharedQuery query, long now, long retrySeq)
    {
        if (query.Latest is { Outcome: LiveQueryError { Retryable: true } })
        {
            query.Backoff = query.Backoff == TimeSpan.Zero
                ? _config.QueryBudget * BackoffFactor
                : TimeSpan.FromTicks(Math.Min(query.Backoff.Ticks * 2, MaxBackoff.Ticks));
            query.RetryAt = now + Ticks(query.Backoff);
            MarkDirty(query, retrySeq);
            return;
        }

        query.Backoff = TimeSpan.Zero;
        query.RetryAt = 0;
    }

    private TimeSpan Pace(double costMs) => TimeSpan.FromMilliseconds(Math.Clamp(
        IntervalFactor * costMs,
        _config.MinTickInterval.TotalMilliseconds,
        _config.MaxTickInterval.TotalMilliseconds));

    private HashSet<LiveStreamSession>? Current(LiveSharedQuery query, LiveWatermark watermark, HashSet<LiveStreamSession>? notify)
    {
        if (query.Latest is not { } latest
            || (query.Dirty
                && query.MinDirtySeq <= watermark.Seq
                && (latest.Outcome is not LiveQueryError || query.CurrentThrough is not { } existing || existing.RestoreEpoch != watermark.RestoreEpoch)))
        {
            return notify;
        }

        if (query.CurrentThrough is not { } through
            || through.RestoreEpoch != watermark.RestoreEpoch
            || (_broadcast is { } sent && Older(through, sent)))
        {
            notify = SubscribersOf(query, notify);
        }

        query.CurrentThrough = watermark;
        return notify;
    }

    private HashSet<LiveStreamSession>? Advance(LiveTick tick, LiveWatermark watermark, long now, HashSet<LiveStreamSession>? notify)
    {
        _watermark = watermark;
        if (_opening.Count > 0)
        {
            notify ??= new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
            notify.UnionWith(_opening);
        }

        if (tick.Prompt is { } prompt)
        {
            prompt.IntersectWith(_streams);
            if (notify is null)
            {
                notify = prompt;
            }
            else
            {
                notify.UnionWith(prompt);
            }
        }

        if (tick.Synthetic)
        {
            foreach (var stream in _awaiting.Keys)
            {
                foreach (var query in stream.Shared)
                {
                    notify = Current(query, watermark, notify);
                }
            }
        }
        else
        {
            foreach (var query in _queries.Values)
            {
                notify = Current(query, watermark, notify);
            }
        }

        notify = Answer(notify);

        if (tick.Synthetic || !WatermarkPending || (_lastBroadcast != 0 && now < _lastBroadcast + Ticks(_config.WatermarkInterval)))
        {
            return notify;
        }

        _lastBroadcast = now;
        _broadcastSeq = watermark.Seq;
        _broadcast = watermark;
        if (_streams.Count == 0)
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
                Requeue(tick);
                return null;
            }

            var now = _timeProvider.GetTimestamp();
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

                Settle(query, now, 0);
            }

            notify = Advance(tick, _watermark ?? _registry.EmptyWatermark, now, notify);
            notify?.RemoveWhere(HoldsOtherEpoch);
        }

        Notify(notify);
        return null;
    }

    private string? ApplyFailure(LiveTick tick, LiveQueryError error, string detail)
    {
        HashSet<LiveStreamSession>? notify = null;
        lock (_lock)
        {
            var retryAt = _timeProvider.GetTimestamp() + Ticks(_config.MaxTickInterval);
            _retryAfter = retryAt;
            Requeue(tick);

            foreach (var query in tick.Members)
            {
                if (!IsCurrent(query))
                {
                    continue;
                }

                MarkDirty(query);
                query.DirtyOrder = ++_dirtyOrder;
                query.Failing = true;
                query.RetryAt = retryAt;
                if (query.Latest is null && Store(query, error))
                {
                    notify = SubscribersOf(query, notify);
                }
            }

            if (_opening.Count > 0)
            {
                notify ??= new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
                notify.UnionWith(_opening);
            }

            notify?.RemoveWhere(HoldsOtherEpoch);
        }

        Notify(notify);
        return detail;
    }

    private void Requeue(LiveTick tick)
    {
        if (tick.Prompt is { } prompt)
        {
            prompt.IntersectWith(_streams);
            _prompt.UnionWith(prompt);
        }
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
