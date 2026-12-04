using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public static class PeerListParser
{
    private static readonly char[] EntrySeparators = [',', '\n', '\r', ';'];

    public static IReadOnlyList<PeerDescriptor> ParsePeers(string raw) =>
        TryParsePeers(raw, out var peers) ? peers : [];

    public static bool TryParsePeers(string raw, out IReadOnlyList<PeerDescriptor> peers)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            peers = [];
            return true;
        }

        if (trimmed[0] is '[' or '{')
        {
            return TryParseJson(trimmed, out peers);
        }

        peers = ParseNodeUrlPairs(trimmed);
        return true;
    }

    public static IReadOnlyList<PeerDescriptor> ParseNodeUrlPairs(string raw)
    {
        var peers = new List<PeerDescriptor>();
        var entries = raw.Split(EntrySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].StartsWith('#'))
            {
                continue;
            }

            var parts = entries[i].Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && Normalize(parts[0], null, parts[1]) is { } peer)
            {
                peers.Add(peer);
            }
        }

        return peers;
    }

    public static bool TryNormalizeUrl(string? raw, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var candidate = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || candidate.Contains('?', StringComparison.Ordinal)
            || candidate.Contains('#', StringComparison.Ordinal)
            || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        url = candidate;
        return true;
    }

    public static string DeriveRegion(string node)
    {
        var dash = node.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 ? node[..dash] : node;
    }

    private static bool TryParseJson(string json, out IReadOnlyList<PeerDescriptor> peers)
    {
        try
        {
            IReadOnlyList<PeerDescriptor>? raw = json[0] == '['
                ? JsonSerializer.Deserialize<List<PeerDescriptor>>(json, ServerJson.Options)
                : JsonSerializer.Deserialize<PeersFileDocument>(json, ServerJson.Options)?.Peers;
            var normalized = new List<PeerDescriptor>(raw?.Count ?? 0);
            foreach (var candidate in raw ?? [])
            {
                if (candidate is not null && Normalize(candidate.Node, candidate.Region, candidate.Url) is { } peer)
                {
                    normalized.Add(peer);
                }
            }

            peers = normalized;
            return true;
        }
        catch (JsonException)
        {
            peers = [];
            return false;
        }
    }

    private static PeerDescriptor? Normalize(string? node, string? region, string? url)
    {
        if (string.IsNullOrWhiteSpace(node) || !TryNormalizeUrl(url, out var normalizedUrl))
        {
            return null;
        }

        var trimmedNode = node.Trim();
        var resolvedRegion = string.IsNullOrWhiteSpace(region) ? DeriveRegion(trimmedNode) : region.Trim();
        return new PeerDescriptor(trimmedNode, resolvedRegion, normalizedUrl);
    }
}
