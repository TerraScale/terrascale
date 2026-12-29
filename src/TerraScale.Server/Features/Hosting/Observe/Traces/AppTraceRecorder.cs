using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed class AppTraceRecorder
{
    private static readonly ConditionalWeakTable<AppTrace, TraceMeta> TraceMetaMap = [];

    private readonly AppTraceConfig _config;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Queue<StoredTraceSegment> _pending = new();
    private readonly HashSet<string> _recentKeptTraces = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentKeptOrder = new();
    private const int MaxRecentKeptTraces = 4_096;
    private long _completedCount;
    private long _keptCount;
    private long _droppedBySample;
    private long _droppedByQueue;

    public AppTraceRecorder(AppTraceConfig config, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        _config = config;
        _time = time;
    }

    public long CompletedCount => Interlocked.Read(ref _completedCount);
    public long KeptCount => Interlocked.Read(ref _keptCount);
    public long DroppedBySample => Interlocked.Read(ref _droppedBySample);
    public long DroppedByQueue => Interlocked.Read(ref _droppedByQueue);

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    public AppTraceSession BeginInvocation(AppKey key, string? incomingTraceparent, int? maxSpans = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        string traceId;
        string? parentSpanId;
        if (W3cTraceContext.TryParseTraceparent(incomingTraceparent, out var parsed))
        {
            traceId = parsed.TraceId;
            parentSpanId = parsed.ParentSpanId;
        }
        else
        {
            traceId = W3cTraceContext.NewTraceId();
            parentSpanId = null;
        }

        return CreateSession(traceId, parentSpanId, maxSpans ?? _config.MaxSpansPerTrace);
    }

    public AppTraceSession BeginChildInvocation(AppInvocation parent, int? maxSpans = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var limit = maxSpans ?? _config.MaxSpansPerTrace;
        if (parent.Trace is { } parentTrace && TraceMetaMap.TryGetValue(parentTrace, out var meta))
        {
            return CreateSession(meta.TraceId, meta.SpanId, limit, meta) with { TenantId = parent.Tenant?.Id };
        }

        if (parent.Trace is { } trace && W3cTraceContext.IsValidTraceId(trace.TraceId))
        {
            return CreateSession(trace.TraceId, null, limit) with { TenantId = parent.Tenant?.Id };
        }

        return CreateSession(W3cTraceContext.NewTraceId(), null, limit) with { TenantId = parent.Tenant?.Id };
    }

    public AppTraceSession BeginBackgroundInvocation(AppKey key, string? propagatedTraceparent, int? maxSpans = null) =>
        BeginInvocation(key, propagatedTraceparent, maxSpans);

    public static bool TryAddGuestSpan(AppTrace? trace, string name, long age, long duration,
        string? parent, IReadOnlyDictionary<string, string>? attributes)
    {
        if (trace is null || !TraceMetaMap.TryGetValue(trace, out var meta))
        {
            return false;
        }

        lock (meta.GuestGate)
        {
            meta.GuestSpans ??= [];
            if (meta.GuestSpans.Count >= 32)
            {
                return false;
            }

            var index = trace.Read().Spans.Count;
            if (index >= meta.Limit)
            {
                return false;
            }

            var outcome = attributes?.GetValueOrDefault("error") == "true" ? "error" : "ok";
            meta.GuestSpans.Add((index, new StoredTraceSpan("guest", name, age, duration, outcome, parent, attributes)));
            return true;
        }
    }

    public static void MarkCapturedError(AppTrace? trace)
    {
        if (trace is not null && TraceMetaMap.TryGetValue(trace, out var meta))
        {
            Volatile.Write(ref meta.HasCapturedError, 1);
        }
    }

    public static string? OutboundTraceparent(AppInvocation? invocation)
    {
        if (invocation?.Trace is not { } trace)
        {
            return null;
        }

        if (TraceMetaMap.TryGetValue(trace, out var meta))
        {
            return W3cTraceContext.FormatTraceparent(meta.TraceId, meta.SpanId, meta.ProbabilisticSample);
        }

        return null;
    }

    public static string? ResponseTraceparent(AppTraceSession session, AppTraceDecision decision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var sampled = decision switch
        {
            AppTraceKept => true,
            AppTraceDropped => false,
        };
        return W3cTraceContext.FormatTraceparent(session.TraceId, session.SpanId, sampled);
    }

    public bool IsProbabilisticSample(string traceId)
    {
        if (_config.SampleRateBps <= 0)
        {
            return false;
        }

        if (_config.SampleRateBps >= 10_000)
        {
            return true;
        }

        Span<byte> input = stackalloc byte[32];
        var len = Encoding.ASCII.GetBytes(traceId.AsSpan(), input);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_config.SamplingKey, input[..len], mac);
        var bucket = BinaryPrimitives.ReadUInt64LittleEndian(mac) % 10_000UL;
        return bucket < (ulong)_config.SampleRateBps;
    }

    public AppTraceDecision Complete(AppTraceCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        Interlocked.Increment(ref _completedCount);

        var session = completion.Session;
        var durationUs = Math.Max(0L, completion.Duration.Ticks / 10);
        var cleanError = TraceSanitizer.SanitizeErrorCode(completion.ErrorCode);
        var hasMeta = TraceMetaMap.TryGetValue(session.Trace, out var meta);
        var hasCapturedError = hasMeta && Volatile.Read(ref meta!.HasCapturedError) != 0;

        string? reason;
        if (completion.Status >= 500 || !string.IsNullOrEmpty(cleanError) || hasCapturedError)
        {
            reason = AppTraceSampleReasons.Error;
        }
        else if (durationUs >= _config.SlowThresholdUs)
        {
            reason = AppTraceSampleReasons.Slow;
        }
        else if (session.ProbabilisticSample || (session.ParentSpanId is not null && WasRecentlyKept(session.TraceId)))
        {
            reason = AppTraceSampleReasons.Sample;
        }
        else
        {
            if (hasMeta && meta!.ParentMeta is { } parentMeta)
            {
                var deferred = BuildSegment(completion, cleanError, durationUs, AppTraceSampleReasons.Sample);
                parentMeta.AddDeferredChild(deferred);
            }

            Interlocked.Increment(ref _droppedBySample);
            return new AppTraceDropped(session.TraceId, session.SpanId, QueueFull: false);
        }

        var segment = BuildSegment(completion, cleanError, durationUs, reason);
        var deferredChildren = hasMeta ? meta!.DrainDeferredChildren() : null;

        lock (_gate)
        {
            if (_pending.Count >= _config.MaxQueueCapacity)
            {
                Interlocked.Increment(ref _droppedByQueue);
                return new AppTraceDropped(session.TraceId, session.SpanId, QueueFull: true);
            }

            if (_removedProjects.Contains(segment.ProjectId)) { return new AppTraceDropped(session.TraceId, session.SpanId, QueueFull: false); }
            _pending.Enqueue(segment);
            TrackKeptTraceLocked(session.TraceId);
            if (deferredChildren is not null)
            {
                for (var i = 0; i < deferredChildren.Count; i++)
                {
                    if (_pending.Count >= _config.MaxQueueCapacity)
                    {
                        Interlocked.Increment(ref _droppedByQueue);
                        break;
                    }

                    if (_removedProjects.Contains(deferredChildren[i].ProjectId)) { continue; }
                    _pending.Enqueue(deferredChildren[i] with { SampleReason = reason });
                    Interlocked.Increment(ref _keptCount);
                }
            }
        }

        Interlocked.Increment(ref _keptCount);
        return new AppTraceKept(session.TraceId, session.SpanId, reason);
    }

    private StoredTraceSegment BuildSegment(
        AppTraceCompletion completion,
        string? cleanError,
        long durationUs,
        string reason)
    {
        var session = completion.Session;
        var (rawSpans, droppedSpans) = session.Trace.Read();
        var cleanSpans = TraceSanitizer.SanitizeSpans(rawSpans, _config.MaxSpansPerTrace);
        var attributeBytes = 0;
        if (TraceMetaMap.TryGetValue(session.Trace, out var meta))
        {
            lock (meta.GuestGate)
            {
                if (meta.GuestSpans is { } guests)
                {
                    foreach (var (index, guest) in guests)
                    {
                        if (index >= cleanSpans.Count || cleanSpans[index] is not { Service: "ts_telemetry", Operation: "span" } call)
                        {
                            droppedSpans++;
                            continue;
                        }

                        var start = Math.Max(0, call.StartUs - guest.StartUs);
                        cleanSpans[index] = guest with { StartUs = start, DurationUs = Math.Min(guest.DurationUs, call.StartUs - start) };
                        attributeBytes += guest.Parent?.Length ?? 0;
                        if (guest.Attributes is { } attributes)
                        {
                            attributeBytes += attributes.Sum(pair => pair.Key.Length + Encoding.UTF8.GetByteCount(pair.Value) + 6);
                        }
                    }
                }
            }
        }

        var cleanMethod = TraceSanitizer.SanitizeMethod(completion.Method);
        var cleanRoute = TraceSanitizer.NormalizeRoute(completion.Path);
        var cleanTrigger = TraceSanitizer.SanitizeTrigger(completion.Trigger);
        var cleanVersion = AppOrigins.IsValidVersion(completion.Version) ? completion.Version : string.Empty;
        var cleanStatus = completion.Status is >= 100 and <= 599 ? completion.Status : 500;
        var tenantId = completion.TenantId ?? session.TenantId;
        var approxBytes = EstimateBytes(cleanRoute, cleanVersion, cleanSpans.Count) + attributeBytes;

        return new StoredTraceSegment(
            SpanId: session.SpanId,
            TraceId: session.TraceId,
            ParentSpanId: session.ParentSpanId,
            ProjectId: completion.Key.ProjectId,
            App: completion.Key.Name,
            Version: cleanVersion,
            Trigger: cleanTrigger,
            Method: cleanMethod,
            Route: cleanRoute,
            Status: cleanStatus,
            ErrorCode: cleanError,
            SampleReason: reason,
            StartedAtMs: session.StartedAt.ToUnixTimeMilliseconds(),
            DurationUs: durationUs,
            DroppedSpans: Math.Max(0, droppedSpans),
            Spans: cleanSpans,
            Node: _config.Node,
            Region: _config.Region,
            ApproxBytes: approxBytes + (tenantId?.Length ?? 0),
            TenantId: tenantId);
    }

    public List<StoredTraceSegment> DrainBatch(int maxCount = 512)
    {
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return [];
            }

            var take = Math.Min(_pending.Count, Math.Max(1, maxCount));
            var list = new List<StoredTraceSegment>(take);
            for (var i = 0; i < take; i++)
            {
                list.Add(_pending.Dequeue());
            }

            return list;
        }
    }

    public void Restore(IReadOnlyList<StoredTraceSegment> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var remaining = _config.MaxQueueCapacity - _pending.Count;
            var count = Math.Min(items.Count, Math.Max(0, remaining));
            for (var i = 0; i < count; i++)
            {
                if (!_removedProjects.Contains(items[i].ProjectId)) { _pending.Enqueue(items[i]); }
            }

            var lost = items.Count - count;
            if (lost > 0)
            {
                Interlocked.Add(ref _droppedByQueue, lost);
            }
        }
    }

    public List<AppTraceSummary> SnapshotPendingList(AppKey key, AppTraceListQuery query)
    {
        List<AppTraceSummary>? result = null;
        lock (_gate)
        {
            foreach (var seg in _pending)
            {
                if (!string.Equals(seg.ProjectId, key.ProjectId, StringComparison.Ordinal)
                    || !string.Equals(seg.App, key.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!query.MatchesSegment(seg))
                {
                    continue;
                }

                result ??= [];
                result.Add(ToSummary(seg));
            }
        }

        return result ?? [];
    }

    public List<StoredTraceSegment> SnapshotPendingByTraceId(string projectId, string traceId)
    {
        List<StoredTraceSegment>? result = null;
        lock (_gate)
        {
            foreach (var seg in _pending)
            {
                if (string.Equals(seg.ProjectId, projectId, StringComparison.Ordinal)
                    && string.Equals(seg.TraceId, traceId, StringComparison.Ordinal))
                {
                    result ??= [];
                    result.Add(seg);
                }
            }
        }

        return result ?? [];
    }

    public void RemoveApp(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            var kept = new Queue<StoredTraceSegment>(_pending.Count);
            while (_pending.Count > 0)
            {
                var item = _pending.Dequeue();
                if (!string.Equals(item.ProjectId, key.ProjectId, StringComparison.Ordinal)
                    || !string.Equals(item.App, key.Name, StringComparison.Ordinal))
                {
                    kept.Enqueue(item);
                }
            }

            while (kept.Count > 0)
            {
                _pending.Enqueue(kept.Dequeue());
            }
        }
    }

    private readonly HashSet<string> _removedProjects = new(StringComparer.Ordinal);

    public void RemoveProject(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        lock (_gate)
        {
            _removedProjects.Add(projectId);
            if (_pending.Count == 0)
            {
                return;
            }

            var kept = new Queue<StoredTraceSegment>(_pending.Count);
            while (_pending.Count > 0)
            {
                var item = _pending.Dequeue();
                if (!string.Equals(item.ProjectId, projectId, StringComparison.Ordinal))
                {
                    kept.Enqueue(item);
                }
            }

            while (kept.Count > 0)
            {
                _pending.Enqueue(kept.Dequeue());
            }
        }
    }

    internal static AppTraceSummary ToSummary(StoredTraceSegment seg) => new(
        seg.TraceId,
        seg.SpanId,
        seg.ParentSpanId,
        seg.App,
        seg.Version,
        seg.Trigger,
        seg.Method,
        seg.Route,
        seg.Status,
        seg.ErrorCode,
        seg.SampleReason,
        DateTimeOffset.FromUnixTimeMilliseconds(seg.StartedAtMs),
        AppTraceWaterfall.RoundMs(seg.DurationUs),
        seg.Spans.Count,
        seg.DroppedSpans,
        seg.Node,
        seg.Region,
        seg.TenantId);

    private bool WasRecentlyKept(string traceId)
    {
        lock (_gate)
        {
            return _recentKeptTraces.Contains(traceId);
        }
    }

    private void TrackKeptTraceLocked(string traceId)
    {
        if (!_recentKeptTraces.Add(traceId))
        {
            return;
        }

        _recentKeptOrder.Enqueue(traceId);
        while (_recentKeptOrder.Count > MaxRecentKeptTraces)
        {
            _recentKeptTraces.Remove(_recentKeptOrder.Dequeue());
        }
    }

    private AppTraceSession CreateSession(string traceId, string? parentSpanId, int maxSpans, TraceMeta? parentMeta = null)
    {
        var spanId = W3cTraceContext.NewSpanId();
        var sampled = IsProbabilisticSample(traceId);
        var trace = new AppTrace(traceId, Math.Max(1, maxSpans));
        TraceMetaMap.AddOrUpdate(trace, new TraceMeta(traceId, spanId, parentSpanId, sampled, parentMeta, maxSpans));
        return new AppTraceSession(trace, traceId, spanId, parentSpanId, _time.GetUtcNow(), sampled);
    }

    private static int EstimateBytes(string route, string version, int spanCount) =>
        256 + Encoding.UTF8.GetByteCount(route) + Encoding.UTF8.GetByteCount(version) + (spanCount * 96);

    private sealed class TraceMeta(string traceId, string spanId, string? parentSpanId, bool probabilisticSample, TraceMeta? parentMeta, int limit)
    {
        private const int MaxDeferredChildren = 32;
        private readonly Lock _childrenGate = new();
        private List<StoredTraceSegment>? _deferredChildren;

        public string TraceId { get; } = traceId;
        public string SpanId { get; } = spanId;
        public string? ParentSpanId { get; } = parentSpanId;
        public bool ProbabilisticSample { get; } = probabilisticSample;
        public TraceMeta? ParentMeta { get; } = parentMeta;
        public int HasCapturedError;
        public int Limit { get; } = limit;
        public Lock GuestGate { get; } = new();
        public List<(int Index, StoredTraceSpan Span)>? GuestSpans;

        public void AddDeferredChild(StoredTraceSegment segment)
        {
            lock (_childrenGate)
            {
                _deferredChildren ??= [];
                if (_deferredChildren.Count < MaxDeferredChildren)
                {
                    _deferredChildren.Add(segment);
                }
            }
        }

        public List<StoredTraceSegment>? DrainDeferredChildren()
        {
            lock (_childrenGate)
            {
                var drained = _deferredChildren;
                _deferredChildren = null;
                return drained;
            }
        }
    }
}
