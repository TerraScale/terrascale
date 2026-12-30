using System.Globalization;
using System.Security.Cryptography;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed record AppTraceConfig(
    string DatabasePath,
    string Node,
    string Region,
    byte[] SamplingKey,
    TimeSpan FlushInterval,
    TimeSpan PruneInterval,
    TimeSpan Retention,
    long SlowThresholdUs,
    int SampleRateBps,
    int MaxTracesPerApp,
    int MaxTracesTotal,
    long MaxBytesTotal,
    int MaxQueueCapacity,
    int MaxSpansPerTrace)
{
    public const string DatabaseFileName = "_app_traces.db";
    public const int DefaultFlushIntervalSeconds = 2;
    public const int DefaultPruneIntervalMinutes = 15;
    public const int DefaultRetentionDays = 7;
    public const long DefaultSlowThresholdUs = 1_000_000;
    public const int DefaultSampleRateBps = 100;
    public const int DefaultMaxTracesPerApp = 5_000;
    public const int DefaultMaxTracesTotal = 50_000;
    public const long DefaultMaxBytesTotal = 256L * 1024 * 1024;
    public const int DefaultMaxQueueCapacity = 4_096;
    public const int DefaultMaxSpansPerTrace = 200;
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    public static AppTraceConfig FromEnvironment(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var flushSeconds = ReadInt("TS_APP_TRACES_FLUSH_INTERVAL_SECONDS", DefaultFlushIntervalSeconds, 1, 60);
        var maxPerApp = ReadInt("TS_APP_TRACES_MAX_PER_APP", DefaultMaxTracesPerApp, 64, 100_000);
        var maxTotal = ReadInt("TS_APP_TRACES_MAX_TOTAL", DefaultMaxTracesTotal, 128, 500_000);
        var sampleBps = ReadInt("TS_APP_TRACES_SAMPLE_BPS", DefaultSampleRateBps, 0, 10_000);
        var samplingKey = HMACSHA256.HashData(server.MasterKey, "terrascale:app-trace-sample:v1"u8);
        return new AppTraceConfig(
            Path.Combine(server.DataDirectory, DatabaseFileName),
            server.Node,
            server.Region,
            samplingKey,
            TimeSpan.FromSeconds(flushSeconds),
            TimeSpan.FromMinutes(DefaultPruneIntervalMinutes),
            TimeSpan.FromDays(DefaultRetentionDays),
            DefaultSlowThresholdUs,
            sampleBps,
            maxPerApp,
            maxTotal,
            DefaultMaxBytesTotal,
            DefaultMaxQueueCapacity,
            DefaultMaxSpansPerTrace);
    }

    private static int ReadInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;
    }
}

internal static class AppTraceSampleReasons
{
    public const string Error = "error";
    public const string Slow = "slow";
    public const string Sample = "sample";
}

internal sealed record AppTraceSession(
    AppTrace Trace,
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    DateTimeOffset StartedAt,
    bool ProbabilisticSample,
    string? TenantId = null);

internal sealed record AppTraceCompletion(
    AppTraceSession Session,
    AppKey Key,
    string Version,
    AppTrigger Trigger,
    string Method,
    string Path,
    int Status,
    TimeSpan Duration,
    string? ErrorCode = null,
    string? TenantId = null);

internal readonly record struct AppTraceKept(string TraceId, string SpanId, string Reason);
internal readonly record struct AppTraceDropped(string TraceId, string SpanId, bool QueueFull);
internal readonly union AppTraceDecision(AppTraceKept, AppTraceDropped);

internal sealed record StoredTraceSpan(
    string Service,
    string Operation,
    long StartUs,
    long DurationUs,
    string Outcome,
    string? Parent = null,
    IReadOnlyDictionary<string, string>? Attributes = null);

internal sealed record StoredTraceSegment(
    string SpanId,
    string TraceId,
    string? ParentSpanId,
    string ProjectId,
    string App,
    string Version,
    string Trigger,
    string Method,
    string Route,
    int Status,
    string? ErrorCode,
    string SampleReason,
    long StartedAtMs,
    long DurationUs,
    int DroppedSpans,
    IReadOnlyList<StoredTraceSpan> Spans,
    string Node,
    string Region,
    int ApproxBytes,
    string? TenantId);

internal enum AppTraceStatusFilterKind : byte
{
    Any = 0,
    Ok = 1,
    Error = 2,
    Class2xx = 3,
    Class4xx = 4,
    Class5xx = 5,
    Exact = 6,
}

