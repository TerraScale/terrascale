using System.Buffers.Text;
using System.Text;
using TerraScale.Engine;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Queues;

public readonly union ProjectQueuesQueryOutcome(ProjectQueuesResponse, AnalyticsInvalidRange, AnalyticsStorageFailure);

public readonly union ProjectQueueMetricsQueryOutcome(ProjectQueueMetricsResponse, AnalyticsInvalidRange, AnalyticsStorageFailure);

public readonly union QueueMetricsQueryOutcome(QueueMetricsResponse, AnalyticsInvalidRange, AnalyticsStorageFailure);

public sealed class QueueMetricsCluster(
    AnalyticsConfig config,
    AnalyticsStore store,
    QueueMetricsRecorder recorder,
    PeerDiscovery discovery,
    QueueMetricsPeerClient peers,
    DocumentEngine engine,
    TimeProvider timeProvider,
    QueueService queues)
{
    private const int MaxGaugeScanPerTick = 256;
    private const int MaxSqliteRefreshPerTick = 16;
    private const long GaugeRefreshIntervalMs = 60_000;
    private const double MaxRefreshBudgetMs = 20;

    private int _refreshCursor;

    public async ValueTask RefreshActiveGaugesAsync(CancellationToken cancellationToken)
    {
        var active = recorder.GetActiveSlots();
        if (active.Count == 0)
        {
            return;
        }

        var nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var started = timeProvider.GetTimestamp();
        var count = Math.Min(active.Count, MaxGaugeScanPerTick);
        var start = Math.Abs(Interlocked.Add(ref _refreshCursor, count) - count) % active.Count;
        var sqliteRefreshed = 0;
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = active[(start + i) % active.Count];
            if (queues.TryGetCachedStats(target.DatabaseKey, target.Queue, out var cachedStats, out var fresh))
            {
                recorder.RecordStats(target.DatabaseKey, cachedStats, updateRefreshTime: fresh);
                if (fresh)
                {
                    continue;
                }
            }

            if (sqliteRefreshed >= MaxSqliteRefreshPerTick
                || timeProvider.GetElapsedTime(started).TotalMilliseconds >= MaxRefreshBudgetMs
                || (target.LastGaugeRefreshMs > 0 && nowMs - target.LastGaugeRefreshMs < GaugeRefreshIntervalMs)
                || !engine.IsLocalHot(target.DatabaseKey))
            {
                continue;
            }

            sqliteRefreshed++;
            var outcome = await queues.ExecuteAsync(target.DatabaseKey, new GetQueueCommand(target.Queue), 0, cancellationToken).ConfigureAwait(false);
            if (outcome is QueueFailure { Status: 404 })
            {
                recorder.RemoveQueue(target.DatabaseKey, target.Queue);
            }
        }
    }

    public async ValueTask<ProjectQueuesQueryOutcome> QueryProjectQueuesAsync(
        string projectId,
        string? database,
        string? search,
        ProjectQueueSort sort,
        int limit,
        string? cursor,
        bool hideTenantHandles,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var end = AnalyticsWindow.Floor(now.ToUnixTimeSeconds(), AnalyticsStore.HourStep) + AnalyticsStore.HourStep;
        var start = end - (AnalyticsStore.HourStep * 24);
        var fanOut = await FanOutAsync(projectId, AnalyticsStore.QueueHourTable, start, end, database, null, includeStates: true, cancellationToken);
        if (fanOut.Failure is { } failure)
        {
            return failure;
        }

        var perQueue = new Dictionary<(string Database, string Queue), QueueBucketValues>();
        var perQueueHourly = new Dictionary<(string Database, string Queue), long[]>();
        var states = new Dictionary<(string Database, string Queue), QueueGaugeState>();
        var otherSent = 0L;
        var otherAck = 0L;
        var otherDead = 0L;
        var otherReady = 0L;
        var otherDelayed = 0L;
        var otherInFlight = 0L;
        var otherDeadGauge = 0L;
        var hasOther = false;
        long maxObservedMs = 0;

        foreach (var part in fanOut.Parts)
        {
            foreach (var row in part.Rows)
            {
                if (IsOtherRow(row.Database, row.Queue))
                {
                    if (!hideTenantHandles)
                    {
                        hasOther = true;
                        otherSent += row.Sent;
                        otherAck += row.Acknowledged;
                        otherDead += row.DeadLettered;
                        if (row.ObservedAtMs > maxObservedMs)
                        {
                            maxObservedMs = row.ObservedAtMs;
                        }
                    }
                    continue;
                }

                if (hideTenantHandles && (TenantAccess.IsTenantHandle(row.Database) || IsOtherRow(row.Database, row.Queue)))
                {
                    continue;
                }

                var key = (row.Database, row.Queue);
                if (!perQueue.TryGetValue(key, out var agg))
                {
                    perQueue[key] = agg = new QueueBucketValues();
                }

                AddRowCounts(agg, row);
                var hourIndex = (int)((row.BucketEpoch - start) / AnalyticsStore.HourStep);
                if (hourIndex is >= 0 and < 24 && row.Sent != 0)
                {
                    if (!perQueueHourly.TryGetValue(key, out var hourly))
                    {
                        perQueueHourly[key] = hourly = new long[24];
                    }

                    hourly[hourIndex] += row.Sent;
                }
                if (row.HasGauge)
                {
                    MergeRowGauge(agg, row);
                }
                if (row.ObservedAtMs > maxObservedMs)
                {
                    maxObservedMs = row.ObservedAtMs;
                }
            }

            foreach (var s in part.States)
            {
                if (IsOtherRow(s.Database, s.Queue))
                {
                    if (!hideTenantHandles)
                    {
                        hasOther = true;
                        otherReady += s.Ready;
                        otherDelayed += s.Delayed;
                        otherInFlight += s.InFlight;
                        otherDeadGauge += s.Dead;
                        if (s.ObservedAtMs > maxObservedMs)
                        {
                            maxObservedMs = s.ObservedAtMs;
                        }
                    }
                    continue;
                }

                if (hideTenantHandles && TenantAccess.IsTenantHandle(s.Database))
                {
                    continue;
                }

                var key = (s.Database, s.Queue);
                if (!states.TryGetValue(key, out var prev) || s.ObservedAtMs >= prev.ObservedAtMs)
                {
                    states[key] = new QueueGaugeState(
                        projectId,
                        s.Database,
                        s.Queue,
                        part.Region,
                        s.Ready,
                        s.Delayed,
                        s.InFlight,
                        s.Dead,
                        s.OldestReadyAgeMs,
                        s.LastReceivedAtMs,
                        s.ObservedAtMs);
                }
                if (s.ObservedAtMs > maxObservedMs)
                {
                    maxObservedMs = s.ObservedAtMs;
                }
            }
        }

        foreach (var key in states.Keys)
        {
            perQueue.TryAdd(key, new QueueBucketValues());
        }

        var entries = new List<ProjectQueueEntry>(perQueue.Count);
        foreach (var (key, values) in perQueue)
        {
            if (search is { Length: > 0 } term
                && !key.Queue.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !key.Database.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hasState = states.TryGetValue(key, out var state);
            var ready = hasState ? state!.Ready : values.Ready;
            var delayed = hasState ? state!.Delayed : values.Delayed;
            var inFlight = hasState ? state!.InFlight : values.InFlight;
            var dead = hasState ? state!.Dead : values.Dead;
            var oldestAge = hasState ? state!.OldestReadyAgeMs : values.OldestReadyAgeMs;
            var lastRecvMs = hasState ? state!.LastReceivedAtMs : values.LastReceivedAtMs;
            var observedMs = Math.Max(hasState ? state!.ObservedAtMs : 0, values.ObservedAtMs);
            if (observedMs <= 0)
            {
                observedMs = now.ToUnixTimeMilliseconds();
            }

            entries.Add(new ProjectQueueEntry(
                key.Database,
                key.Queue,
                ready,
                delayed,
                inFlight,
                dead,
                oldestAge,
                lastRecvMs is >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(lastRecvMs.Value) : null,
                values.Sent,
                values.Received,
                values.Acknowledged,
                values.Retried,
                values.LeasesExpired,
                values.DeadLettered,
                values.Replayed,
                values.Purged,
                values.BytesSent,
                QueueHistogram.SingleQuantile(values.WaitHist, values.WaitMaxMs, 0.95),
                QueueHistogram.SingleQuantile(values.ProcessHist, values.ProcessMaxMs, 0.95),
                DateTimeOffset.FromUnixTimeMilliseconds(observedMs),
                perQueueHourly.TryGetValue(key, out var sentHourly) ? sentHourly : null));
        }

        entries.Sort((a, b) => CompareEntries(a, b, sort));
        var offset = DecodeOffset(cursor);
        var slice = offset < entries.Count
            ? entries.GetRange(offset, Math.Min(limit, entries.Count - offset))
            : [];
        var nextCursor = offset + slice.Count < entries.Count ? EncodeOffset(offset + slice.Count) : null;

        ProjectQueueOther? other = hasOther && !hideTenantHandles && database is null
            ? new ProjectQueueOther(otherSent, otherAck, otherDead, otherReady, otherDelayed, otherInFlight, otherDeadGauge)
            : null;
        var observedAt = maxObservedMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(maxObservedMs) : (DateTimeOffset?)null;
        return new ProjectQueuesResponse(projectId, slice, nextCursor, observedAt, fanOut.Coverage, other);
    }

    public async ValueTask<ProjectQueueMetricsQueryOutcome> QueryProjectMetricsAsync(
        string projectId,
        string? range,
        string? database,
        bool hideTenantHandles,
        CancellationToken cancellationToken)
    {
        var resolved = AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow());
        if (resolved is AnalyticsInvalidRange invalid)
        {
            return invalid;
        }

        var window = resolved switch
        {
            AnalyticsWindow w => w,
            AnalyticsInvalidRange => default,
        };
        var span = window.EndEpoch - window.StartEpoch;
        var prevStart = window.StartEpoch - span;
        var table = window.Table == AnalyticsWindow.HourTable ? AnalyticsStore.QueueHourTable : AnalyticsStore.QueueMinuteTable;
        var fanOut = await FanOutAsync(projectId, table, prevStart, window.EndEpoch, database, null, includeStates: false, cancellationToken);
        if (fanOut.Failure is { } failure)
        {
            return failure;
        }

        var currentTotals = new QueueBucketValues();
        var previousTotals = new QueueBucketValues();
        var seriesCounts = new SortedDictionary<long, QueueBucketValues>();
        var seriesGauges = new Dictionary<long, Dictionary<(string Database, string Queue), QueueBucketValues>>();
        var perQueue = new Dictionary<(string Database, string Queue), QueueBucketValues>();
        long maxObservedMs = 0;

        foreach (var part in fanOut.Parts)
        {
            foreach (var row in part.Rows)
            {
                if (hideTenantHandles && (TenantAccess.IsTenantHandle(row.Database) || IsOtherRow(row.Database, row.Queue)))
                {
                    continue;
                }

                if (row.ObservedAtMs > maxObservedMs)
                {
                    maxObservedMs = row.ObservedAtMs;
                }

                if (row.BucketEpoch < window.StartEpoch)
                {
                    AddRowCounts(previousTotals, row);
                    continue;
                }

                AddRowCounts(currentTotals, row);
                var bucket = window.Floor(row.BucketEpoch);
                if (!seriesCounts.TryGetValue(bucket, out var point))
                {
                    seriesCounts[bucket] = point = new QueueBucketValues();
                }

                AddRowCounts(point, row);
                if (row.HasGauge)
                {
                    if (!seriesGauges.TryGetValue(bucket, out var queueMap))
                    {
                        seriesGauges[bucket] = queueMap = [];
                    }

                    var qKey = (row.Database, row.Queue);
                    if (!queueMap.TryGetValue(qKey, out var qGauge))
                    {
                        queueMap[qKey] = qGauge = new QueueBucketValues();
                    }

                    MergeRowGauge(qGauge, row);
                }

                if (!IsOtherRow(row.Database, row.Queue))
                {
                    var qKey = (row.Database, row.Queue);
                    if (!perQueue.TryGetValue(qKey, out var qAgg))
                    {
                        perQueue[qKey] = qAgg = new QueueBucketValues();
                    }

                    AddRowCounts(qAgg, row);
                    if (row.HasGauge)
                    {
                        MergeRowGauge(qAgg, row);
                    }
                }
            }
        }

        var series = BuildSeries(seriesCounts, seriesGauges);
        var items = new List<QueueRankingItem>(perQueue.Count);
        foreach (var (key, values) in perQueue)
        {
            items.Add(new QueueRankingItem(
                key.Database,
                key.Queue,
                values.Sent,
                values.Acknowledged,
                values.Retried,
                values.LeasesExpired,
                values.DeadLettered,
                values.BytesSent,
                QueueHistogram.SingleQuantile(values.WaitHist, values.WaitMaxMs, 0.95),
                QueueHistogram.SingleQuantile(values.ProcessHist, values.ProcessMaxMs, 0.95),
                values.Ready,
                values.Dead));
        }

        var topByVolume = items
            .OrderByDescending(static i => i.Sent + i.Acknowledged)
            .ThenBy(static i => i.Database, StringComparer.Ordinal)
            .ThenBy(static i => i.Name, StringComparer.Ordinal)
            .Take(10)
            .ToArray();
        var topByFailures = items
            .Where(static i => i.DeadLettered + i.Retried + i.LeasesExpired + i.Dead > 0)
            .OrderByDescending(static i => i.DeadLettered * 10 + i.LeasesExpired * 3 + i.Retried + i.Dead)
            .ThenBy(static i => i.Database, StringComparer.Ordinal)
            .ThenBy(static i => i.Name, StringComparer.Ordinal)
            .Take(10)
            .ToArray();
        var topByWaiting = items
            .Where(static i => i.WaitP95Ms is > 0)
            .OrderByDescending(static i => i.WaitP95Ms!.Value)
            .ThenBy(static i => i.Database, StringComparer.Ordinal)
            .ThenBy(static i => i.Name, StringComparer.Ordinal)
            .Take(10)
            .ToArray();

        var observedAt = maxObservedMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(maxObservedMs) : (DateTimeOffset?)null;
        return new ProjectQueueMetricsResponse(
            projectId,
            window.Range,
            database,
            observedAt,
            currentTotals.ToTotals(),
            previousTotals.ToTotals(),
            series,
            topByVolume,
            topByFailures,
            topByWaiting,
            fanOut.Coverage);
    }

    public async ValueTask<QueueMetricsQueryOutcome> QueryQueueMetricsAsync(
        string projectId,
        string database,
        string queue,
        string? range,
        CancellationToken cancellationToken)
    {
        var resolved = AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow());
        if (resolved is AnalyticsInvalidRange invalid)
        {
            return invalid;
        }

        var window = resolved switch
        {
            AnalyticsWindow w => w,
            AnalyticsInvalidRange => default,
        };
        var span = window.EndEpoch - window.StartEpoch;
        var prevStart = window.StartEpoch - span;
        var table = window.Table == AnalyticsWindow.HourTable ? AnalyticsStore.QueueHourTable : AnalyticsStore.QueueMinuteTable;
        var fanOut = await FanOutAsync(projectId, table, prevStart, window.EndEpoch, database, queue, includeStates: false, cancellationToken);
        if (fanOut.Failure is { } failure)
        {
            return failure;
        }

        var currentTotals = new QueueBucketValues();
        var previousTotals = new QueueBucketValues();
        var seriesCounts = new SortedDictionary<long, QueueBucketValues>();
        long maxObservedMs = 0;

        foreach (var part in fanOut.Parts)
        {
            foreach (var row in part.Rows)
            {
                if (row.ObservedAtMs > maxObservedMs)
                {
                    maxObservedMs = row.ObservedAtMs;
                }

                if (row.BucketEpoch < window.StartEpoch)
                {
                    AddRowCounts(previousTotals, row);
                    continue;
                }

                AddRowCounts(currentTotals, row);
                var bucket = window.Floor(row.BucketEpoch);
                if (!seriesCounts.TryGetValue(bucket, out var point))
                {
                    seriesCounts[bucket] = point = new QueueBucketValues();
                }

                AddRowCounts(point, row);
                if (row.HasGauge)
                {
                    MergeRowGauge(point, row);
                }
            }
        }

        var series = new List<QueueMetricsSeriesPoint>(seriesCounts.Count);
        foreach (var (bucket, point) in seriesCounts)
        {
            series.Add(new QueueMetricsSeriesPoint(
                DateTimeOffset.FromUnixTimeSeconds(bucket),
                point.Sent,
                point.Received,
                point.Acknowledged,
                point.Retried,
                point.LeasesExpired,
                point.DeadLettered,
                point.Replayed,
                point.Purged,
                point.BytesSent,
                point.Ready,
                point.Delayed,
                point.InFlight,
                point.Dead,
                point.OldestReadyAgeMs,
                point.LastReceivedAtMs is >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(point.LastReceivedAtMs.Value) : null,
                QueueHistogram.Compute(point.WaitHist, point.WaitMaxMs),
                QueueHistogram.Compute(point.ProcessHist, point.ProcessMaxMs)));
        }

        var observedAt = maxObservedMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(maxObservedMs) : (DateTimeOffset?)null;
        return new QueueMetricsResponse(
            projectId,
            database,
            queue,
            window.Range,
            observedAt,
            currentTotals.ToTotals(),
            previousTotals.ToTotals(),
            series,
            fanOut.Coverage);
    }

    private static List<QueueMetricsSeriesPoint> BuildSeries(
        SortedDictionary<long, QueueBucketValues> seriesCounts,
        Dictionary<long, Dictionary<(string Database, string Queue), QueueBucketValues>> seriesGauges)
    {
        var series = new List<QueueMetricsSeriesPoint>(seriesCounts.Count);
        foreach (var (bucket, point) in seriesCounts)
        {
            long ready = 0;
            long delayed = 0;
            long inFlight = 0;
            long dead = 0;
            long? oldestAge = null;
            long? lastRecvMs = null;
            if (seriesGauges.TryGetValue(bucket, out var queueMap))
            {
                foreach (var qGauge in queueMap.Values)
                {
                    ready += qGauge.Ready;
                    delayed += qGauge.Delayed;
                    inFlight += qGauge.InFlight;
                    dead += qGauge.Dead;
                    if (qGauge.OldestReadyAgeMs is { } age && (oldestAge is null || age > oldestAge))
                    {
                        oldestAge = age;
                    }

                    if (qGauge.LastReceivedAtMs is { } last && (lastRecvMs is null || last > lastRecvMs))
                    {
                        lastRecvMs = last;
                    }
                }
            }

            series.Add(new QueueMetricsSeriesPoint(
                DateTimeOffset.FromUnixTimeSeconds(bucket),
                point.Sent,
                point.Received,
                point.Acknowledged,
                point.Retried,
                point.LeasesExpired,
                point.DeadLettered,
                point.Replayed,
                point.Purged,
                point.BytesSent,
                ready,
                delayed,
                inFlight,
                dead,
                oldestAge,
                lastRecvMs is >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(lastRecvMs.Value) : null,
                QueueHistogram.Compute(point.WaitHist, point.WaitMaxMs),
                QueueHistogram.Compute(point.ProcessHist, point.ProcessMaxMs)));
        }

        return series;
    }

    private async ValueTask<FanOutResult> FanOutAsync(
        string projectId,
        string table,
        long fromEpoch,
        long toEpoch,
        string? database,
        string? queue,
        bool includeStates,
        CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var peerTasks = new Task<(PeerDescriptor Peer, QueueMetricsPartialOutcome Outcome)>[listed.Count];
        for (var i = 0; i < listed.Count; i++)
        {
            var peer = listed[i];
            peerTasks[i] = FetchPeerAsync(peer, projectId, table, fromEpoch, toEpoch, database, queue, includeStates, cancellationToken);
        }

        var local = await store.ReadLocalQueueMetricsAsync(projectId, table, fromEpoch, toEpoch, database, queue, includeStates, cancellationToken);
        if (peerTasks.Length > 0)
        {
            await Task.WhenAll(peerTasks);
        }

        if (local is AnalyticsStorageFailure storageFailure)
        {
            return new FanOutResult([], new AnalyticsCoverage(false, [], []), storageFailure);
        }

        var localRead = local switch
        {
            QueueLocalRead r => r,
            AnalyticsStorageFailure => throw new InvalidOperationException(),
        };
        var parts = new List<QueueMetricsPartialResponse>(peerTasks.Length + 1)
        {
            GetQueueMetricsPartialEndpoint.ToResponse(config.Node, config.Region, localRead),
        };
        var nodes = new List<AnalyticsNodeCoverage>(peerTasks.Length + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AnalyticsMissingNode>();
        var since = DateTimeOffset.FromUnixTimeSeconds(fromEpoch);
        foreach (var task in peerTasks)
        {
            var (peer, outcome) = task.Result;
            switch (outcome)
            {
                case QueueMetricsPartialResponse response:
                    parts.Add(response);
                    nodes.Add(new AnalyticsNodeCoverage(peer.Node, peer.Region));
                    break;
                case PeerUnreachable unreachable:
                    missing.Add(new AnalyticsMissingNode(peer.Node, peer.Region, since, unreachable.Reason));
                    break;
                case PeerRejected rejected:
                    missing.Add(new AnalyticsMissingNode(peer.Node, peer.Region, since, rejected.Reason));
                    break;
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        return new FanOutResult(parts, new AnalyticsCoverage(missing.Count == 0, nodes, missing), null);
    }

    private async Task<(PeerDescriptor Peer, QueueMetricsPartialOutcome Outcome)> FetchPeerAsync(
        PeerDescriptor peer,
        string projectId,
        string table,
        long fromEpoch,
        long toEpoch,
        string? database,
        string? queue,
        bool includeStates,
        CancellationToken cancellationToken) =>
        (peer, await peers.FetchAsync(peer, projectId, table, fromEpoch, toEpoch, database, queue, includeStates, cancellationToken));

    private static bool IsOtherRow(string database, string queue) =>
        string.Equals(database, QueueMetricsRecorder.OtherDatabaseName, StringComparison.Ordinal)
        && string.Equals(queue, QueueMetricsRecorder.OtherQueueName, StringComparison.Ordinal);

    private static void AddRowCounts(QueueBucketValues target, QueueMetricsPartialRow row)
    {
        target.Sent += row.Sent;
        target.Received += row.Received;
        target.Acknowledged += row.Acknowledged;
        target.Retried += row.Retried;
        target.LeasesExpired += row.LeasesExpired;
        target.DeadLettered += row.DeadLettered;
        target.Replayed += row.Replayed;
        target.Purged += row.Purged;
        target.BytesSent += row.BytesSent;
        target.WaitMaxMs = Math.Max(target.WaitMaxMs, row.WaitMaxMs);
        target.ProcessMaxMs = Math.Max(target.ProcessMaxMs, row.ProcessMaxMs);
        var waitLen = Math.Min(QueueHistogram.Buckets, row.WaitHist.Length);
        for (var i = 0; i < waitLen; i++)
        {
            target.WaitHist[i] += row.WaitHist[i];
        }

        var procLen = Math.Min(QueueHistogram.Buckets, row.ProcessHist.Length);
        for (var i = 0; i < procLen; i++)
        {
            target.ProcessHist[i] += row.ProcessHist[i];
        }
    }

    private static void MergeRowGauge(QueueBucketValues target, QueueMetricsPartialRow row)
    {
        if (!target.HasGauge || row.ObservedAtMs >= target.ObservedAtMs)
        {
            target.HasGauge = true;
            target.Ready = row.Ready;
            target.Delayed = row.Delayed;
            target.InFlight = row.InFlight;
            target.Dead = row.Dead;
            target.OldestReadyAgeMs = row.OldestReadyAgeMs;
            target.LastReceivedAtMs = row.LastReceivedAtMs;
            target.ObservedAtMs = row.ObservedAtMs;
        }
    }

    private static int CompareEntries(ProjectQueueEntry a, ProjectQueueEntry b, ProjectQueueSort sort)
    {
        var cmp = sort switch
        {
            ProjectQueueSort.Problems => CompareProblems(a, b),
            ProjectQueueSort.Depth => (b.Ready + b.Delayed + b.InFlight).CompareTo(a.Ready + a.Delayed + a.InFlight),
            ProjectQueueSort.Throughput => (b.Sent24h + b.Acknowledged24h).CompareTo(a.Sent24h + a.Acknowledged24h),
            ProjectQueueSort.Failures => (b.DeadLettered24h + b.Dead + b.LeasesExpired24h + b.Retried24h).CompareTo(a.DeadLettered24h + a.Dead + a.LeasesExpired24h + a.Retried24h),
            ProjectQueueSort.Name => 0,
            _ => CompareProblems(a, b),
        };
        if (cmp != 0)
        {
            return cmp;
        }

        var dbCmp = string.CompareOrdinal(a.Database, b.Database);
        return dbCmp != 0 ? dbCmp : string.CompareOrdinal(a.Name, b.Name);
    }

    private static int CompareProblems(ProjectQueueEntry a, ProjectQueueEntry b)
    {
        var cmp = ProblemRank(b).CompareTo(ProblemRank(a));
        if (cmp != 0) { return cmp; }
        cmp = b.Dead.CompareTo(a.Dead);
        if (cmp != 0) { return cmp; }
        cmp = (b.OldestReadyAgeMs ?? 0).CompareTo(a.OldestReadyAgeMs ?? 0);
        if (cmp != 0) { return cmp; }
        cmp = (b.DeadLettered24h + b.LeasesExpired24h + b.Retried24h).CompareTo(a.DeadLettered24h + a.LeasesExpired24h + a.Retried24h);
        return cmp != 0 ? cmp : (b.Ready + b.InFlight).CompareTo(a.Ready + a.InFlight);
    }

    private static int ProblemRank(ProjectQueueEntry entry) =>
        entry.Dead > 0 ? 2 : entry.OldestReadyAgeMs is > 60_000 ? 1 : 0;

    private static string EncodeOffset(int offset)
    {
        Span<byte> buf = stackalloc byte[16];
        _ = Utf8Formatter.TryFormat(offset, buf, out var len);
        return Base64Url.EncodeToString(buf[..len]);
    }

    private static int DecodeOffset(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 32)
        {
            return 0;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            return Utf8Parser.TryParse(bytes, out int offset, out var consumed) && consumed == bytes.Length && offset >= 0
                ? offset
                : 0;
        }
        catch (FormatException)
        {
            return 0;
        }
    }

    private readonly record struct FanOutResult(
        IReadOnlyList<QueueMetricsPartialResponse> Parts,
        AnalyticsCoverage Coverage,
        AnalyticsStorageFailure? Failure);
}
