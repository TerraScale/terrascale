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
        var localUrl = ResolveRegionalUrl(config, config.Region, null) ?? config.PublicUrl;
        var regions = new List<RegionPeer> { new(config.Region, config.Node, localUrl, Healthy) };
        foreach (var peer in discovery.GetSyncStates())
        {
            if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
            {
                continue;
            }

            var peerUrl = ResolveRegionalUrl(config, peer.Region, peer.Url)
                ?? (config.IsLocalDev && Uri.TryCreate(peer.Url, UriKind.Absolute, out _) ? peer.Url.TrimEnd('/') : string.Empty);
            regions.Add(new RegionPeer(peer.Region, peer.Node, peerUrl, Status(peer)));
        }

        return regions;
    }

    public static string? ResolveRegionalUrl(ServerConfig config, string region, string? advertisedPeerUrl)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (IsPublicEndpointUrl(advertisedPeerUrl, out var explicitPublicUrl))
        {
            return explicitPublicUrl;
        }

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

    private static bool IsPublicEndpointUrl(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var candidate = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || PeerListParser.IsPrivateHost(uri))
        {
            return false;
        }

        normalized = candidate;
        return true;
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
