using TerraScale.Server.Features.Analytics;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueMetricsCluster
{
    private const int MaxSeriesPoints = 512;

    private static readonly QueuePercentiles EmptyPercentiles = new(null, null, null, 0);

    private static List<QueueMetricsSeriesPoint> BuildSeries(
        AnalyticsWindow window,
        SortedDictionary<long, QueueBucketValues> seriesCounts,
        Dictionary<long, Dictionary<(string Database, string Queue), QueueBucketValues>> seriesGauges)
    {
        var step = Math.Max(1L, window.StepSeconds);
        var expected = Math.Max(0L, (window.EndEpoch - window.StartEpoch) / step);
        var count = (int)Math.Min(expected, MaxSeriesPoints);
        var series = new List<QueueMetricsSeriesPoint>(count);
        for (var i = 0; i < count; i++)
        {
            var bucket = window.StartEpoch + (i * step);
            if (!seriesCounts.TryGetValue(bucket, out var point))
            {
                series.Add(EmptyPoint(bucket));
                continue;
            }

            var hasGauge = false;
            long ready = 0;
            long delayed = 0;
            long inFlight = 0;
            long dead = 0;
            long? oldestAge = null;
            long? lastRecvMs = null;
            if (seriesGauges.TryGetValue(bucket, out var queueMap) && queueMap.Count > 0)
            {
                hasGauge = true;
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
                hasGauge ? ready : null,
                hasGauge ? delayed : null,
                hasGauge ? inFlight : null,
                hasGauge ? dead : null,
                oldestAge,
                lastRecvMs is >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(lastRecvMs.Value) : null,
                QueueHistogram.Compute(point.WaitHist, point.WaitMaxMs),
                QueueHistogram.Compute(point.ProcessHist, point.ProcessMaxMs))
            {
                HasGauge = hasGauge,
            });
        }

        return series;
    }

    private static List<QueueMetricsSeriesPoint> BuildQueueSeries(
        AnalyticsWindow window,
        SortedDictionary<long, QueueBucketValues> seriesCounts)
    {
        var step = Math.Max(1L, window.StepSeconds);
        var expected = Math.Max(0L, (window.EndEpoch - window.StartEpoch) / step);
        var count = (int)Math.Min(expected, MaxSeriesPoints);
        var series = new List<QueueMetricsSeriesPoint>(count);
        for (var i = 0; i < count; i++)
        {
            var bucket = window.StartEpoch + (i * step);
            if (!seriesCounts.TryGetValue(bucket, out var point))
            {
                series.Add(EmptyPoint(bucket));
                continue;
            }

            var hasGauge = point.HasGauge;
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
                hasGauge ? point.Ready : null,
                hasGauge ? point.Delayed : null,
                hasGauge ? point.InFlight : null,
                hasGauge ? point.Dead : null,
                hasGauge ? point.OldestReadyAgeMs : null,
                point.LastReceivedAtMs is >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(point.LastReceivedAtMs.Value) : null,
                QueueHistogram.Compute(point.WaitHist, point.WaitMaxMs),
                QueueHistogram.Compute(point.ProcessHist, point.ProcessMaxMs))
            {
                HasGauge = hasGauge,
            });
        }

        return series;
    }

    private static QueueMetricsSeriesPoint EmptyPoint(long bucket) => new(
        DateTimeOffset.FromUnixTimeSeconds(bucket),
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        null,
        null,
        null,
        null,
        null,
        null,
        EmptyPercentiles,
        EmptyPercentiles)
    {
        HasGauge = false,
    };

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
}