internal readonly record struct AppTraceStatusFilter(AppTraceStatusFilterKind Kind, int ExactStatus = 0)
{
    public static AppTraceStatusFilter Any => new(AppTraceStatusFilterKind.Any);

    public bool Matches(int status, string? errorCode) => Kind switch
    {
        AppTraceStatusFilterKind.Any => true,
        AppTraceStatusFilterKind.Ok => status < 400 && string.IsNullOrEmpty(errorCode),
        AppTraceStatusFilterKind.Error => status >= 500 || !string.IsNullOrEmpty(errorCode),
        AppTraceStatusFilterKind.Class2xx => status is >= 200 and < 300,
        AppTraceStatusFilterKind.Class4xx => status is >= 400 and < 500,
        AppTraceStatusFilterKind.Class5xx => status >= 500,
        AppTraceStatusFilterKind.Exact => status == ExactStatus,
        _ => true,
    };

    public static bool TryParse(string? raw, out AppTraceStatusFilter filter)
    {
        filter = Any;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var value = raw.Trim().ToLowerInvariant();
        if (value == "ok")
        {
            filter = new AppTraceStatusFilter(AppTraceStatusFilterKind.Ok);
            return true;
        }

        if (value == "error")
        {
            filter = new AppTraceStatusFilter(AppTraceStatusFilterKind.Error);
            return true;
        }

        if (value == "2xx")
        {
            filter = new AppTraceStatusFilter(AppTraceStatusFilterKind.Class2xx);
            return true;
        }

        if (value == "4xx")
        {
            filter = new AppTraceStatusFilter(AppTraceStatusFilterKind.Class4xx);
            return true;
        }

        if (value == "5xx")
        {
            filter = new AppTraceStatusFilter(AppTraceStatusFilterKind.Class5xx);
            return true;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            && code is >= 100 and <= 599)
        {
            filter = new AppTraceStatusFilter(AppTraceStatusFilterKind.Exact, code);
            return true;
        }

        return false;
    }

    public string? ToQueryToken() => Kind switch
    {
        AppTraceStatusFilterKind.Any => null,
        AppTraceStatusFilterKind.Ok => "ok",
        AppTraceStatusFilterKind.Error => "error",
        AppTraceStatusFilterKind.Class2xx => "2xx",
        AppTraceStatusFilterKind.Class4xx => "4xx",
        AppTraceStatusFilterKind.Class5xx => "5xx",
        AppTraceStatusFilterKind.Exact => ExactStatus.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };
}

internal enum AppTraceSort : byte
{
    Recent = 0,
    Slowest = 1,
}

internal sealed record AppTraceListQuery(
    string Range,
    long FromMs,
    long ToMs,
    string? Route,
    bool RoutePrefix,
    AppTraceStatusFilter Status,
    long? MinDurationUs,
    long? MaxDurationUs,
    AppTraceSort Sort,
    int Limit,
    string? TenantId)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public bool Matches(AppTraceSummary summary)
    {
        var startedMs = summary.StartedAt.ToUnixTimeMilliseconds();
        if (startedMs < FromMs || startedMs > ToMs)
        {
            return false;
        }

        if ((TenantId is not null && TenantId != summary.TenantId) || !MatchesRoute(summary.Route))
        {
            return false;
        }

        if (!Status.Matches(summary.Status, summary.ErrorCode))
        {
            return false;
        }

        var durationUs = (long)Math.Round(summary.DurationMs * 1000.0, MidpointRounding.AwayFromZero);
        if (MinDurationUs is { } min && durationUs < min)
        {
            return false;
        }

        if (MaxDurationUs is { } max && durationUs > max)
        {
            return false;
        }

        return true;
    }

    public bool MatchesSegment(StoredTraceSegment segment)
    {
        if (segment.StartedAtMs < FromMs || segment.StartedAtMs > ToMs)
        {
            return false;
        }

        if ((TenantId is not null && TenantId != segment.TenantId) || !MatchesRoute(segment.Route))
        {
            return false;
        }

        if (!Status.Matches(segment.Status, segment.ErrorCode))
        {
            return false;
        }

        if (MinDurationUs is { } min && segment.DurationUs < min)
        {
            return false;
        }

        if (MaxDurationUs is { } max && segment.DurationUs > max)
        {
            return false;
        }

        return true;
    }

    private bool MatchesRoute(string route)
    {
        if (string.IsNullOrEmpty(Route))
        {
            return true;
        }

        return RoutePrefix
            ? route.StartsWith(Route, StringComparison.Ordinal)
            : string.Equals(route, Route, StringComparison.Ordinal);
    }
}

