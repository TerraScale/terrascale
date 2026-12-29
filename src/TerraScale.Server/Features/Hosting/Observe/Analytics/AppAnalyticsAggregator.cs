using System.Threading.Channels;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed class AppAnalyticsAggregator : IAppAnalyticsSink
{
    private readonly AppAnalyticsConfig _config;
    private readonly AppAnalyticsKeyStore? _keys;
    private readonly TimeProvider _time;
    private readonly Channel<AppAnalyticsIngestItem> _queue;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<(string Day, string ProjectId, string App), AppAnalyticsDayDelta> _deltas = new();
    private readonly Dictionary<(string Day, string ProjectId, string App), VisitorDayState> _visitors = new();
    private long _droppedEvents;
    private long _botsDropped;
    private long _dntDropped;
    private long _acceptedEvents;

    public AppAnalyticsAggregator(
        AppAnalyticsConfig config,
        TimeProvider time,
        AppAnalyticsKeyStore? keys = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        _config = config;
        _time = time;
        _keys = keys;
        _queue = Channel.CreateBounded<AppAnalyticsIngestItem>(new BoundedChannelOptions(config.MaxQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public long DroppedEvents => Interlocked.Read(ref _droppedEvents);

    public long BotsDropped => Interlocked.Read(ref _botsDropped);

    public long DntDropped => Interlocked.Read(ref _dntDropped);

    public long AcceptedEvents => Interlocked.Read(ref _acceptedEvents);

    public int QueuedCount => _queue.Reader.CanCount ? _queue.Reader.Count : 0;

    public ChannelReader<AppAnalyticsIngestItem> Reader => _queue.Reader;

    public void RecordBotDropped() => Interlocked.Increment(ref _botsDropped);

    public void RecordDntDropped() => Interlocked.Increment(ref _dntDropped);

    public bool TryEnqueue(AppAnalyticsIngestItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_queue.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _acceptedEvents);
            return true;
        }

        Interlocked.Increment(ref _droppedEvents);
        return false;
    }

    public void ApplyImmediate(AppAnalyticsIngestItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Interlocked.Increment(ref _acceptedEvents);
        lock (_stateLock)
        {
            ApplyLocked(item);
        }
    }

    public int DrainQueue(int maxItems = 16_384)
    {
        var count = 0;
        var batch = new List<AppAnalyticsIngestItem>(Math.Min(maxItems, 256));
        while (count < maxItems && _queue.Reader.TryRead(out var item))
        {
            batch.Add(item);
            count++;
        }

        if (batch.Count == 0)
        {
            return 0;
        }

        lock (_stateLock)
        {
            for (var i = 0; i < batch.Count; i++)
            {
                ApplyLocked(batch[i]);
            }
        }

        return count;
    }

    public void RecordServerEvent(AppKey key, string? tenantId, string name, IReadOnlyDictionary<string, string>? properties = null)
    {
        if (!AppAnalyticsPrivacy.IsValidEventName(name))
        {
            return;
        }

        var now = _time.GetUtcNow();
        var day = AppAnalyticsWindow.FormatDay(now);
        var props = AppAnalyticsPrivacy.SanitizeProperties(properties);
        TryEnqueue(new AppAnalyticsIngestItem(
            AppAnalyticsEventKind.CustomEvent,
            key,
            day,
            now.ToUnixTimeMilliseconds(),
            0,
            false,
            null,
            null,
            null,
            null,
            null,
            0,
            null,
            null,
            null,
            name,
            props));
    }

    public void RecordServerPageView(
        AppKey key,
        string? tenantId,
        string path,
        string? referrerHost,
        string? country,
        string? device,
        string? ip,
        string? userAgent,
        bool dntOrGpc)
    {
        if (dntOrGpc)
        {
            RecordDntDropped();
            return;
        }

        if (AppAnalyticsPrivacy.IsBotUserAgent(userAgent))
        {
            RecordBotDropped();
            return;
        }

        var now = _time.GetUtcNow();
        var day = AppAnalyticsWindow.FormatDay(now);
        ulong visitorHash = 0;
        var hasVisitor = false;
        if (_keys is not null)
        {
            Span<byte> keyBytes = stackalloc byte[32];
            if (_keys.TryGetCachedKey(day, keyBytes))
            {
                visitorHash = AppAnalyticsPrivacy.ComputeVisitorHash(keyBytes, key.ProjectId, key.Name, tenantId, ip, userAgent);
                hasVisitor = visitorHash != 0;
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(keyBytes);
            }
        }

        TryEnqueue(new AppAnalyticsIngestItem(
            AppAnalyticsEventKind.PageView,
            key,
            day,
            now.ToUnixTimeMilliseconds(),
            visitorHash,
            hasVisitor,
            AppAnalyticsPrivacy.NormalizePath(path),
            referrerHost,
            null,
            AppAnalyticsPrivacy.NormalizeCountry(country),
            AppAnalyticsPrivacy.NormalizeDevice(device),
            0,
            null,
            null,
            null,
            null,
            null));
    }

    public IReadOnlyList<AppAnalyticsDayDelta> DrainDeltas()
    {
        DrainQueue();
        lock (_stateLock)
        {
            if (_deltas.Count == 0)
            {
                return [];
            }

            var list = new List<AppAnalyticsDayDelta>(_deltas.Count);
            foreach (var delta in _deltas.Values)
            {
                list.Add(delta);
            }

            _deltas.Clear();
            return list;
        }
    }

    public IReadOnlyList<AppAnalyticsDayDelta> SnapshotLiveDeltas(AppKey key, string startDay, string endDay)
    {
        DrainQueue();
        lock (_stateLock)
        {
            var list = new List<AppAnalyticsDayDelta>();
            foreach (var (k, delta) in _deltas)
            {
                if (string.Equals(k.ProjectId, key.ProjectId, StringComparison.Ordinal)
                    && string.Equals(k.App, key.Name, StringComparison.Ordinal)
                    && string.CompareOrdinal(k.Day, startDay) >= 0
                    && string.CompareOrdinal(k.Day, endDay) <= 0)
                {
                    list.Add(CloneDelta(delta));
                }
            }

            return list;
        }
    }

    public void Restore(IReadOnlyList<AppAnalyticsDayDelta> deltas)
    {
        if (deltas.Count == 0)
        {
            return;
        }

        lock (_stateLock)
        {
            for (var i = 0; i < deltas.Count; i++)
            {
                var incoming = deltas[i];
                var dictKey = (incoming.Day, incoming.Key.ProjectId, incoming.Key.Name);
                if (!_deltas.TryGetValue(dictKey, out var target))
                {
                    target = new AppAnalyticsDayDelta(incoming.Day, incoming.Key);
                    _deltas[dictKey] = target;
                }

                target.MergeFrom(incoming);
            }
        }
    }

    public IReadOnlyList<AppAnalyticsFunnelVisitorMatch> EvaluateFunnelLocal(
        AppKey key,
        string day,
        IReadOnlyList<AppAnalyticsFunnelStepInput> steps)
    {
        DrainQueue();
        lock (_stateLock)
        {
            if (!_visitors.TryGetValue((day, key.ProjectId, key.Name), out var state))
            {
                return [];
            }

            return AppAnalyticsFunnels.ExtractVisitorMatches(state.FunnelSteps, steps);
        }
    }

    public int PurgeExpiredDays(string currentDay)
    {
        var purged = 0;
        lock (_stateLock)
        {
            var removeKeys = new List<(string Day, string ProjectId, string App)>();
            foreach (var key in _visitors.Keys)
            {
                if (string.CompareOrdinal(key.Day, currentDay) < 0)
                {
                    removeKeys.Add(key);
                }
            }

            for (var i = 0; i < removeKeys.Count; i++)
            {
                if (_visitors.TryGetValue(removeKeys[i], out var state))
                {
                    state.Clear();
                }

                _visitors.Remove(removeKeys[i]);
                purged++;
            }
        }

        return purged;
    }

    public void ForgetApp(AppKey key)
    {
        lock (_stateLock)
        {
            var removeDeltas = _deltas.Keys
                .Where(k => string.Equals(k.ProjectId, key.ProjectId, StringComparison.Ordinal)
                    && string.Equals(k.App, key.Name, StringComparison.Ordinal))
                .ToList();
            for (var i = 0; i < removeDeltas.Count; i++)
            {
                _deltas.Remove(removeDeltas[i]);
            }

            var removeVisitors = _visitors.Keys
                .Where(k => string.Equals(k.ProjectId, key.ProjectId, StringComparison.Ordinal)
                    && string.Equals(k.App, key.Name, StringComparison.Ordinal))
                .ToList();
            for (var i = 0; i < removeVisitors.Count; i++)
            {
                if (_visitors.TryGetValue(removeVisitors[i], out var state))
                {
                    state.Clear();
                }

                _visitors.Remove(removeVisitors[i]);
            }
        }
    }

    public void ForgetProject(string projectId)
    {
        lock (_stateLock)
        {
            var removeDeltas = _deltas.Keys
                .Where(k => string.Equals(k.ProjectId, projectId, StringComparison.Ordinal))
                .ToList();
            for (var i = 0; i < removeDeltas.Count; i++)
            {
                _deltas.Remove(removeDeltas[i]);
            }

            var removeVisitors = _visitors.Keys
                .Where(k => string.Equals(k.ProjectId, projectId, StringComparison.Ordinal))
                .ToList();
            for (var i = 0; i < removeVisitors.Count; i++)
            {
                if (_visitors.TryGetValue(removeVisitors[i], out var state))
                {
                    state.Clear();
                }

                _visitors.Remove(removeVisitors[i]);
            }
        }
    }

    public int InMemoryVisitorDayBuckets
    {
        get
        {
            lock (_stateLock)
            {
                var total = 0;
                foreach (var state in _visitors.Values)
                {
                    total += state.Sessions.Count;
                }

                return total;
            }
        }
    }

    private void ApplyLocked(AppAnalyticsIngestItem item)
    {
        var dictKey = (item.Day, item.Key.ProjectId, item.Key.Name);
        if (!_deltas.TryGetValue(dictKey, out var delta))
        {
            delta = new AppAnalyticsDayDelta(item.Day, item.Key);
            _deltas[dictKey] = delta;
        }

        switch (item.Kind)
        {
            case AppAnalyticsEventKind.PageView:
                ApplyPageView(delta, dictKey, item);
                break;
            case AppAnalyticsEventKind.Leave:
                ApplyLeave(delta, item);
                break;
            case AppAnalyticsEventKind.Vitals:
                ApplyVitals(delta, item);
                break;
            case AppAnalyticsEventKind.CustomEvent:
                ApplyCustomEvent(delta, dictKey, item);
                break;
        }
    }

    private void ApplyPageView(AppAnalyticsDayDelta delta, (string Day, string ProjectId, string App) dictKey, AppAnalyticsIngestItem item)
    {
        delta.Totals.PageViews++;
        if (item.HasVisitor)
        {
            delta.Totals.Visitors.Add(item.VisitorHash);
        }

        var path = string.IsNullOrEmpty(item.Path) ? "/" : item.Path;
        var pageBucket = GetOrAddDim(delta, AppAnalyticsDimKinds.Page, path, _config.MaxPathsPerDay);
        if (pageBucket is not null)
        {
            pageBucket.Count++;
            if (item.HasVisitor)
            {
                pageBucket.Visitors.Add(item.VisitorHash);
            }
        }

        var isNewVisit = true;
        if (item.HasVisitor)
        {
            var state = GetOrAddVisitorState(dictKey);
            if (state.Sessions.TryGetValue(item.VisitorHash, out var session))
            {
                var gap = item.TimestampMs - session.LastSeenMs;
                if (gap >= 0 && gap <= AppAnalyticsConfig.VisitTimeoutMs)
                {
                    isNewVisit = false;
                    session.LastSeenMs = item.TimestampMs;
                    session.PageViews++;
                    if (session.PageViews == 2)
                    {
                        delta.Totals.Bounces--;
                    }

                    state.Sessions[item.VisitorHash] = session;
                }
                else
                {
                    state.Sessions[item.VisitorHash] = new VisitorSession(item.TimestampMs, 1);
                }
            }
            else if (state.Sessions.Count < _config.MaxVisitorsInMemoryPerAppDay)
            {
                state.Sessions[item.VisitorHash] = new VisitorSession(item.TimestampMs, 1);
            }

            RecordFunnelStep(state, item.VisitorHash, item.TimestampMs, AppAnalyticsFunnels.StepKey(AppAnalyticsFunnels.StepPage, path));
        }

        if (isNewVisit)
        {
            delta.Totals.Visits++;
            delta.Totals.Bounces++;

            if (!string.IsNullOrEmpty(item.ReferrerHost))
            {
                var refBucket = GetOrAddDim(delta, AppAnalyticsDimKinds.Referrer, item.ReferrerHost, _config.MaxReferrersPerDay);
                if (refBucket is not null)
                {
                    refBucket.Visits++;
                    if (item.HasVisitor)
                    {
                        refBucket.Visitors.Add(item.VisitorHash);
                    }
                }
            }

            if (!string.IsNullOrEmpty(item.CampaignKey))
            {
                var campBucket = GetOrAddDim(delta, AppAnalyticsDimKinds.Campaign, item.CampaignKey, _config.MaxCampaignsPerDay);
                if (campBucket is not null)
                {
                    campBucket.Visits++;
                    if (item.HasVisitor)
                    {
                        campBucket.Visitors.Add(item.VisitorHash);
                    }
                }
            }

            if (!string.IsNullOrEmpty(item.Country))
            {
                var countryBucket = GetOrAddDim(delta, AppAnalyticsDimKinds.Country, item.Country, _config.MaxCountriesPerDay);
                if (countryBucket is not null)
                {
                    countryBucket.Visits++;
                    if (item.HasVisitor)
                    {
                        countryBucket.Visitors.Add(item.VisitorHash);
                    }
                }
            }

            var device = string.IsNullOrEmpty(item.Device) ? AppAnalyticsDevices.Unknown : item.Device;
            var deviceBucket = GetOrAddDim(delta, AppAnalyticsDimKinds.Device, device, 8);
            if (deviceBucket is not null)
            {
                deviceBucket.Visits++;
                if (item.HasVisitor)
                {
                    deviceBucket.Visitors.Add(item.VisitorHash);
                }
            }
        }
    }

    private void ApplyLeave(AppAnalyticsDayDelta delta, AppAnalyticsIngestItem item)
    {
        var clamped = Math.Clamp(item.DurationMs, 0, AppAnalyticsConfig.MaxTimeOnPageMs);
        if (clamped <= 0)
        {
            return;
        }

        delta.Totals.TimeSumMs += clamped;
        delta.Totals.TimeSamples++;
        if (!string.IsNullOrEmpty(item.Path))
        {
            var pageBucket = GetOrAddDim(delta, AppAnalyticsDimKinds.Page, item.Path, _config.MaxPathsPerDay);
            if (pageBucket is not null)
            {
                pageBucket.TimeSumMs += clamped;
                pageBucket.TimeSamples++;
            }
        }
    }

    private static void ApplyVitals(AppAnalyticsDayDelta delta, AppAnalyticsIngestItem item)
    {
        if (item.LcpMs is { } lcp && double.IsFinite(lcp) && lcp >= 0)
        {
            delta.Totals.Lcp.Record(lcp);
        }

        if (item.InpMs is { } inp && double.IsFinite(inp) && inp >= 0)
        {
            delta.Totals.Inp.Record(inp);
        }

        if (item.Cls is { } cls && double.IsFinite(cls) && cls >= 0)
        {
            delta.Totals.Cls.Record(cls);
        }
    }

    private void ApplyCustomEvent(AppAnalyticsDayDelta delta, (string Day, string ProjectId, string App) dictKey, AppAnalyticsIngestItem item)
    {
        if (string.IsNullOrEmpty(item.EventName))
        {
            return;
        }

        delta.Totals.Events++;
        if (!delta.Events.TryGetValue(item.EventName, out var bucket))
        {
            if (delta.Events.Count >= _config.MaxEventsPerDay)
            {
                return;
            }

            bucket = new AppAnalyticsLocalEventBucket();
            delta.Events[item.EventName] = bucket;
        }

        bucket.Count++;
        if (item.HasVisitor)
        {
            bucket.Visitors.Add(item.VisitorHash);
            var state = GetOrAddVisitorState(dictKey);
            RecordFunnelStep(state, item.VisitorHash, item.TimestampMs, AppAnalyticsFunnels.StepKey(AppAnalyticsFunnels.StepEvent, item.EventName));
        }

        if (item.Properties is { Length: > 0 } props)
        {
            for (var i = 0; i < props.Length; i++)
            {
                var kv = (props[i].Key, props[i].Value);
                if (bucket.Properties.TryGetValue(kv, out var existing))
                {
                    bucket.Properties[kv] = existing + 1;
                }
                else if (bucket.Properties.Count < AppAnalyticsConfig.MaxPropKeysPerEvent * AppAnalyticsConfig.MaxPropValuesPerKey)
                {
                    bucket.Properties[kv] = 1;
                }
            }
        }
    }

    private static AppAnalyticsLocalDimBucket? GetOrAddDim(AppAnalyticsDayDelta delta, string kind, string key, int maxForKind)
    {
        var dimKey = new AppAnalyticsDimKey(kind, key);
        if (delta.Dimensions.TryGetValue(dimKey, out var existing))
        {
            return existing;
        }

        var countForKind = 0;
        foreach (var k in delta.Dimensions.Keys)
        {
            if (string.Equals(k.Kind, kind, StringComparison.Ordinal))
            {
                countForKind++;
            }
        }

        if (countForKind >= maxForKind)
        {
            return null;
        }

        var bucket = new AppAnalyticsLocalDimBucket();
        delta.Dimensions[dimKey] = bucket;
        return bucket;
    }

    private VisitorDayState GetOrAddVisitorState((string Day, string ProjectId, string App) dictKey)
    {
        if (!_visitors.TryGetValue(dictKey, out var state))
        {
            state = new VisitorDayState();
            _visitors[dictKey] = state;
        }

        return state;
    }

    private void RecordFunnelStep(VisitorDayState state, ulong visitorHash, long timestampMs, string stepKey)
    {
        if (!state.FunnelSteps.TryGetValue(visitorHash, out var list))
        {
            if (state.FunnelSteps.Count >= _config.MaxVisitorsInMemoryPerAppDay)
            {
                return;
            }

            list = [];
            state.FunnelSteps[visitorHash] = list;
        }

        if (list.Count < _config.MaxFunnelStepsPerVisitor)
        {
            list.Add((timestampMs, stepKey));
        }
    }

    private static AppAnalyticsDayDelta CloneDelta(AppAnalyticsDayDelta source)
    {
        var clone = new AppAnalyticsDayDelta(source.Day, source.Key);
        clone.MergeFrom(source);
        return clone;
    }

    private struct VisitorSession(long lastSeenMs, int pageViews)
    {
        public long LastSeenMs = lastSeenMs;
        public int PageViews = pageViews;
    }

    private sealed class VisitorDayState
    {
        public Dictionary<ulong, VisitorSession> Sessions { get; } = [];
        public Dictionary<ulong, List<(long TimestampMs, string StepKey)>> FunnelSteps { get; } = [];

        public void Clear()
        {
            Sessions.Clear();
            FunnelSteps.Clear();
        }
    }
}
