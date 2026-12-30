using System.Text.Json;

namespace TerraScale;

public sealed record AppObserveMissingNode(
    string Node,
    string Region,
    DateTimeOffset? Since,
    string Reason);

public sealed record AppObserveCoverage(
    bool Complete,
    IReadOnlyList<AppMetricsNodeCoverage> Nodes,
    IReadOnlyList<AppObserveMissingNode> Missing);

public sealed record AppErrorIgnoreRule(
    DateTimeOffset? UntilTime = null,
    long? UntilCount = null,
    bool? UntilNextRelease = null);

public sealed record AppErrorTrendPoint(
    DateTimeOffset BucketStart,
    long Count);

public sealed record AppErrorStatusCounts(
    long Open,
    long Resolved,
    long Ignored);

public sealed record AppErrorSourceContext(
    int StartLine,
    IReadOnlyList<string> Lines,
    int HighlightIndex);

public sealed record AppErrorStackFrame(
    string? Function,
    string? File,
    int? Line,
    int? Column,
    bool InApp,
    string? Module,
    string? Language,
    string? Address,
    string Raw,
    AppErrorSourceContext? Context = null);

public sealed record AppErrorBreadcrumbLog(
    DateTimeOffset Timestamp,
    string Level,
    string Message,
    IReadOnlyDictionary<string, string>? Fields = null);

public sealed record AppErrorHostCall(
    string Service,
    string Operation,
    long StartMicroseconds,
    long DurationMicroseconds,
    string Outcome);

public sealed record AppErrorIssueNote(
    string Id,
    string Author,
    string Body,
    DateTimeOffset CreatedAt);

public sealed record AppErrorIssueSummary(
    string IssueId,
    string Fingerprint,
    string Status,
    string Type,
    string Title,
    string? Culprit,
    string Level,
    string Source,
    string? Assignee,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    string FirstRelease,
    string LastRelease,
    IReadOnlyList<string> Releases,
    long Count,
    long DroppedCount,
    long AffectedUsers,
    long AffectedTenants,
    string? ResolvedInRelease,
    DateTimeOffset? ResolvedAt,
    int RegressionCount,
    DateTimeOffset? LastRegressedAt,
    string? LastRegressedInRelease,
    AppErrorIgnoreRule? IgnoreRule,
    int NoteCount,
    IReadOnlyList<AppErrorTrendPoint> Trend,
    DateTimeOffset UpdatedAt,
    string? UpdatedBy);

public sealed record AppErrorEventDetail(
    string EventId,
    string IssueId,
    string Fingerprint,
    string App,
    string Release,
    string Trigger,
    string Source,
    string Level,
    string Type,
    string Message,
    string? Method,
    string? RoutePath,
    int? Status,
    string? ErrorCode,
    string? Stack,
    IReadOnlyList<AppErrorStackFrame> Frames,
    IReadOnlyList<AppErrorBreadcrumbLog> Logs,
    IReadOnlyList<AppErrorHostCall> HostCalls,
    IReadOnlyDictionary<string, string>? Tags,
    IReadOnlyDictionary<string, JsonElement>? Extra,
    string? TenantId,
    string? UserHash,
    string? RequestId,
    string? TraceId,
    DateTimeOffset OccurredAt,
    string Node,
    string Region);

public sealed record AppErrorIssueListResponse(
    string ProjectId,
    string App,
    string Range,
    IReadOnlyList<AppErrorIssueSummary> Items,
    string? NextCursor,
    long Total,
    AppErrorStatusCounts CountsByStatus,
    string DistinctPrecision,
    AppObserveCoverage Coverage);

public sealed record AppErrorIssueDetailResponse(
    string ProjectId,
    string App,
    string Range,
    AppErrorIssueSummary Issue,
    IReadOnlyList<AppErrorIssueNote> Notes,
    IReadOnlyList<AppErrorEventDetail> Events,
    IReadOnlyList<AppErrorTrendPoint> Trend,
    string DistinctPrecision,
    AppObserveCoverage Coverage);

