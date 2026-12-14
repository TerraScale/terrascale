using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationLatencyTracker(
    DocumentEngine engine,
    PeerDiscovery discovery,
    ServerConfig config,
    TimeProvider timeProvider) : IServerInitializer, IDisposable
{
    public const string Collection = "replication_heartbeats";

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private const int MaxSamplesPerRegion = 512;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<LagSample>> _samples = new(StringComparer.OrdinalIgnoreCase);
    private IDisposable? _listener;

    int IServerInitializer.Order => 31;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        _listener ??= engine.AddRemoteApplyListener(OnRemoteApplied);
        var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, Definition(), cancellationToken);
        return created switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionAlreadyExists => new StartupReady(),
            EngineValidationFailure v => new StartupFailed(nameof(ReplicationLatencyTracker), v.Message),
            StorageFailure s => new StartupFailed(nameof(ReplicationLatencyTracker), s.Detail),
        };
    }

    public static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition("node_id", FieldType.Text, Required: true),
            new FieldDefinition("region", FieldType.Text, Required: true),
            new FieldDefinition("beat_at", FieldType.Whole, Required: true),
        ]);

    public ReplicationLag? Lag(string region)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        long[] lags;
        long last;
        lock (_gate)
        {
            if (!_samples.TryGetValue(region, out var queue))
            {
                return null;
            }

            Trim(queue, now);
            if (queue.Count == 0)
            {
                return null;
            }

            lags = new long[queue.Count];
            var i = 0;
            last = 0;
            foreach (var sample in queue)
            {
                lags[i++] = sample.LagMs;
                last = sample.LagMs;
            }
        }

        Array.Sort(lags);
        return new ReplicationLag(Percentile(lags, 50), Percentile(lags, 95), last, lags.Length, (int)Window.TotalSeconds);
    }

    public void Dispose() => _listener?.Dispose();

    private void OnRemoteApplied(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var entry in batch.Entries)
        {
            if (!string.Equals(entry.Collection, Collection, StringComparison.Ordinal)
                || discovery.Find(entry.OriginNode) is not { } origin
                || DatabaseRegions.NormalizeRegion(origin.Region) is not { } region
                || string.Equals(region, DatabaseRegions.NormalizeRegion(config.Region), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Record(region, now, Math.Max(0, now - HybridLogicalClock.PhysicalMs(entry.Hlc)));
        }
    }

    private void Record(string region, long now, long lagMs)
    {
        lock (_gate)
        {
            if (!_samples.TryGetValue(region, out var queue))
            {
                queue = new Queue<LagSample>();
                _samples[region] = queue;
            }

            queue.Enqueue(new LagSample(now, lagMs));
            Trim(queue, now);
        }
    }

    private static void Trim(Queue<LagSample> queue, long now)
    {
        var cutoff = now - (long)Window.TotalMilliseconds;
        while (queue.Count > 0 && (queue.Count > MaxSamplesPerRegion || queue.Peek().AtMs < cutoff))
        {
            queue.Dequeue();
        }
    }

    private static double Percentile(long[] sorted, int percentile)
    {
        var rank = (percentile / 100.0) * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        return Math.Round(sorted[lower] + ((sorted[upper] - sorted[lower]) * (rank - lower)), 1);
    }

    private readonly record struct LagSample(long AtMs, long LagMs);
}
