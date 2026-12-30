namespace TerraScale.Server.Features.Databases;

public readonly record struct ResolvedDatabaseRegions(IReadOnlyList<string> Regions);

public readonly record struct InvalidDatabaseRegions(string Message);

public readonly union DatabaseRegionsOutcome(ResolvedDatabaseRegions, InvalidDatabaseRegions);

public static class DatabaseRegions
{
    public const string RegionsHeader = "X-TerraScale-Regions";

    public const string RegionHopHeader = "X-TerraScale-Region-Hop";

    public const string RegionUnavailableHeader = "X-TerraScale-Region-Unavailable";

    public const string ExcludedCode = "region_excluded";

    public static string? NormalizeRegion(string? region)
    {
        if (string.IsNullOrWhiteSpace(region))
        {
            return null;
        }

        return region.Trim().ToLowerInvariant();
    }

    public static IReadOnlyList<string> KnownRegions(ServerConfig config, Replication.PeerDiscovery discovery)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discovery);
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (NormalizeRegion(config.Region) is { } local)
        {
            set.Add(local);
        }

        var peers = discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (NormalizeRegion(peers[i].Region) is { } peerRegion)
            {
                set.Add(peerRegion);
            }
        }

        return [.. set];
    }

    public static DatabaseRegionsOutcome ResolveRequested(IReadOnlyList<string>? requested, IReadOnlyList<string> knownRegions)
    {
        ArgumentNullException.ThrowIfNull(knownRegions);
        if (requested is null)
        {
            return new ResolvedDatabaseRegions(knownRegions);
        }

        if (requested.Count == 0)
        {
            return new InvalidDatabaseRegions("regions must contain at least one region ID when provided.");
        }

        var known = new HashSet<string>(knownRegions, StringComparer.Ordinal);
        var normalized = new SortedSet<string>(StringComparer.Ordinal);
        List<string>? unknown = null;
        for (var i = 0; i < requested.Count; i++)
        {
            if (NormalizeRegion(requested[i]) is not { } region)
            {
                return new InvalidDatabaseRegions("regions must contain non-empty region IDs.");
            }

            if (!known.Contains(region))
            {
                unknown ??= [];
                if (!unknown.Contains(region, StringComparer.Ordinal))
                {
                    unknown.Add(region);
                }
            }
            else
            {
                normalized.Add(region);
            }
        }

        if (unknown is { Count: > 0 })
        {
            unknown.Sort(StringComparer.Ordinal);
            return new InvalidDatabaseRegions(
                $"Unknown region(s): {string.Join(", ", unknown)}. Known regions: {string.Join(", ", knownRegions)}.");
        }

        return new ResolvedDatabaseRegions([.. normalized]);
    }

    public static bool AllowsRegion(IReadOnlyList<string>? databaseRegions, string? region)
    {
        if (databaseRegions is null || databaseRegions.Count == 0)
        {
            return true;
        }

        var normalized = region.AsSpan().Trim();
        if (normalized.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < databaseRegions.Count; i++)
        {
            if (normalized.Equals(databaseRegions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> EffectiveRegions(IReadOnlyList<string>? storedRegions, IReadOnlyList<string> knownRegions) =>
        storedRegions is { Count: > 0 } ? storedRegions : knownRegions;

    public static string FormatHeader(IReadOnlyList<string> regions) => string.Join(',', regions);
}