public sealed record AppErrorIssueListFilter(
    string? Status = null,
    string? Query = null,
    string? Release = null,
    string? Level = null,
    string? Source = null,
    string? Assignee = null,
    string? Sort = null,
    string? Range = null,
    int? Limit = null,
    string? Cursor = null,
    string? TenantId = null);

public sealed record UpdateAppErrorIssueRequest(
    string? Status = null,
    string? Assignee = null,
    bool? ClearAssignee = null,
    string? ResolvedInRelease = null,
    AppErrorIgnoreRule? IgnoreRule = null);

public sealed record AddAppErrorIssueNoteRequest(string Body);

public sealed record BulkAppErrorIssuesRequest(
    IReadOnlyList<string> IssueIds,
    string? Action = null,
    string? Status = null,
    string? Assignee = null,
    bool? ClearAssignee = null,
    string? ResolvedInRelease = null,
    AppErrorIgnoreRule? IgnoreRule = null);

public sealed record BulkAppErrorIssuesResponse(
    int Updated,
    int Deleted,
    IReadOnlyList<string> Missing);

public sealed record DeletedAppErrorIssueResponse(
    string IssueId,
    long DeletedEvents);

public sealed record PutAppErrorAlertRuleRequest(
    bool Enabled = false,
    bool NewIssueEnabled = true,
    bool RegressionEnabled = true,
    bool SpikeEnabled = true,
    long SpikeThreshold = 50,
    int SpikeWindowMinutes = 5,
    double SpikeMultiplier = 3.0,
    int SpikeCooldownMinutes = 30,
    bool EmailEnabled = true,
    bool WebhookEnabled = true);

