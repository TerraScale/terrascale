namespace TerraScale.Server.Features.Auth;

internal sealed class AuthEmailWindow(int limit, TimeSpan window)
{
    private const int MaxTrackedEmails = 50_000;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _hits = new(StringComparer.Ordinal);

    public bool TryAcquire(string email, DateTimeOffset now)
    {
        var cutoff = now - window;
        lock (_gate)
        {
            if (!_hits.TryGetValue(email, out var timestamps))
            {
                if (_hits.Count >= MaxTrackedEmails)
                {
                    RemoveExpired(cutoff);
                    if (_hits.Count >= MaxTrackedEmails)
                    {
                        return false;
                    }
                }

                timestamps = new List<DateTimeOffset>(limit);
                _hits.Add(email, timestamps);
            }

            while (timestamps.Count > 0 && timestamps[0] <= cutoff)
            {
                timestamps.RemoveAt(0);
            }

            if (timestamps.Count >= limit || (timestamps.Count > 0 && now - timestamps[^1] < Cooldown))
            {
                return false;
            }

            timestamps.Add(now);
            return true;
        }
    }

    private void RemoveExpired(DateTimeOffset cutoff)
    {
        foreach (var (email, timestamps) in _hits)
        {
            if (timestamps[^1] <= cutoff)
            {
                _hits.Remove(email);
            }
        }
    }
}
