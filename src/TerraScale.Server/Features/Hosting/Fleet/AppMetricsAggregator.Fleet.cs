using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsAggregator
{
    public IReadOnlyList<AppMetricDelta> SnapshotAllLiveDeltas(long fromEpoch, long toEpoch)
    {
        List<Bucket> snapshotBuckets;
        lock (_pendingGate)
        {
            if (_pending.Count == 0)
            {
                return [];
            }

            snapshotBuckets = [];
            foreach (var byApp in _pending.Values)
            {
                foreach (var list in byApp.Values)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        snapshotBuckets.Add(list[i]);
                    }
                }
            }
        }

        var deltas = new List<AppMetricDelta>(snapshotBuckets.Count);
        for (var i = 0; i < snapshotBuckets.Count; i++)
        {
            var bucket = snapshotBuckets[i];
            if (bucket.Key.MinuteEpoch < fromEpoch || bucket.Key.MinuteEpoch >= toEpoch)
            {
                continue;
            }

            if (bucket.SnapshotTotals() is { } totals)
            {
                deltas.Add(new AppMetricDelta(bucket.Key, totals));
            }
        }

        return deltas;
    }

    public IReadOnlyList<AppMetricDelta> SnapshotProjectLiveDeltas(string projectId, long fromEpoch, long toEpoch)
    {
        List<Bucket> snapshotBuckets;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(projectId, out var byApp) || byApp.Count == 0)
            {
                return [];
            }

            snapshotBuckets = [];
            foreach (var list in byApp.Values)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    snapshotBuckets.Add(list[i]);
                }
            }
        }

        var deltas = new List<AppMetricDelta>(snapshotBuckets.Count);
        for (var i = 0; i < snapshotBuckets.Count; i++)
        {
            var bucket = snapshotBuckets[i];
            if (bucket.Key.MinuteEpoch < fromEpoch || bucket.Key.MinuteEpoch >= toEpoch)
            {
                continue;
            }

            if (bucket.SnapshotTotals() is { } totals)
            {
                deltas.Add(new AppMetricDelta(bucket.Key, totals));
            }
        }

        return deltas;
    }

    public (long TotalStreams, long TotalSockets, Dictionary<string, (long Streams, long Sockets)> ByAppId) GetAllActiveGauges()
    {
        long totalStreams = 0;
        long totalSockets = 0;
        var byApp = new Dictionary<string, (long Streams, long Sockets)>(StringComparer.Ordinal);
        foreach (var (releaseKey, entry) in _gauges)
        {
            var streams = Volatile.Read(ref entry.Streams);
            var sockets = Volatile.Read(ref entry.Sockets);
            if (streams <= 0 && sockets <= 0)
            {
                continue;
            }

            totalStreams += streams;
            totalSockets += sockets;
            var appId = new AppKey(releaseKey.ProjectId, releaseKey.App).Id;
            var current = byApp.GetValueOrDefault(appId);
            byApp[appId] = (current.Streams + streams, current.Sockets + sockets);
        }

        return (totalStreams, totalSockets, byApp);
    }

    public (long TotalStreams, long TotalSockets, Dictionary<string, (long Streams, long Sockets)> ByAppName) GetProjectActiveGauges(string projectId)
    {
        long totalStreams = 0;
        long totalSockets = 0;
        var byApp = new Dictionary<string, (long Streams, long Sockets)>(StringComparer.Ordinal);
        foreach (var (releaseKey, entry) in _gauges)
        {
            if (!string.Equals(releaseKey.ProjectId, projectId, StringComparison.Ordinal))
            {
                continue;
            }

            var streams = Volatile.Read(ref entry.Streams);
            var sockets = Volatile.Read(ref entry.Sockets);
            if (streams <= 0 && sockets <= 0)
            {
                continue;
            }

            totalStreams += streams;
            totalSockets += sockets;
            var current = byApp.GetValueOrDefault(releaseKey.App);
            byApp[releaseKey.App] = (current.Streams + streams, current.Sockets + sockets);
        }

        return (totalStreams, totalSockets, byApp);
    }
}
