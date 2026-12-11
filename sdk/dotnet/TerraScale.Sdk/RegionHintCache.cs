using System.Net;

namespace TerraScale.Sdk;

internal sealed class RegionHintCache
{
    public static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(5);

    public const int MaxEntries = 1024;

    private readonly Uri _baseAddress;
    private readonly Dictionary<string, Uri> _regionUrls;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RegionHintEntry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private volatile bool _hasEntries;

    private readonly record struct RegionHintEntry(Uri Origin, long ExpiresAt, LinkedListNode<string> Node);

    public bool HasEntries => _hasEntries;

    public RegionHintCache(Uri baseAddress, IReadOnlyDictionary<string, Uri>? regionUrls)
    {
        _baseAddress = baseAddress;
        _regionUrls = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
        if (regionUrls is not null)
        {
            foreach (var (key, value) in regionUrls)
            {
                if (NormalizeRegionLabel(key) is { } region && value is { IsAbsoluteUri: true } && value.Scheme is "http" or "https")
                {
                    _regionUrls[region] = EnsureTrailingSlash(value);
                }
            }
        }
    }

    public Uri? TryGet(string dbKey, TimeProvider timeProvider)
    {
        if (!_hasEntries)
        {
            return null;
        }
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (!_entries.TryGetValue(dbKey, out var entry))
            {
                return null;
            }

            if (entry.ExpiresAt > now)
            {
                return entry.Origin;
            }

            _entries.Remove(dbKey);
            _order.Remove(entry.Node);
            _hasEntries = _entries.Count > 0;
            return null;
        }
    }

    public void Observe(string dbKey, string? rawHeader, TimeProvider timeProvider)
    {
        if (ParseFirstRegion(rawHeader) is not { } region)
        {
            return;
        }

        if (ResolveRegionalOrigin(_baseAddress, region, _regionUrls) is not { } origin || origin == _baseAddress)
        {
            return;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAt = now + (long)EntryTtl.TotalMilliseconds;
        lock (_gate)
        {
            if (_entries.TryGetValue(dbKey, out var existing))
            {
                _order.Remove(existing.Node);
                var moved = _order.AddLast(dbKey);
                _entries[dbKey] = new RegionHintEntry(origin, expiresAt, moved);
                _hasEntries = true;
                return;
            }

            if (_entries.Count >= MaxEntries)
            {
                PruneExpiredLocked(now);
                while (_entries.Count >= MaxEntries && _order.First is { } oldest)
                {
                    _order.RemoveFirst();
                    _entries.Remove(oldest.Value);
                }
            }

            var node = _order.AddLast(dbKey);
            _entries[dbKey] = new RegionHintEntry(origin, expiresAt, node);
            _hasEntries = true;
        }
    }

    public void Evict(string dbKey, Uri origin)
    {
        if (!_hasEntries)
        {
            return;
        }
        lock (_gate)
        {
            if (_entries.TryGetValue(dbKey, out var existing) && existing.Origin == origin)
            {
                _entries.Remove(dbKey);
                _order.Remove(existing.Node);
                _hasEntries = _entries.Count > 0;
            }
        }
    }

    public static string? DatabaseRouteKey(string path)
    {
        var route = path.AsSpan();
        var queryIndex = route.IndexOf('?');
        if (queryIndex >= 0)
        {
            route = route[..queryIndex];
        }

        route = route.TrimStart('/');
        var offset = 0;
        if (!TryNextSegment(route, ref offset, out var seg0))
        {
            return null;
        }

        if (seg0.SequenceEqual("databases"))
        {
            return TryNextSegment(route, ref offset, out var db)
                ? $"/{Unescape(db)}"
                : null;
        }

        if (seg0.SequenceEqual("projects")
            && TryNextSegment(route, ref offset, out var project)
            && TryNextSegment(route, ref offset, out var databases)
            && databases.SequenceEqual("databases")
            && TryNextSegment(route, ref offset, out var dbName))
        {
            return $"{Unescape(project)}/{Unescape(dbName)}";
        }

        return null;
    }

    public static string? ParseFirstRegion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        foreach (var part in raw.Split(','))
        {
            if (NormalizeRegionLabel(part) is { } region)
            {
                return region;
            }
        }

        return null;
    }

    public static Uri? ResolveRegionalOrigin(Uri baseAddress, string region, IReadOnlyDictionary<string, Uri>? regionUrls)
    {
        if (NormalizeRegionLabel(region) is not { } normalized)
        {
            return null;
        }

        if (regionUrls is not null && regionUrls.TryGetValue(normalized, out var explicitUri))
        {
            return explicitUri;
        }

        if (baseAddress.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var host = baseAddress.Host.ToLowerInvariant();
        if (host.Length == 0
            || string.Equals(host, "localhost", StringComparison.Ordinal)
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || !host.Contains('.', StringComparison.Ordinal)
            || IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return null;
        }

        if (host.StartsWith("www.", StringComparison.Ordinal) && host.AsSpan(4).Contains('.'))
        {
            host = host[4..];
        }

        if (host.StartsWith($"{normalized}.", StringComparison.Ordinal))
        {
            return null;
        }

        var builder = new UriBuilder(baseAddress)
        {
            Host = $"{normalized}.{host}",
            Port = baseAddress.IsDefaultPort ? -1 : baseAddress.Port,
        };
        return EnsureTrailingSlash(builder.Uri);
    }

    private void PruneExpiredLocked(long now)
    {
        var current = _order.First;
        while (current is not null)
        {
            var next = current.Next;
            if (_entries.TryGetValue(current.Value, out var entry) && entry.ExpiresAt <= now)
            {
                _entries.Remove(current.Value);
                _order.Remove(current);
            }

            current = next;
        }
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

    private static Uri EnsureTrailingSlash(Uri uri)
    {
        var text = uri.GetLeftPart(UriPartial.Path);
        return new Uri(text.EndsWith('/') ? text : $"{text}/", UriKind.Absolute);
    }

    private static string Unescape(ReadOnlySpan<char> span)
    {
        var raw = span.ToString();
        return span.Contains('%') ? Uri.UnescapeDataString(raw) : raw;
    }

    private static bool TryNextSegment(ReadOnlySpan<char> route, ref int offset, out ReadOnlySpan<char> segment)
    {
        if (offset >= route.Length)
        {
            segment = default;
            return false;
        }

        var remaining = route[offset..];
        var slash = remaining.IndexOf('/');
        if (slash < 0)
        {
            segment = remaining;
            offset = route.Length;
            return !segment.IsEmpty;
        }

        segment = remaining[..slash];
        offset += slash + 1;
        return !segment.IsEmpty;
    }
}
