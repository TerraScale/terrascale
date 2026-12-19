using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Discovery;

public static class LiveRegions
{
    public const string Healthy = "healthy";
    public const string Unreachable = "unreachable";
    public const string Pending = "pending";

    private static readonly TimeSpan ResponseCacheTtl = TimeSpan.FromSeconds(1);
    private static readonly ConditionalWeakTable<PeerDiscovery, RegionsResponseCache> ResponseCaches = new();

    public static IResult GetRegionsResult(
        ServerConfig config,
        PeerDiscovery discovery,
        ReplicationLatencyTracker latency,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(latency);
        ArgumentNullException.ThrowIfNull(timeProvider);
        return ResponseCaches.GetOrCreateValue(discovery).GetOrBuild(config, discovery, latency, timeProvider);
    }

    public static IReadOnlyList<RegionPeer> Snapshot(ServerConfig config, PeerDiscovery discovery)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discovery);
        var template = TryBuildRegionalUrlTemplate(config);
        var regions = new Dictionary<string, RegionPeer>(StringComparer.OrdinalIgnoreCase)
        {
            [config.Region] = new(config.Region, config.Region, FormatRegionalUrl(template, config.Region) ?? config.PublicUrl, Healthy),
        };
        foreach (var peer in discovery.GetSyncStates())
        {
            if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal) || NormalizeRegionLabel(peer.Region) is not { } region)
            {
                continue;
            }

            var status = Status(peer);
            if (regions.TryGetValue(region, out var current)
                && (current.Status == Healthy || (current.Status == Pending && status != Healthy)))
            {
                continue;
            }

            regions[region] = new RegionPeer(region, region, FormatRegionalUrl(template, region) ?? string.Empty, status);
        }

        return [.. regions.Values];
    }

    private static RegionalUrlTemplate? TryBuildRegionalUrlTemplate(ServerConfig config)
    {
        if (!Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var publicUri)
            || (publicUri.Scheme != Uri.UriSchemeHttp && publicUri.Scheme != Uri.UriSchemeHttps)
            || PeerListParser.IsPrivateHost(publicUri))
        {
            return null;
        }

        var host = publicUri.IdnHost.Trim('[', ']').ToLowerInvariant();
        if (host.Length == 0 || !host.Contains('.', StringComparison.Ordinal) || IPAddress.TryParse(host, out _))
        {
            return null;
        }

        if (host.StartsWith("www.", StringComparison.Ordinal) && host.AsSpan(4).Contains('.'))
        {
            host = host[4..];
        }

        if (NormalizeRegionLabel(config.Region) is { } localRegion
            && host.StartsWith($"{localRegion}.", StringComparison.Ordinal)
            && host.AsSpan(localRegion.Length + 1).Contains('.'))
        {
            host = host[(localRegion.Length + 1)..];
        }

        var port = publicUri.IsDefaultPort ? string.Empty : string.Create(CultureInfo.InvariantCulture, $":{publicUri.Port}");
        var path = publicUri.AbsolutePath.TrimEnd('/');
        return new RegionalUrlTemplate(publicUri.Scheme, host, port, path);
    }

    private static string? FormatRegionalUrl(RegionalUrlTemplate? template, string region)
    {
        if (template is not { } parsed || NormalizeRegionLabel(region) is not { } normalizedRegion)
        {
            return null;
        }

        var regionalHost = parsed.BaseHost.StartsWith($"{normalizedRegion}.", StringComparison.Ordinal)
            ? parsed.BaseHost
            : $"{normalizedRegion}.{parsed.BaseHost}";
        return $"{parsed.Scheme}://{regionalHost}{parsed.Port}{parsed.Path}";
    }

    private static string? NormalizeRegionLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.Length is < 1 or > 63 || trimmed[0] == '-' || trimmed[^1] == '-')
        {
            return null;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (!((ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || ch == '-'))
            {
                return null;
            }
        }

        return trimmed;
    }

    private static string Status(PeerSyncState peer) =>
        (peer.Reachable, peer.LastSuccessAt) switch
        {
            (false, _) => Unreachable,
            (true, null) => Pending,
            (true, not null) => Healthy,
        };

    private readonly record struct RegionalUrlTemplate(string Scheme, string BaseHost, string Port, string Path);

    private sealed class RegionsResponseCache
    {
        private readonly Lock _gate = new();
        private CachedRegionsSnapshot? _snapshot;

        public PreSerializedRegionsResult GetOrBuild(
            ServerConfig config,
            PeerDiscovery discovery,
            ReplicationLatencyTracker latency,
            TimeProvider timeProvider)
        {
            var version = discovery.Version;
            var publicUrl = config.PublicUrl;
            var now = timeProvider.GetTimestamp();
            var cached = Volatile.Read(ref _snapshot);
            if (IsFresh(cached, version, publicUrl, config.Region, latency, timeProvider, now))
            {
                return cached!.Result;
            }

            lock (_gate)
            {
                version = discovery.Version;
                publicUrl = config.PublicUrl;
                now = timeProvider.GetTimestamp();
                cached = _snapshot;
                if (IsFresh(cached, version, publicUrl, config.Region, latency, timeProvider, now))
                {
                    return cached!.Result;
                }

                var regions = Snapshot(config, discovery);
                var withLag = new RegionPeer[regions.Count];
                for (var i = 0; i < regions.Count; i++)
                {
                    withLag[i] = regions[i] with { Replication = latency.Lag(regions[i].Region) };
                }

                var bytes = JsonSerializer.SerializeToUtf8Bytes<IReadOnlyList<RegionPeer>>(withLag, ServerJson.Options);
                var built = new CachedRegionsSnapshot(version, publicUrl, config.Region, latency, now, new PreSerializedRegionsResult(bytes));
                Volatile.Write(ref _snapshot, built);
                return built.Result;
            }
        }

        private static bool IsFresh(
            CachedRegionsSnapshot? cached,
            long version,
            string publicUrl,
            string region,
            ReplicationLatencyTracker latency,
            TimeProvider timeProvider,
            long now) =>
            cached is not null
            && cached.Version == version
            && string.Equals(cached.PublicUrl, publicUrl, StringComparison.Ordinal)
            && string.Equals(cached.Region, region, StringComparison.Ordinal)
            && ReferenceEquals(cached.Latency, latency)
            && timeProvider.GetElapsedTime(cached.Stamp, now) < ResponseCacheTtl;
    }

    private sealed record CachedRegionsSnapshot(
        long Version,
        string PublicUrl,
        string Region,
        ReplicationLatencyTracker Latency,
        long Stamp,
        PreSerializedRegionsResult Result);

    private sealed class PreSerializedRegionsResult(byte[] utf8Json) : IResult
    {
        private const string JsonContentType = "application/json; charset=utf-8";

        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var response = httpContext.Response;
            ReadCacheHeaders.ApplyNoStore(response);
            response.ContentType = JsonContentType;
            response.ContentLength = utf8Json.Length;
            var flush = response.BodyWriter.WriteAsync(utf8Json, httpContext.RequestAborted);
            return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
        }

        private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) =>
            await flush.ConfigureAwait(false);
    }
}