internal sealed record AppTraceSummary(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string App,
    string Version,
    string Trigger,
    string Method,
    string Route,
    int Status,
    string? ErrorCode,
    string SampleReason,
    DateTimeOffset StartedAt,
    double DurationMs,
    int SpanCount,
    int DroppedSpans,
    string Node,
    string Region,
    string? TenantId);

internal sealed record AppTraceSpanView(
    string Id,
    string ParentId,
    string Service,
    string Operation,
    double StartMs,
    double OffsetMs,
    double DurationMs,
    string Outcome,
    int Depth,
    IReadOnlyDictionary<string, string>? Attributes = null);

internal sealed record AppTraceSegmentView(
    string SpanId,
    string? ParentSpanId,
    string App,
    string Version,
    string Trigger,
    string Method,
    string Route,
    int Status,
    string? ErrorCode,
    string SampleReason,
    DateTimeOffset StartedAt,
    double OffsetMs,
    double DurationMs,
    string Node,
    string Region,
    int DroppedSpans,
    IReadOnlyList<AppTraceSpanView> Spans,
    string? TenantId);

internal sealed record AppTraceWaterfallRow(
    string Id,
    string? ParentId,
    string Kind,
    string App,
    string Version,
    string Trigger,
    string Service,
    string Operation,
    double OffsetMs,
    double DurationMs,
    string Outcome,
    int Depth,
    string Node,
    string Region,
    IReadOnlyDictionary<string, string>? Attributes = null);

internal sealed record AppTraceNodeCoverage(string Node, string Region);
internal sealed record AppTraceMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);
internal sealed record AppTraceCoverage(
    bool Complete,
    IReadOnlyList<AppTraceNodeCoverage> Nodes,
    IReadOnlyList<AppTraceMissingNode> Missing);

internal sealed record AppTraceListResponse(
    string ProjectId,
    string App,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<AppTraceSummary> Items,
    AppTraceCoverage Coverage);

internal sealed record AppTraceWaterfallResponse(
    string ProjectId,
    string App,
    string TraceId,
    DateTimeOffset StartedAt,
    double DurationMs,
    int Status,
    string? ErrorCode,
    string SampleReason,
    int SpanCount,
    int DroppedSpans,
    IReadOnlyList<AppTraceSegmentView> Segments,
    IReadOnlyList<AppTraceWaterfallRow> Waterfall,
    AppTraceCoverage Coverage);

internal sealed record AppTracePartialListResponse(
    string Node,
    string Region,
    IReadOnlyList<AppTraceSummary> Items);

internal sealed record AppTracePartialGetResponse(
    string Node,
    string Region,
    IReadOnlyList<StoredTraceSegment> Segments);

internal sealed record AppTraceFlushed(int Written, int Removed);
internal sealed record AppTraceStorageFailure(string Message);
internal sealed record AppTraceInvalidQuery(string Code, string Message);
internal sealed record AppTraceNotFound(string Message);
internal sealed record AppTracePeerReady(string Node);
internal sealed record AppTracePeerUnreachable(string Node, string Reason, long StartedTimestamp);
internal sealed record AppTracePeerRejected(string Node, int StatusCode, string Reason, long StartedTimestamp);
internal sealed record AppTraceLocalList(IReadOnlyList<AppTraceSummary> Items);
internal sealed record AppTraceLocalGet(IReadOnlyList<StoredTraceSegment> Segments);

internal readonly union AppTraceFlushOutcome(AppTraceFlushed, AppTraceStorageFailure);
internal readonly union AppTraceLocalListOutcome(AppTraceLocalList, AppTraceStorageFailure);
internal readonly union AppTraceLocalGetOutcome(AppTraceLocalGet, AppTraceStorageFailure);
internal readonly union AppTracePeerListOutcome(AppTracePartialListResponse, AppTracePeerUnreachable, AppTracePeerRejected);
internal readonly union AppTracePeerGetOutcome(AppTracePartialGetResponse, AppTracePeerUnreachable, AppTracePeerRejected);
internal readonly union AppTraceProbeOutcome(AppTracePeerReady, AppTracePeerUnreachable, AppTracePeerRejected);
internal readonly union AppTraceListQueryOutcome(AppTraceListResponse, AppTraceInvalidQuery, AppTraceStorageFailure);
internal readonly union AppTraceGetQueryOutcome(AppTraceWaterfallResponse, AppTraceNotFound, AppTraceInvalidQuery, AppTraceStorageFailure);
