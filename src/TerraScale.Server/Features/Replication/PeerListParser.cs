using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

public static class PeerListParser
{
    public const string AllowInsecurePeersVariable = "TS_ALLOW_INSECURE_PEERS";

    private static readonly char[] EntrySeparators = [',', '\n', '\r', ';'];

    private static readonly string[] PrivateHostSuffixes = [".internal", ".local", ".localhost", ".lan", ".svc", ".home.arpa"];

    public static bool AllowInsecurePeers =>
        Environment.GetEnvironmentVariable(AllowInsecurePeersVariable)?.Trim().ToUpperInvariant() is "1" or "TRUE" or "YES" or "ON";

    public static IReadOnlyList<PeerDescriptor> ParsePeers(string raw) =>
        TryParsePeers(raw, out var peers) ? peers : [];

    public static bool TryParsePeers(string raw, out IReadOnlyList<PeerDescriptor> peers) =>
        TryParsePeers(raw, AllowInsecurePeers, out peers, out _);

    public static bool TryParsePeers(
        string raw,
        bool allowInsecure,
        out IReadOnlyList<PeerDescriptor> peers,
        out IReadOnlyList<string> rejected) =>
        TryParsePeers(raw, allowInsecure, out peers, out rejected, excludeNode: null);

    public static bool TryParsePeers(
        string raw,
        bool allowInsecure,
        out IReadOnlyList<PeerDescriptor> peers,
        out IReadOnlyList<string> rejected,
        string? excludeNode)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var trimmed = raw.Trim();
        var rejections = new List<string>();
        rejected = rejections;
        if (trimmed.Length == 0)
        {
            peers = [];
            return true;
        }

        if (trimmed[0] is '[' or '{')
        {
            return TryParseJson(trimmed, allowInsecure, rejections, excludeNode, out peers);
        }

        peers = ParseNodeUrlPairs(trimmed, allowInsecure, rejections, excludeNode);
        return true;
    }

    public static bool TryNormalizeUrl(string? raw, bool allowInsecure, out string url)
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

        if (uri.Scheme == Uri.UriSchemeHttp && !allowInsecure && !IsPrivateHost(uri))
        {
            return false;
        }

        url = candidate;
        return true;
    }

    public static bool IsPrivateHost(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = uri.IdnHost.Trim('[', ']');
        if (IPAddress.TryParse(host, out var address))
        {
            return IsPrivateAddress(address);
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || !host.Contains('.', StringComparison.Ordinal))
        {
            return true;
        }

        for (var i = 0; i < PrivateHostSuffixes.Length; i++)
        {
            if (host.EndsWith(PrivateHostSuffixes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsPrivateAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC || address.IsIPv6LinkLocal;
        }

        return false;
    }

    public static string DeriveRegion(string node)
    {
        var dash = node.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 ? node[..dash] : node;
    }

    private static List<PeerDescriptor> ParseNodeUrlPairs(string raw, bool allowInsecure, List<string> rejected, string? excludeNode)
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
            if (parts.Length == 2 && Normalize(parts[0], null, parts[1], allowInsecure, rejected, excludeNode) is { } peer)
            {
                peers.Add(peer);
            }
        }

        return peers;
    }

    private static bool TryParseJson(string json, bool allowInsecure, List<string> rejected, string? excludeNode, out IReadOnlyList<PeerDescriptor> peers)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var array = root.ValueKind == JsonValueKind.Array
                ? root
                : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("peers", out var nested) && nested.ValueKind == JsonValueKind.Array
                    ? nested
                    : default;
            if (array.ValueKind != JsonValueKind.Array)
            {
                peers = [];
                return root.ValueKind == JsonValueKind.Object;
            }

            var normalized = new List<PeerDescriptor>(array.GetArrayLength());
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && FromJson(item, allowInsecure, rejected, excludeNode) is { } peer)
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

    private static PeerDescriptor? FromJson(JsonElement item, bool allowInsecure, List<string> rejected, string? excludeNode)
    {
        var node = ReadString(item, "node") ?? ReadString(item, "nodeId") ?? ReadString(item, "node_id");
        var region = ReadString(item, "region");
        var url = ReadString(item, "url");
        if (url is null
            && ReadString(item, "host") is { Length: > 0 } host
            && ReadPort(item, "internalHttpPort") is { } port)
        {
            var hostPart = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]" : host;
            url = string.Create(CultureInfo.InvariantCulture, $"http://{hostPart}:{port}");
        }

        return Normalize(node, region, url, allowInsecure, rejected, excludeNode);
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static int? ReadPort(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        var parsed = -1;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            parsed = number;
        }
        else if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text))
        {
            parsed = text;
        }

        return parsed is > 0 and <= 65535 ? parsed : null;
    }

    private static PeerDescriptor? Normalize(string? node, string? region, string? url, bool allowInsecure, List<string> rejected, string? excludeNode)
    {
        if (string.IsNullOrWhiteSpace(node))
        {
            return null;
        }

        var trimmedNode = node.Trim();
        if (excludeNode is not null && string.Equals(trimmedNode, excludeNode, StringComparison.Ordinal))
        {
            return null;
        }

        if (!TryNormalizeUrl(url, allowInsecure, out var normalizedUrl))
        {
            if (TryNormalizeUrl(url, allowInsecure: true, out _))
            {
                rejected.Add($"{trimmedNode}: plain-HTTP peer URL '{url}' targets a public host; use HTTPS or set {AllowInsecurePeersVariable}=true");
            }
            else
            {
                rejected.Add($"{trimmedNode}: invalid peer URL '{url}'");
            }

            return null;
        }

        var resolvedRegion = string.IsNullOrWhiteSpace(region) ? DeriveRegion(trimmedNode) : region.Trim();
        return new PeerDescriptor(trimmedNode, resolvedRegion, normalizedUrl);
    }
}
