using System.Runtime.CompilerServices;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.ViewModels;

public sealed record QueueThroughputRate(double InPerSecond, double OutPerSecond);

public sealed class QueueRateCache
{
    private const int MaxEntries = 512;
    private static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(15);
    private static readonly ConditionalWeakTable<DashboardTabScopes, QueueRateCache> Scopes = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Sample> _samples = new(StringComparer.Ordinal);

    private sealed record Sample(long Enqueued, long Acknowledged, DateTimeOffset At, QueueThroughputRate? Rate);

    public static QueueRateCache For(DashboardTabScopes scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        return Scopes.GetValue(scopes, static _ => new QueueRateCache());
    }

    public QueueThroughputRate? Record(string sessionId, string projectId, string database, string queue, long enqueued, long acknowledged, DateTimeOffset now)
    {
        var key = $"{sessionId}\0{projectId}\0{database}\0{queue}";
        lock (_gate)
        {
            if (_samples.Count >= MaxEntries)
            {
                var cutoff = now - EntryTtl;
                var expired = _samples.Where(pair => pair.Value.At < cutoff).Select(static pair => pair.Key).ToArray();
                foreach (var oldKey in expired)
                {
                    _samples.Remove(oldKey);
                }
            }

            if (_samples.TryGetValue(key, out var previous))
            {
                var elapsed = (now - previous.At).TotalSeconds;
                if (elapsed >= 0.5d && enqueued >= previous.Enqueued && acknowledged >= previous.Acknowledged)
                {
                    var rate = new QueueThroughputRate(
                        Math.Max(0d, (enqueued - previous.Enqueued) / elapsed),
                        Math.Max(0d, (acknowledged - previous.Acknowledged) / elapsed));
                    _samples[key] = new Sample(enqueued, acknowledged, now, rate);
                    return rate;
                }

                if (enqueued < previous.Enqueued || acknowledged < previous.Acknowledged)
                {
                    _samples[key] = new Sample(enqueued, acknowledged, now, null);
                    return null;
                }

                return previous.Rate;
            }

            if (_samples.Count >= MaxEntries)
            {
                var oldestKey = _samples.MinBy(static pair => pair.Value.At).Key;
                _samples.Remove(oldestKey);
            }

            _samples[key] = new Sample(enqueued, acknowledged, now, null);
            return null;
        }
    }
}
