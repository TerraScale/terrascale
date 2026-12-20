using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationLatencyTracker(
    DocumentEngine engine,
    PeerDiscovery discovery,
    ServerConfig config,
    TimeProvider timeProvider) : IServerInitializer
{
    public const string Collection = "replication_heartbeats";

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private const int MaxDelaySamplesPerRegion = 4096;

    private const int MaxTransportSamplesPerRegion = 512;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LatencyWindow> _delays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LatencyWindow> _roundTrips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LatencyWindow> _clockOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string DatabaseKey, string Node), long> _pendingSince = [];
    private Func<string, string, bool> _stillPending = static (_, _) => true;

    int IServerInitializer.Order => 31;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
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

    public void UsePendingCheck(Func<string, string, bool> stillPending)
    {
        ArgumentNullException.ThrowIfNull(stillPending);
        lock (_gate)
        {
            _stillPending = stillPending;
        }
    }

    public ReplicationLag? Lag(string region)
    {
        if (DatabaseRegions.NormalizeRegion(region) is not { } normalized || IsLocal(normalized))
        {
            return null;
        }

        LatencyWindow? delays, roundTrips, offsets;
        lock (_gate)
        {
            _delays.TryGetValue(normalized, out delays);
            _roundTrips.TryGetValue(normalized, out roundTrips);
            _clockOffsets.TryGetValue(normalized, out offsets);
        }

        var delay = delays?.Snapshot();
        var transport = Transport(roundTrips?.Snapshot(), offsets?.Snapshot());
        var behind = BehindMs(normalized);
        if (delay is null && transport is null && behind is null)
        {
            return null;
        }

        var measured = delay ?? new LatencySnapshot(0, 0, 0, 0, 0);
        return new ReplicationLag(measured.P50Ms, measured.P95Ms, measured.LastMs, measured.Samples, measured.WindowSeconds)
        {
            BehindMs = behind,
            Transport = transport,
        };
    }

    public ReplicationLagSummary Summary()
    {
        var regions = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var peer in discovery.GetPeers())
        {
            if (DatabaseRegions.NormalizeRegion(peer.Region) is { } region && !IsLocal(region))
            {
                regions.Add(region);
            }
        }

        var lags = new List<RegionReplicationLag>(regions.Count);
        double? behind = null;
        double? delayP95 = null;
        foreach (var region in regions)
        {
            if (Lag(region) is not { } lag)
            {
                continue;
            }

            lags.Add(new RegionReplicationLag(region, lag));
            if (lag.BehindMs is { } regionBehind)
            {
                behind = Math.Max(behind ?? 0, regionBehind);
            }

            if (lag.Samples > 0)
            {
                delayP95 = Math.Max(delayP95 ?? double.MinValue, lag.P95Ms);
            }
        }

        return new ReplicationLagSummary(behind, delayP95, lags);
    }

    public void RecordPushed(IReadOnlyList<OpLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Dictionary<string, long>? oldest = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            oldest ??= new Dictionary<string, long>(StringComparer.Ordinal);
            if (!oldest.TryGetValue(entry.OriginNode, out var hlc) || entry.Hlc < hlc)
            {
                oldest[entry.OriginNode] = entry.Hlc;
            }
        }

        if (oldest is null)
        {
            return;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var (origin, hlc) in oldest)
        {
            var committed = HybridLogicalClock.PhysicalMs(hlc);
            if (committed > 0 && RemoteRegion(origin) is { } region)
            {
                WindowFor(_delays, region, MaxDelaySamplesPerRegion).Record(now - committed);
            }
        }
    }

    public void RecordPeerStatus(string peerNode, long? peerClockMs, long answeredAtMs, double roundTripMs)
    {
        if (RemoteRegion(peerNode) is not { } region || !double.IsFinite(roundTripMs) || roundTripMs < 0)
        {
            return;
        }

        WindowFor(_roundTrips, region, MaxTransportSamplesPerRegion).Record(roundTripMs);
        if (peerClockMs is { } peerClock && answeredAtMs > 0)
        {
            WindowFor(_clockOffsets, region, MaxTransportSamplesPerRegion).Record(peerClock - (answeredAtMs - (roundTripMs / 2)));
        }
    }

    public void NotePending(string databaseKey, string node, bool restart)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (restart || !_pendingSince.ContainsKey((databaseKey, node)))
            {
                _pendingSince[(databaseKey, node)] = now;
            }
        }
    }

    public void NoteCaughtUp(string databaseKey, string node)
    {
        lock (_gate)
        {
            _pendingSince.Remove((databaseKey, node));
        }
    }

    private double? BehindMs(string region)
    {
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var reachable = false;
        foreach (var peer in discovery.GetPeers())
        {
            if (string.Equals(DatabaseRegions.NormalizeRegion(peer.Region), region, StringComparison.OrdinalIgnoreCase))
            {
                nodes.Add(peer.Node);
                reachable |= discovery.IsReachable(peer.Node);
            }
        }

        if (!reachable)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var oldest = now;
        lock (_gate)
        {
            List<(string, string)>? resolved = null;
            foreach (var ((databaseKey, node), since) in _pendingSince)
            {
                if (discovery.Find(node) is null || !_stillPending(databaseKey, node))
                {
                    (resolved ??= []).Add((databaseKey, node));
                }
                else if (nodes.Contains(node) && since < oldest)
                {
                    oldest = since;
                }
            }

            foreach (var key in resolved ?? [])
            {
                _pendingSince.Remove(key);
            }
        }

        return now - oldest;
    }

    private static ReplicationTransport? Transport(LatencySnapshot? roundTrips, LatencySnapshot? offsets) =>
        roundTrips is { } rtt
            ? new ReplicationTransport(rtt.P50Ms, rtt.P95Ms, rtt.Samples, rtt.WindowSeconds)
            {
                ClockOffsetMs = offsets?.P50Ms,
            }
            : null;

    private LatencyWindow WindowFor(Dictionary<string, LatencyWindow> windows, string region, int capacity)
    {
        lock (_gate)
        {
            if (!windows.TryGetValue(region, out var window))
            {
                window = new LatencyWindow(Window, capacity, timeProvider);
                windows[region] = window;
            }

            return window;
        }
    }

    private bool IsLocal(string region) =>
        string.Equals(region, DatabaseRegions.NormalizeRegion(config.Region), StringComparison.OrdinalIgnoreCase);

    private string? RemoteRegion(string node) =>
        discovery.Find(node) is { } origin
        && DatabaseRegions.NormalizeRegion(origin.Region) is { } region
        && !IsLocal(region)
            ? region
            : null;
}

public sealed record RegionReplicationLag(string Region, ReplicationLag Lag);

public sealed record ReplicationLagSummary(double? BehindMs, double? DelayP95Ms, IReadOnlyList<RegionReplicationLag> Regions);