public sealed record AppErrorAlertRuleResponse(
    string ProjectId,
    string App,
    bool Enabled,
    bool NewIssueEnabled,
    bool RegressionEnabled,
    bool SpikeEnabled,
    long SpikeThreshold,
    int SpikeWindowMinutes,
    double SpikeMultiplier,
    int SpikeCooldownMinutes,
    bool EmailEnabled,
    bool WebhookEnabled,
    bool Configured,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

public sealed record AppAnalyticsTotals(
    long PageViews,
    long Visitors,
    long Visits,
    long Bounces,
    double BounceRate,
    double AvgTimeOnPageMs,
    long TimeOnPageSamples,
    long Events,
    double? LcpP75Ms,
    double? InpP75Ms,
    double? ClsP75,
    long LcpSamples,
    long InpSamples,
    long ClsSamples);

public sealed record AppAnalyticsPoint(
    string Day,
    long PageViews,
    long Visitors,
    long Visits,
    long Bounces,
    double BounceRate,
    double AvgTimeOnPageMs,
    long Events);

public sealed record AppAnalyticsPageStat(
    string Path,
    long PageViews,
    long Visitors,
    double AvgTimeOnPageMs);

public sealed record AppAnalyticsReferrerStat(
    string Host,
    long Visits,
    long Visitors);

public sealed record AppAnalyticsCampaignStat(
    string? Source,
    string? Medium,
    string? Campaign,
    string? Term,
    string? Content,
    long Visits,
    long Visitors);

public sealed record AppAnalyticsCountryStat(
    string Country,
    long Visits,
    long Visitors);

public sealed record AppAnalyticsDeviceStat(
    string Device,
    long Visits,
    long Visitors);

public sealed record AppAnalyticsVitalMetric(
    double? P75,
    long Samples);

public sealed record AppAnalyticsWebVitals(
    AppAnalyticsVitalMetric Lcp,
    AppAnalyticsVitalMetric Inp,
    AppAnalyticsVitalMetric Cls);

public sealed record AppAnalyticsEventPropValue(
    string Value,
    long Count);

public sealed record AppAnalyticsEventProp(
    string Key,
    IReadOnlyList<AppAnalyticsEventPropValue> Values);

public sealed record AppAnalyticsEventStat(
    string Name,
    long Count,
    long Visitors,
    IReadOnlyList<AppAnalyticsEventProp> Properties);

public sealed record AppAnalyticsResponse(
    string ProjectId,
    string App,
    string Range,
    string StartDay,
    string EndDay,
    string VisitorNote,
    string BotMethod,
    AppAnalyticsTotals Totals,
    IReadOnlyList<AppAnalyticsPoint> Series,
    IReadOnlyList<AppAnalyticsPageStat> TopPages,
    IReadOnlyList<AppAnalyticsReferrerStat> Referrers,
    IReadOnlyList<AppAnalyticsCampaignStat> Campaigns,
    IReadOnlyList<AppAnalyticsCountryStat> Countries,
    IReadOnlyList<AppAnalyticsDeviceStat> Devices,
    AppAnalyticsWebVitals WebVitals,
    IReadOnlyList<AppAnalyticsEventStat> CustomEvents,
    AppObserveCoverage Coverage);

public sealed record AppAnalyticsFunnelStep(
    int Index,
    string Kind,
    string Target,
    long Visitors,
    double ConversionFromPrevious,
    double ConversionFromStart);

public sealed record AppAnalyticsFunnelResponse(
    string ProjectId,
    string App,
    string Day,
    string VisitorNote,
    IReadOnlyList<AppAnalyticsFunnelStep> Steps,
    AppObserveCoverage Coverage);

public sealed record AppTraceListFilter(
    string? Range = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    string? Route = null,
    string? Status = null,
    long? MinDurationMs = null,
    long? MaxDurationMs = null,
    string? Sort = null,
    int? Limit = null,
    string? TenantId = null);

public sealed record AppTraceSummary(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string App,
    string Version,
    string Trigger,
    string? Method,
    string? Route,
    int? Status,
    string? ErrorCode,
    string SampleReason,
    DateTimeOffset StartedAt,
    double DurationMs,
    int SpanCount,
    int DroppedSpans,
    string Node,
    string Region,
    string? TenantId = null);

public sealed record AppTraceListResponse(
    string ProjectId,
    string App,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<AppTraceSummary> Items,
    AppObserveCoverage Coverage);

public sealed record AppTraceSpan(
    string Id,
    string? ParentId,
    string Service,
    string Operation,
    double StartMs,
    double OffsetMs,
    double DurationMs,
    string Outcome,
    int Depth);

public sealed record AppTraceSegment(
    string SpanId,
    string? ParentSpanId,
    string App,
    string Version,
    string Trigger,
    string? Method,
    string? Route,
    int? Status,
    string? ErrorCode,
    string SampleReason,
    DateTimeOffset StartedAt,
    double OffsetMs,
    double DurationMs,
    string Node,
    string Region,
    int DroppedSpans,
    IReadOnlyList<AppTraceSpan> Spans,
    string? TenantId = null);

public sealed record AppTraceWaterfallEntry(
    string Id,
    string? ParentId,
    string Kind,
    string App,
    string Version,
    string Trigger,
    string? Service,
    string? Operation,
    double OffsetMs,
    double DurationMs,
    string Outcome,
    int Depth,
    string Node,
    string Region,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed record AppTraceWaterfallResponse(
    string ProjectId,
    string App,
    string TraceId,
    DateTimeOffset StartedAt,
    double DurationMs,
    int? Status,
    string? ErrorCode,
    string SampleReason,
    int SpanCount,
    int DroppedSpans,
    IReadOnlyList<AppTraceSegment> Segments,
    IReadOnlyList<AppTraceWaterfallEntry> Waterfall,
    AppObserveCoverage Coverage);

public sealed record AppCustomMetricTotals(
    long Samples,
    double Sum,
    double Avg,
    double Min,
    double Max,
    double Last,
    double? P50,
    double? P95,
    double? P99);

public sealed record AppCustomMetricPoint(
    DateTimeOffset BucketStart,
    long Samples,
    double Value,
    double Sum,
    double Avg,
    double Min,
    double Max,
    double Last,
    double? P50,
    double? P95,
    double? P99);

public sealed record AppCustomMetricSeries(
    IReadOnlyDictionary<string, string> Tags,
    AppCustomMetricTotals Totals,
    IReadOnlyList<AppCustomMetricPoint> Points);

public sealed record AppCustomMetricGroup(
    string Name,
    string Kind,
    IReadOnlyList<AppCustomMetricSeries> Series);

public sealed record AppCustomMetricsResponse(
    string ProjectId,
    string App,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    long StepSeconds,
    IReadOnlyList<AppCustomMetricGroup> Metrics,
    AppObserveCoverage Coverage);

public readonly union AppErrorIssueListOutcome(AppErrorIssueListResponse, ApiFailure) : ISdkOutcome<AppErrorIssueListOutcome>
{
    static AppErrorIssueListOutcome ISdkOutcome<AppErrorIssueListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppErrorIssueDetailOutcome(AppErrorIssueDetailResponse, ApiFailure) : ISdkOutcome<AppErrorIssueDetailOutcome>
{
    static AppErrorIssueDetailOutcome ISdkOutcome<AppErrorIssueDetailOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppErrorIssueSummaryOutcome(AppErrorIssueSummary, ApiFailure) : ISdkOutcome<AppErrorIssueSummaryOutcome>
{
    static AppErrorIssueSummaryOutcome ISdkOutcome<AppErrorIssueSummaryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppErrorIssueNoteOutcome(AppErrorIssueNote, ApiFailure) : ISdkOutcome<AppErrorIssueNoteOutcome>
{
    static AppErrorIssueNoteOutcome ISdkOutcome<AppErrorIssueNoteOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union BulkAppErrorIssuesOutcome(BulkAppErrorIssuesResponse, ApiFailure) : ISdkOutcome<BulkAppErrorIssuesOutcome>
{
    static BulkAppErrorIssuesOutcome ISdkOutcome<BulkAppErrorIssuesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeletedAppErrorIssueOutcome(DeletedAppErrorIssueResponse, ApiFailure) : ISdkOutcome<DeletedAppErrorIssueOutcome>
{
    static DeletedAppErrorIssueOutcome ISdkOutcome<DeletedAppErrorIssueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppErrorAlertRuleOutcome(AppErrorAlertRuleResponse, ApiFailure) : ISdkOutcome<AppErrorAlertRuleOutcome>
{
    static AppErrorAlertRuleOutcome ISdkOutcome<AppErrorAlertRuleOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAnalyticsOutcome(AppAnalyticsResponse, ApiFailure) : ISdkOutcome<AppAnalyticsOutcome>
{
    static AppAnalyticsOutcome ISdkOutcome<AppAnalyticsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAnalyticsFunnelOutcome(AppAnalyticsFunnelResponse, ApiFailure) : ISdkOutcome<AppAnalyticsFunnelOutcome>
{
    static AppAnalyticsFunnelOutcome ISdkOutcome<AppAnalyticsFunnelOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppTraceListOutcome(AppTraceListResponse, ApiFailure) : ISdkOutcome<AppTraceListOutcome>
{
    static AppTraceListOutcome ISdkOutcome<AppTraceListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppTraceWaterfallOutcome(AppTraceWaterfallResponse, ApiFailure) : ISdkOutcome<AppTraceWaterfallOutcome>
{
    static AppTraceWaterfallOutcome ISdkOutcome<AppTraceWaterfallOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppCustomMetricsOutcome(AppCustomMetricsResponse, ApiFailure) : ISdkOutcome<AppCustomMetricsOutcome>
{
    static AppCustomMetricsOutcome ISdkOutcome<AppCustomMetricsOutcome>.FromFailure(ApiFailure failure) => failure;
}
