using System.Globalization;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal static class AppTraceWaterfall
{
    public static AppTraceGetQueryOutcome Build(
        string projectId,
        string app,
        string traceId,
        IReadOnlyList<StoredTraceSegment> rawSegments,
        AppTraceCoverage coverage)
    {
        var byId = new Dictionary<string, StoredTraceSegment>(StringComparer.Ordinal);
        var belongsToApp = false;

        for (var i = 0; i < rawSegments.Count; i++)
        {
            var seg = rawSegments[i];
            if (!string.Equals(seg.ProjectId, projectId, StringComparison.Ordinal)
                || !string.Equals(seg.TraceId, traceId, StringComparison.Ordinal))
            {
                continue;
            }

            byId.TryAdd(seg.SpanId, seg);
            if (string.Equals(seg.App, app, StringComparison.Ordinal))
            {
                belongsToApp = true;
            }
        }

        if (byId.Count == 0 || !belongsToApp)
        {
            return new AppTraceNotFound("Trace was not found.");
        }

        var ordered = byId.Values.ToList();
        ordered.Sort(static (a, b) =>
        {
            var cmp = a.StartedAtMs.CompareTo(b.StartedAtMs);
            if (cmp != 0)
            {
                return cmp;
            }

            return string.CompareOrdinal(a.SpanId, b.SpanId);
        });

        var children = new Dictionary<string, List<StoredTraceSegment>>(StringComparer.Ordinal);
        var roots = new List<StoredTraceSegment>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var seg = ordered[i];
            if (!string.IsNullOrEmpty(seg.ParentSpanId)
                && !string.Equals(seg.ParentSpanId, seg.SpanId, StringComparison.Ordinal)
                && byId.ContainsKey(seg.ParentSpanId))
            {
                if (!children.TryGetValue(seg.ParentSpanId, out var list))
                {
                    list = [];
                    children[seg.ParentSpanId] = list;
                }

                list.Add(seg);
            }
            else
            {
                roots.Add(seg);
            }
        }

        if (roots.Count == 0)
        {
            roots.Add(ordered[0]);
        }

        var traceStartMs = long.MaxValue;
        var traceEndUs = 0L;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].StartedAtMs < traceStartMs)
            {
                traceStartMs = ordered[i].StartedAtMs;
            }
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var seg = ordered[i];
            var relStartUs = Math.Max(0L, (seg.StartedAtMs - traceStartMs) * 1000L);
            var endUs = relStartUs + Math.Max(0L, seg.DurationUs);
            if (endUs > traceEndUs)
            {
                traceEndUs = endUs;
            }
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var segmentViews = new List<AppTraceSegmentView>(ordered.Count);
        var waterfall = new List<AppTraceWaterfallRow>(ordered.Count * 4);
        var totalSpans = 0;
        var totalDropped = 0;

        for (var i = 0; i < roots.Count; i++)
        {
            VisitSegment(
                roots[i],
                depth: 0,
                traceStartMs,
                children,
                visited,
                segmentViews,
                waterfall,
                ref totalSpans,
                ref totalDropped);
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            if (!visited.Contains(ordered[i].SpanId))
            {
                VisitSegment(
                    ordered[i],
                    depth: 0,
                    traceStartMs,
                    children,
                    visited,
                    segmentViews,
                    waterfall,
                    ref totalSpans,
                    ref totalDropped);
            }
        }

        var primary = roots[0];
        var worstStatus = primary.Status;
        var worstError = primary.ErrorCode;
        var reason = primary.SampleReason;
        for (var i = 0; i < ordered.Count; i++)
        {
            var seg = ordered[i];
            if (seg.Status >= 500 && worstStatus < 500)
            {
                worstStatus = seg.Status;
            }

            if (worstError is null && !string.IsNullOrEmpty(seg.ErrorCode))
            {
                worstError = seg.ErrorCode;
            }

            if (seg.SampleReason == AppTraceSampleReasons.Error)
            {
                reason = AppTraceSampleReasons.Error;
            }
            else if (seg.SampleReason == AppTraceSampleReasons.Slow && reason != AppTraceSampleReasons.Error)
            {
                reason = AppTraceSampleReasons.Slow;
            }
        }

        return new AppTraceWaterfallResponse(
            projectId,
            app,
            traceId,
            DateTimeOffset.FromUnixTimeMilliseconds(traceStartMs),
            RoundMs(traceEndUs),
            worstStatus,
            worstError,
            reason,
            totalSpans,
            totalDropped,
            segmentViews,
            waterfall,
            coverage);
    }

    private static void VisitSegment(
        StoredTraceSegment segment,
        int depth,
        long traceStartMs,
        Dictionary<string, List<StoredTraceSegment>> children,
        HashSet<string> visited,
        List<AppTraceSegmentView> segmentViews,
        List<AppTraceWaterfallRow> waterfall,
        ref int totalSpans,
        ref int totalDropped)
    {
        if (!visited.Add(segment.SpanId))
        {
            return;
        }

        var segmentOffsetUs = Math.Max(0L, (segment.StartedAtMs - traceStartMs) * 1000L);
        var segmentOffsetMs = RoundMs(segmentOffsetUs);
        var segmentDurationMs = RoundMs(Math.Max(0L, segment.DurationUs));
        var outcomeText = string.IsNullOrEmpty(segment.ErrorCode)
            ? segment.Status.ToString(CultureInfo.InvariantCulture)
            : segment.ErrorCode;

        waterfall.Add(new AppTraceWaterfallRow(
            Id: segment.SpanId,
            ParentId: segment.ParentSpanId,
            Kind: "invocation",
            App: segment.App,
            Version: segment.Version,
            Trigger: segment.Trigger,
            Service: segment.App,
            Operation: $"{segment.Method} {segment.Route}",
            OffsetMs: segmentOffsetMs,
            DurationMs: segmentDurationMs,
            Outcome: outcomeText,
            Depth: depth,
            Node: segment.Node,
            Region: segment.Region));

        var sortedSpans = segment.Spans.Reverse().OrderBy(span => span.StartUs)
            .ThenByDescending(span => span.DurationUs).ToList();
        var spanViews = new List<AppTraceSpanView>(sortedSpans.Count);
        var containers = new List<int>();
        var descendants = new Dictionary<int, List<int>>();
        for (var i = 0; i < sortedSpans.Count; i++)
        {
            var span = sortedSpans[i];
            var parent = -1;
            for (var j = containers.Count - 1; j >= 0; j--)
            {
                var candidate = sortedSpans[containers[j]];
                if (candidate.StartUs + candidate.DurationUs < span.StartUs + span.DurationUs)
                {
                    continue;
                }

                if (candidate.Service == "guest" && (span.Parent is null || span.Parent == candidate.Operation)
                    || candidate.Service == "runtime" && span.Service == "guest")
                {
                    parent = containers[j];
                    break;
                }
            }

            if (!descendants.TryGetValue(parent, out var siblings))
            {
                siblings = [];
                descendants[parent] = siblings;
            }

            siblings.Add(i);
            if (span.Service == "guest" || span is { Service: "runtime", Operation: "guest_run" })
            {
                containers.Add(i);
            }
        }

        VisitChildren(-1, segment.SpanId, depth + 1);

        void VisitChildren(int index, string parentId, int spanDepth)
        {
            if (!descendants.TryGetValue(index, out var childrenOfSpan))
            {
                return;
            }

            foreach (var i in childrenOfSpan)
            {
                var span = sortedSpans[i];
                var id = string.Create(CultureInfo.InvariantCulture, $"{segment.SpanId}:{i}");
                var startMs = RoundMs(span.StartUs);
                var offsetMs = RoundMs(segmentOffsetUs + span.StartUs);
                var durMs = RoundMs(span.DurationUs);

                spanViews.Add(new AppTraceSpanView(
                    id,
                    parentId,
                    span.Service,
                    span.Operation,
                    startMs,
                    offsetMs,
                    durMs,
                    span.Outcome,
                    spanDepth,
                    span.Attributes));

                waterfall.Add(new AppTraceWaterfallRow(
                    Id: id,
                    ParentId: parentId,
                    Kind: "span",
                    App: segment.App,
                    Version: segment.Version,
                    Trigger: segment.Trigger,
                    Service: span.Service,
                    Operation: span.Operation,
                    OffsetMs: offsetMs,
                    DurationMs: durMs,
                    Outcome: span.Outcome,
                    Depth: spanDepth,
                    Node: segment.Node,
                    Region: segment.Region,
                    Attributes: span.Attributes));
                VisitChildren(i, id, spanDepth + 1);
            }
        }

        totalSpans += spanViews.Count;
        totalDropped += segment.DroppedSpans;

        segmentViews.Add(new AppTraceSegmentView(
            segment.SpanId,
            segment.ParentSpanId,
            segment.App,
            segment.Version,
            segment.Trigger,
            segment.Method,
            segment.Route,
            segment.Status,
            segment.ErrorCode,
            segment.SampleReason,
            DateTimeOffset.FromUnixTimeMilliseconds(segment.StartedAtMs),
            segmentOffsetMs,
            segmentDurationMs,
            segment.Node,
            segment.Region,
            segment.DroppedSpans,
            spanViews,
            segment.TenantId));

        if (children.TryGetValue(segment.SpanId, out var kids))
        {
            for (var i = 0; i < kids.Count; i++)
            {
                VisitSegment(
                    kids[i],
                    depth + 1,
                    traceStartMs,
                    children,
                    visited,
                    segmentViews,
                    waterfall,
                    ref totalSpans,
                    ref totalDropped);
            }
        }
    }

    public static double RoundMs(long microseconds) =>
        Math.Round(Math.Max(0L, microseconds) / 1000.0, 3, MidpointRounding.AwayFromZero);
}
