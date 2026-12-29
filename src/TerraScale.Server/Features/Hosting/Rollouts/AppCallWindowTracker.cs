using System.Collections.Concurrent;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public sealed class AppCallWindowTracker(TimeProvider time)
{
    public const int MaxWindowSeconds = AppRolloutLimits.MaxWindowSeconds;
    private const int MaxTrackedSeries = 4096;
    private static readonly long StaleSeconds = MaxWindowSeconds + 300;

    private readonly ConcurrentDictionary<SeriesKey, SeriesBucket> _series = new();
    private long _lastPruneSecond;

    public void Record(AppKey key, string version, int status, string? errorCode, bool fromTenantPin = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrEmpty(version))
        {
            return;
        }

        var nowSec = time.GetUtcNow().ToUnixTimeSeconds();
        var isError = IsServerError(status, errorCode);
        var seriesKey = new SeriesKey(key.Id, version);
        var bucket = _series.GetOrAdd(seriesKey, static _ => new SeriesBucket());
        bucket.Add(nowSec, isError, fromTenantPin);

        if (_series.Count > MaxTrackedSeries)
        {
            MaybePrune(nowSec);
        }
    }

    public AppWindowSample Sample(AppKey key, string version, int windowSeconds, bool includePinned = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrEmpty(version))
        {
            return default;
        }

        var clamped = Math.Clamp(windowSeconds, 1, MaxWindowSeconds);
        if (!_series.TryGetValue(new SeriesKey(key.Id, version), out var bucket))
        {
            return default;
        }

        var nowSec = time.GetUtcNow().ToUnixTimeSeconds();
        return bucket.Sum(nowSec - clamped + 1, nowSec, includePinned);
    }

    public static bool IsServerError(int status, string? errorCode)
    {
        if (status >= 500)
        {
            return true;
        }

        if (status is >= 400 and <= 499)
        {
            return false;
        }

        return status == 0 && !string.IsNullOrEmpty(errorCode);
    }

    private void MaybePrune(long nowSec)
    {
        var previous = Interlocked.Read(ref _lastPruneSecond);
        if (nowSec - previous < 60 || Interlocked.CompareExchange(ref _lastPruneSecond, nowSec, previous) != previous)
        {
            return;
        }

        var cutoff = nowSec - StaleSeconds;
        foreach (var pair in _series)
        {
            if (pair.Value.LastSecond < cutoff)
            {
                _series.TryRemove(pair);
            }
        }
    }

    private readonly record struct SeriesKey(string AppId, string Version);

    private struct Slot
    {
        public long Second;
        public long Total;
        public long Errors;
        public long PinnedTotal;
        public long PinnedErrors;
    }

    private sealed class SeriesBucket
    {
        private readonly Lock _gate = new();
        private readonly Slot[] _slots = new Slot[MaxWindowSeconds];
        private long _lastSecond;

        public long LastSecond => Volatile.Read(ref _lastSecond);

        public void Add(long second, bool isError, bool fromTenantPin)
        {
            var index = (int)(((second % MaxWindowSeconds) + MaxWindowSeconds) % MaxWindowSeconds);
            lock (_gate)
            {
                ref var slot = ref _slots[index];
                if (slot.Second != second)
                {
                    slot = new Slot { Second = second };
                }

                if (fromTenantPin)
                {
                    slot.PinnedTotal++;
                    if (isError)
                    {
                        slot.PinnedErrors++;
                    }
                }
                else
                {
                    slot.Total++;
                    if (isError)
                    {
                        slot.Errors++;
                    }
                }

                if (second > _lastSecond)
                {
                    _lastSecond = second;
                }
            }
        }

        public AppWindowSample Sum(long fromSecond, long toSecond, bool includePinned)
        {
            long total = 0;
            long errors = 0;
            lock (_gate)
            {
                if (_lastSecond < fromSecond)
                {
                    return default;
                }

                for (var i = 0; i < _slots.Length; i++)
                {
                    ref readonly var slot = ref _slots[i];
                    if (slot.Second < fromSecond || slot.Second > toSecond)
                    {
                        continue;
                    }

                    total += slot.Total;
                    errors += slot.Errors;
                    if (includePinned)
                    {
                        total += slot.PinnedTotal;
                        errors += slot.PinnedErrors;
                    }
                }
            }

            return new AppWindowSample(total, errors);
        }
    }
}
