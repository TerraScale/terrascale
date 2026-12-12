using System.Globalization;
using System.Net;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Discovery;

public static class LiveRegions
{
    public const string Healthy = "healthy";
    public const string Unreachable = "unreachable";
    public const string Pending = "pending";

    public static IReadOnlyList<RegionPeer> Snapshot(ServerConfig config, PeerDiscovery discovery)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discovery);
        var regions = new Dictionary<string, RegionPeer>(StringComparer.OrdinalIgnoreCase)
        {
            [config.Region] = new(config.Region, config.Region, ResolveRegionalUrl(config, config.Region) ?? config.PublicUrl, Healthy),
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

            regions[region] = new RegionPeer(region, region, ResolveRegionalUrl(config, region) ?? string.Empty, status);
        }

        return [.. regions.Values];
    }

    private static string? ResolveRegionalUrl(ServerConfig config, string region)
    {
        if (NormalizeRegionLabel(region) is not { } normalizedRegion)
        {
            return null;
        }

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

        var regionalHost = host.StartsWith($"{normalizedRegion}.", StringComparison.Ordinal)
            ? host
            : $"{normalizedRegion}.{host}";
        var port = publicUri.IsDefaultPort ? string.Empty : string.Create(CultureInfo.InvariantCulture, $":{publicUri.Port}");
        var path = publicUri.AbsolutePath.TrimEnd('/');
        return $"{publicUri.Scheme}://{regionalHost}{port}{path}";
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
}
