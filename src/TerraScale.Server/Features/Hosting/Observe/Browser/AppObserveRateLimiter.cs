using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Browser;

internal sealed class AppObserveRateLimiter(TimeProvider timeProvider)
{
    public const int LimitPerAppAndIpPerMinute = 120;
    public const int LimitPerIpPerMinute = 600;
    public const int MaxBuckets = 50_000;
    private const long WindowSeconds = 60;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, WindowCounter> _buckets = new(StringComparer.Ordinal);
    private readonly Dictionary<AppKey, int> _apps = [];
    private readonly Dictionary<string, int> _projects = new(StringComparer.Ordinal);
    private long _lastPruneWindow;

    public bool TryAcquire(AppKey key, string clientIp, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var window = now / WindowSeconds;
        var appBucketKey = $"a:{key.ProjectId}:{key.Name}:{clientIp}";
        var ipBucketKey = $"i:{clientIp}";

        lock (_lock)
        {
            if (window != _lastPruneWindow)
            {
                _buckets.Clear();
                _apps.Clear();
                _projects.Clear();
                _lastPruneWindow = window;
            }

            var newAppBucket = !_buckets.ContainsKey(appBucketKey);
            var needed = (newAppBucket ? 1 : 0) + (_buckets.ContainsKey(ipBucketKey) ? 0 : 1);
            if (_buckets.Count + needed > MaxBuckets
                || (newAppBucket && (_apps.GetValueOrDefault(key) >= MaxBuckets / 16
                    || _projects.GetValueOrDefault(key.ProjectId) >= MaxBuckets / 8)))
            {
                retryAfterSeconds = (int)(WindowSeconds - now % WindowSeconds);
                return false;
            }

            if (!CheckBucket(ipBucketKey, window, LimitPerIpPerMinute, now, out retryAfterSeconds))
            {
                return false;
            }

            if (!CheckBucket(appBucketKey, window, LimitPerAppAndIpPerMinute, now, out retryAfterSeconds))
            {
                return false;
            }

            if (newAppBucket)
            {
                _apps[key] = _apps.GetValueOrDefault(key) + 1;
                _projects[key.ProjectId] = _projects.GetValueOrDefault(key.ProjectId) + 1;
            }

            IncrementBucket(ipBucketKey, window);
            IncrementBucket(appBucketKey, window);
            return true;
        }
    }

    private bool CheckBucket(string bucketKey, long window, int limit, long now, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (_buckets.TryGetValue(bucketKey, out var entry) && entry.Window == window && entry.Count >= limit)
        {
            retryAfterSeconds = Math.Max(1, (int)(((window + 1) * WindowSeconds) - now));
            return false;
        }

        return true;
    }

    private void IncrementBucket(string bucketKey, long window)
    {
        if (_buckets.TryGetValue(bucketKey, out var entry) && entry.Window == window)
        {
            entry.Count++;
            _buckets[bucketKey] = entry;
            return;
        }

        _buckets[bucketKey] = new WindowCounter(window, 1);
    }

    private struct WindowCounter(long window, int count)
    {
        public long Window = window;
        public int Count = count;
    }
}
