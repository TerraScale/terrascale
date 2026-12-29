namespace TerraScale;

public readonly record struct AnalyticsRange(string Value)
{
    public static AnalyticsRange LastHour { get; } = new("1h");

    public static AnalyticsRange LastDay { get; } = new("24h");

    public static AnalyticsRange LastWeek { get; } = new("7d");

    public static AnalyticsRange LastMonth { get; } = new("30d");

    public override string ToString() => Value;
}

public sealed record LatencySummary(double P50, double P95, double P99, double Avg)
{
    public double? MaxMs { get; init; }

    public long? Samples { get; init; }
}

public sealed record AnalyticsTotals(
    long Requests,
    long Status2xx,
    long Status4xx,
    long Status5xx,
    double ErrorRate,
    long BytesIn,
    long BytesOut,
    LatencySummary LatencyMs)
{
    public long? ClientClosed { get; init; }
}

public sealed record AnalyticsBucket(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors,
    long BytesIn,
    long BytesOut,
    double P50Ms,
    double P95Ms,
    double P99Ms)
{
    public long? Status2xx { get; init; }

    public long? Status4xx { get; init; }

    public long? Status5xx { get; init; }

    public long? ClientClosed { get; init; }

    public long? LatencySamples { get; init; }

    public MessagingTraffic? Messaging { get; init; }
}

public sealed record MessagingTraffic(long QueueRequests, long RealtimeRequests, long Errors, long BytesOut);

public sealed record AnalyticsEndpointStat(
    string EndpointGroup,
    long Requests,
    long Errors,
    double P95Ms,
    long BytesOut)
{
    public long? LatencySamples { get; init; }

    public double? AvgMs { get; init; }
}

public sealed record AnalyticsRouteStat(
    string Kind,
    string Name,
    string? Method,
    string? Route,
    string? Area,
    string EndpointGroup,
    long Requests,
    long Errors,
    double P95Ms,
    double AvgMs,
    long LatencySamples,
    long BytesOut)
{
    public const string RouteKind = "route";

    public const string UnknownAddressKind = "unknown_address";

    public const string UnsupportedMethodKind = "unsupported_method";

    public const string NotRecordedKind = "not_recorded";

    public const string RetiredKind = "retired";

    public const string SummarizedKind = "summarized";

    public DateTimeOffset? RecordedFrom { get; init; }
}

public sealed record AnalyticsStorage(long HotDbBytes, long ColdDbBytes, long BlobBytes, long TotalBytes);

public sealed record AnalyticsNodeCoverage(string Node, string Region);

public sealed record AnalyticsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

public sealed record AnalyticsCoverage(
    bool Complete,
    IReadOnlyList<AnalyticsNodeCoverage> Nodes,
    IReadOnlyList<AnalyticsMissingNode> Missing);

public sealed record ProjectAnalytics(
    string ProjectId,
    string Range,
    string? Database,
    AnalyticsTotals Totals,
    IReadOnlyList<AnalyticsBucket> Series,
    IReadOnlyList<AnalyticsEndpointStat> Endpoints,
    AnalyticsStorage Storage)
{
    public AnalyticsCoverage? Coverage { get; init; }

    public IReadOnlyList<AnalyticsRouteStat>? Routes { get; init; }
}

public sealed record MetricsSummary(
    string ProjectId,
    string Range,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    long BytesIn,
    long BytesOut,
    long HotDbBytes,
    long ColdDbBytes,
    long BlobBytes)
{
    public AnalyticsCoverage? Coverage { get; init; }

    public long? ClientClosed { get; init; }

    public long? LatencySamples { get; init; }
}
