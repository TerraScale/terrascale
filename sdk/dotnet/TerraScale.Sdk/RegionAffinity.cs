using System.Globalization;

namespace TerraScale.Sdk;

public static class EdgeHeaders
{
    public const string Affinity = "X-TerraScale-Affinity";

    public const string Region = "X-TerraScale-Region";

    public const string Regions = "X-TerraScale-Regions";

    public const string Failover = "X-TerraScale-Failover";

    public const string ReadToken = "X-TerraScale-Read-Token";
}

internal sealed class AffinityEntry(string value, long expiresAt)
{
    public string Value { get; } = value;

    public long ExpiresAt { get; } = expiresAt;

    public static AffinityEntry? Parse(string? raw)
    {
        if (raw is null)
        {
            return null;
        }
        var text = raw.AsSpan();
        var dot = text.LastIndexOf('.');
        if (dot <= 0 || dot == text.Length - 1)
        {
            return null;
        }
        var expiry = text[(dot + 1)..];
        if (expiry.ContainsAnyExceptInRange('0', '9')
            || !long.TryParse(expiry, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt)
            || text.ContainsAny('\r', '\n'))
        {
            return null;
        }
        return new AffinityEntry(raw, expiresAt);
    }
}

internal sealed class AffinityTracker(AffinityEntry? initial)
{
    private AffinityEntry? _latest = initial;

    public AffinityEntry? Snapshot => Volatile.Read(ref _latest);

    public string? Current(TimeProvider timeProvider)
    {
        var entry = Volatile.Read(ref _latest);
        if (entry is null)
        {
            return null;
        }
        if (entry.ExpiresAt > timeProvider.GetUtcNow().ToUnixTimeSeconds())
        {
            return entry.Value;
        }
        Interlocked.CompareExchange(ref _latest, null, entry);
        return null;
    }

    public void Observe(string? raw)
    {
        if (AffinityEntry.Parse(raw) is not { } candidate)
        {
            return;
        }
        var current = Volatile.Read(ref _latest);
        while (current is null || candidate.ExpiresAt >= current.ExpiresAt)
        {
            var seen = Interlocked.CompareExchange(ref _latest, candidate, current);
            if (ReferenceEquals(seen, current))
            {
                return;
            }
            current = seen;
        }
    }
}
