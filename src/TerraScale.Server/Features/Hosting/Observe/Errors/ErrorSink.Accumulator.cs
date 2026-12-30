using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class ErrorSink
{
    private sealed class IssueAccumulator(AppKey key, string fingerprint)
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _releases = new(StringComparer.Ordinal);
        private readonly Dictionary<long, long> _minuteCounts = [];
        private readonly Dictionary<long, long> _hourCounts = [];
        private ErrorDistinctSketch _users = new();
        private ErrorDistinctSketch _tenants = new();

        private long _lifetimeCount;
        private long _pendingCount;
        private long _pendingDropped;
        private long _firstSeenMs;
        private long _lastSeenMs;
        private long _lastActivityEpoch;
        private string _firstRelease = string.Empty;
        private string _lastRelease = string.Empty;
        private string _type = string.Empty;
        private string _title = string.Empty;
        private string _culprit = string.Empty;
        private string _level = "error";
        private string _source = "auto";
        private long _hotMinuteEpoch = -1;
        private long _hotMinuteCount;
        private long _sampleWindow = -1;
        private int _samplesInWindow;
        private int _evicted;

        public AppKey Owner => key;

        public bool IsEvicted => Volatile.Read(ref _evicted) != 0;

        public void MarkEvicted() => Volatile.Write(ref _evicted, 1);

        public long Record(
            long nowMs,
            long nowSec,
            string release,
            string type,
            string title,
            string culprit,
            string level,
            string source,
            ulong? userHash64,
            ulong? tenantHash64)
        {
            var lifetime = Interlocked.Increment(ref _lifetimeCount);
            var minEpoch = ErrorTrendWindow.Floor(nowSec, ErrorTrendWindow.MinuteStep);

            if (Volatile.Read(ref _hotMinuteEpoch) == minEpoch
                && string.Equals(Volatile.Read(ref _lastRelease), release, StringComparison.Ordinal)
                && _firstSeenMs != 0
                && userHash64 is null
                && tenantHash64 is null)
            {
                Interlocked.Increment(ref _pendingCount);
                Interlocked.Increment(ref _hotMinuteCount);
                Volatile.Write(ref _lastSeenMs, nowMs);
                Volatile.Write(ref _lastActivityEpoch, nowSec);
                return lifetime;
            }

            lock (_gate)
            {
                Interlocked.Increment(ref _pendingCount);
                if (_firstSeenMs == 0 || nowMs < _firstSeenMs)
                {
                    _firstSeenMs = nowMs;
                    if (_firstRelease.Length == 0)
                    {
                        _firstRelease = release;
                    }
                }

                if (nowMs >= _lastSeenMs)
                {
                    _lastSeenMs = nowMs;
                    _lastRelease = release;
                    _type = type;
                    _title = title;
                    _culprit = culprit;
                    _level = level;
                    _source = source;
                }

                _lastActivityEpoch = nowSec;
                if (_releases.Count < MaxTrackedReleasesPerIssue)
                {
                    _releases.Add(release);
                }

                if (_hotMinuteEpoch != minEpoch)
                {
                    FlushHotMinuteLocked();
                    _hotMinuteEpoch = minEpoch;
                }

                Interlocked.Increment(ref _hotMinuteCount);

                if (userHash64 is { } uh)
                {
                    _users.AddHash(uh);
                }

                if (tenantHash64 is { } th)
                {
                    _tenants.AddHash(th);
                }
            }

            return lifetime;
        }

        public bool ShouldSample(long lifetimeCount, long windowSlot, int initialSamples, int burstPerWindow)
        {
            if (lifetimeCount <= initialSamples)
            {
                return true;
            }

            if (Volatile.Read(ref _sampleWindow) == windowSlot && Volatile.Read(ref _samplesInWindow) >= burstPerWindow)
            {
                return false;
            }

            lock (_gate)
            {
                if (_sampleWindow != windowSlot)
                {
                    _sampleWindow = windowSlot;
                    _samplesInWindow = 1;
                    return true;
                }

                if (_samplesInWindow < burstPerWindow)
                {
                    _samplesInWindow++;
                    return true;
                }

                return false;
            }
        }

        public void RecordDroppedSample() => Interlocked.Increment(ref _pendingDropped);

        public bool IsIdle(long nowSec) =>
            Interlocked.Read(ref _pendingCount) == 0
            && Interlocked.Read(ref _pendingDropped) == 0
            && nowSec - Volatile.Read(ref _lastActivityEpoch) > 300;

        public AppErrorIssueDelta? Drain()
        {
            if (Interlocked.Read(ref _pendingCount) == 0 && Interlocked.Read(ref _pendingDropped) == 0)
            {
                return null;
            }

            lock (_gate)
            {
                FlushHotMinuteLocked();
                var count = Interlocked.Exchange(ref _pendingCount, 0);
                var dropped = Interlocked.Exchange(ref _pendingDropped, 0);
                if (count == 0 && dropped == 0)
                {
                    return null;
                }

                var minutes = new Dictionary<long, long>(_minuteCounts);
                var hours = new Dictionary<long, long>(_hourCounts);
                var releases = _releases.ToArray();
                var userBytes = _users.Encode();
                var tenantBytes = _tenants.Encode();

                _minuteCounts.Clear();
                _hourCounts.Clear();
                _releases.Clear();
                _users = new ErrorDistinctSketch();
                _tenants = new ErrorDistinctSketch();

                return new AppErrorIssueDelta(
                    key, fingerprint, count, dropped, _firstSeenMs, _lastSeenMs,
                    _firstRelease, _lastRelease, releases, userBytes, tenantBytes,
                    _type, _title, _culprit, _level, _source, minutes, hours);
            }
        }

        public AppErrorIssueDelta? Snapshot()
        {
            if (Interlocked.Read(ref _pendingCount) == 0 && Interlocked.Read(ref _pendingDropped) == 0)
            {
                return null;
            }

            lock (_gate)
            {
                FlushHotMinuteLocked();
                var count = Interlocked.Read(ref _pendingCount);
                var dropped = Interlocked.Read(ref _pendingDropped);
                if (count == 0 && dropped == 0)
                {
                    return null;
                }

                return new AppErrorIssueDelta(
                    key, fingerprint, count, dropped, _firstSeenMs, _lastSeenMs,
                    _firstRelease, _lastRelease, _releases.ToArray(),
                    _users.Encode(), _tenants.Encode(),
                    _type, _title, _culprit, _level, _source,
                    new Dictionary<long, long>(_minuteCounts),
                    new Dictionary<long, long>(_hourCounts));
            }
        }

        public void Restore(in AppErrorIssueDelta delta)
        {
            lock (_gate)
            {
                Interlocked.Add(ref _pendingCount, delta.Count);
                Interlocked.Add(ref _pendingDropped, delta.DroppedCount);
                if (_firstSeenMs == 0 || (delta.FirstSeenMs > 0 && delta.FirstSeenMs < _firstSeenMs))
                {
                    _firstSeenMs = delta.FirstSeenMs;
                    _firstRelease = delta.FirstRelease;
                }

                if (delta.LastSeenMs >= _lastSeenMs)
                {
                    _lastSeenMs = delta.LastSeenMs;
                    _lastRelease = delta.LastRelease;
                    _type = delta.Type;
                    _title = delta.Title;
                    _culprit = delta.Culprit;
                    _level = delta.Level;
                    _source = delta.Source;
                }

                for (var i = 0; i < delta.Releases.Count && _releases.Count < MaxTrackedReleasesPerIssue; i++)
                {
                    _releases.Add(delta.Releases[i]);
                }

                foreach (var (ep, cnt) in delta.MinuteCounts)
                {
                    _minuteCounts[ep] = _minuteCounts.GetValueOrDefault(ep) + cnt;
                }

                foreach (var (ep, cnt) in delta.HourCounts)
                {
                    _hourCounts[ep] = _hourCounts.GetValueOrDefault(ep) + cnt;
                }

                _users.MergeFrom(delta.UserSketch);
                _tenants.MergeFrom(delta.TenantSketch);
            }
        }

        private void FlushHotMinuteLocked()
        {
            var epoch = _hotMinuteEpoch;
            if (epoch < 0)
            {
                return;
            }

            var cnt = Interlocked.Exchange(ref _hotMinuteCount, 0);
            if (cnt <= 0)
            {
                return;
            }

            _minuteCounts[epoch] = _minuteCounts.GetValueOrDefault(epoch) + cnt;
            var hourEpoch = ErrorTrendWindow.Floor(epoch, ErrorTrendWindow.HourStep);
            _hourCounts[hourEpoch] = _hourCounts.GetValueOrDefault(hourEpoch) + cnt;
        }
    }
}
