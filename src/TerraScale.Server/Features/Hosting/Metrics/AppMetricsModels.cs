using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed record AppMetricsConfig(
    string DatabasePath,
    string Node,
    string Region,
    TimeSpan FlushInterval,
    TimeSpan MinuteRetention,
    TimeSpan HourRetention,
    TimeSpan PruneInterval,
    TimeSpan AlertInterval,
    int MaxInflightBuckets,
    int MaxTrackedReleasesPerApp,
    int MaxReleasesInResponse)
{
    public const string DatabaseFileName = "_app_metrics.db";
    public const int DefaultFlushIntervalSeconds = 15;
    public const int DefaultMinuteRetentionHours = 24;
    public const int DefaultHourRetentionDays = 90;
    public const int DefaultPruneIntervalMinutes = 60;
    public const int DefaultAlertIntervalSeconds = 60;
    public const int DefaultMaxInflightBuckets = 50_000;
    public const int DefaultMaxTrackedReleasesPerApp = 32;
    public const int DefaultMaxReleasesInResponse = 24;
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    public static AppMetricsConfig FromEnvironment(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var flushSeconds = ReadInt("TS_APP_METRICS_FLUSH_INTERVAL_SECONDS", DefaultFlushIntervalSeconds, 1, 300);
        var maxBuckets = ReadInt("TS_APP_METRICS_MAX_INFLIGHT_BUCKETS", DefaultMaxInflightBuckets, 64, 500_000);
        var alertSeconds = ReadInt("TS_APP_ALERT_INTERVAL_SECONDS", DefaultAlertIntervalSeconds, 10, 600);
        return new AppMetricsConfig(
            Path.Combine(server.DataDirectory, DatabaseFileName),
            server.Node,
            server.Region,
            TimeSpan.FromSeconds(flushSeconds),
            TimeSpan.FromHours(DefaultMinuteRetentionHours),
            TimeSpan.FromDays(DefaultHourRetentionDays),
            TimeSpan.FromMinutes(DefaultPruneIntervalMinutes),
            TimeSpan.FromSeconds(alertSeconds),
            maxBuckets,
            DefaultMaxTrackedReleasesPerApp,
            DefaultMaxReleasesInResponse);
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

internal enum AppErrorKind : byte
{
    None = 0,
    Client = 1,
    Server = 2,
    Timeout = 3,
    Limit = 4,
    Fault = 5,
    Other = 6,
}

internal static class AppErrorClassifier
{
    public static AppErrorKind Classify(int status, string? errorCode)
    {
        if (errorCode is null)
        {
            if ((uint)status < 400)
            {
                return AppErrorKind.None;
            }

            if (status == StatusCodes.Status504GatewayTimeout)
            {
                return AppErrorKind.Timeout;
            }

            if (status == StatusCodes.Status429TooManyRequests)
            {
                return AppErrorKind.Limit;
            }

            return status < 500 ? AppErrorKind.Client : AppErrorKind.Server;
        }

        if (errorCode.Length > 0)
        {
            if (string.Equals(errorCode, "timeout", StringComparison.OrdinalIgnoreCase))
            {
                return AppErrorKind.Timeout;
            }

            if (string.Equals(errorCode, "limit_exceeded", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "quota_exceeded", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "app_busy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "rate_limited", StringComparison.OrdinalIgnoreCase))
            {
                return AppErrorKind.Limit;
            }

            if (string.Equals(errorCode, "app_failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "trap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "oom", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "internal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "fault", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "module_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "invalid_output", StringComparison.OrdinalIgnoreCase))
            {
                return AppErrorKind.Fault;
            }
        }

        if (status == StatusCodes.Status504GatewayTimeout)
        {
            return AppErrorKind.Timeout;
        }

        if (status == StatusCodes.Status429TooManyRequests)
        {
            return AppErrorKind.Limit;
        }

        if (status is >= 400 and < 500)
        {
            return AppErrorKind.Client;
        }

        if (status >= 500)
        {
            return AppErrorKind.Server;
        }

        return errorCode.Length > 0 ? AppErrorKind.Other : AppErrorKind.None;
    }
}

internal readonly record struct AppMetricKey(long MinuteEpoch, string ProjectId, string App, string Version);

internal readonly record struct AppReleaseKey(string ProjectId, string App, string Version);

internal readonly record struct AppMetricsInvalidRange(string Range, string Message);

internal readonly record struct AppMetricsStorageFailure(string Message);

internal readonly record struct AppMetricsFlushed(int Buckets, long Requests);

internal readonly union AppMetricsWindowOutcome(AppMetricsWindow, AppMetricsInvalidRange);

internal readonly union AppMetricsFlushOutcome(AppMetricsFlushed, AppMetricsStorageFailure);

internal readonly record struct AppMetricsWindow(
    string Range,
    string Table,
    long StartEpoch,
    long EndEpoch,
    long StepSeconds)
{
    public const string MinuteTable = "app_metrics_1m";
    public const string HourTable = "app_metrics_1h";
    public const long MinuteStep = 60;
    public const long HourStep = 3600;
    public const long DayStep = 86400;

    public static AppMetricsWindowOutcome Resolve(string? range, DateTimeOffset now)
    {
        var epoch = now.ToUnixTimeSeconds();
        var normalized = string.IsNullOrWhiteSpace(range) ? "1h" : range.Trim().ToLowerInvariant();
        return normalized switch
        {
            "1h" => Build(normalized, MinuteTable, epoch, MinuteStep, 60),
            "6h" => Build(normalized, MinuteTable, epoch, 300, 72),
            "24h" => Build(normalized, HourTable, epoch, HourStep, 24),
            "7d" => Build(normalized, HourTable, epoch, HourStep, 168),
            "30d" => Build(normalized, HourTable, epoch, DayStep, 30),
            "90d" => Build(normalized, HourTable, epoch, DayStep, 90),
            var other => new AppMetricsInvalidRange(other, "range must be one of 1h, 6h, 24h, 7d, 30d, 90d."),
        };
    }

    public long Floor(long epoch) => Floor(epoch, StepSeconds);

    public static long Floor(long epoch, long step) => epoch - (((epoch % step) + step) % step);

    private static AppMetricsWindow Build(string range, string table, long epoch, long step, int points)
    {
        var end = Floor(epoch, step) + step;
        return new AppMetricsWindow(range, table, end - (step * points), end, step);
    }
}

internal sealed class AppMetricTotals
{
    public long Requests { get; set; }
    public long ErrorsClient { get; set; }
    public long ErrorsServer { get; set; }
    public long ErrorsTimeout { get; set; }
    public long ErrorsLimit { get; set; }
    public long ErrorsFault { get; set; }
    public long ErrorsOther { get; set; }
    public long DurationSumUs { get; set; }
    public long MaxDurationUs { get; set; }
    public long ProcessorUs { get; set; }
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public long PeakActiveStreams { get; set; }
    public long PeakActiveSockets { get; set; }
    public long BackgroundRuns { get; set; }
    public long BackgroundFailures { get; set; }
    public long DeadLetters { get; set; }
    public long[] Histogram { get; } = new long[AppDurationHistogram.BucketCount];

    public long Errors => ErrorsClient + ErrorsServer + ErrorsTimeout + ErrorsLimit + ErrorsFault + ErrorsOther;

    public bool IsEmpty =>
        Requests == 0
        && Errors == 0
        && DurationSumUs == 0
        && ProcessorUs == 0
        && BytesIn == 0
        && BytesOut == 0
        && PeakActiveStreams == 0
        && PeakActiveSockets == 0
        && BackgroundRuns == 0
        && BackgroundFailures == 0
        && DeadLetters == 0
        && HistogramEmpty();

    public void Add(AppMetricTotals other, bool sumPeaks = true)
    {
        ArgumentNullException.ThrowIfNull(other);
        Requests += other.Requests;
        ErrorsClient += other.ErrorsClient;
        ErrorsServer += other.ErrorsServer;
        ErrorsTimeout += other.ErrorsTimeout;
        ErrorsLimit += other.ErrorsLimit;
        ErrorsFault += other.ErrorsFault;
        ErrorsOther += other.ErrorsOther;
        DurationSumUs += other.DurationSumUs;
        if (other.MaxDurationUs > MaxDurationUs)
        {
            MaxDurationUs = other.MaxDurationUs;
        }

        ProcessorUs += other.ProcessorUs;
        BytesIn += other.BytesIn;
        BytesOut += other.BytesOut;
        if (sumPeaks)
        {
            PeakActiveStreams += other.PeakActiveStreams;
            PeakActiveSockets += other.PeakActiveSockets;
        }
        else
        {
            if (other.PeakActiveStreams > PeakActiveStreams)
            {
                PeakActiveStreams = other.PeakActiveStreams;
            }

            if (other.PeakActiveSockets > PeakActiveSockets)
            {
                PeakActiveSockets = other.PeakActiveSockets;
            }
        }

        BackgroundRuns += other.BackgroundRuns;
        BackgroundFailures += other.BackgroundFailures;
        DeadLetters += other.DeadLetters;
        for (var i = 0; i < Histogram.Length; i++)
        {
            Histogram[i] += other.Histogram[i];
        }
    }

    public AppMetricPartialBucket ToPartialBucket(long bucketEpoch) => new(
        bucketEpoch,
        Requests,
        ErrorsClient,
        ErrorsServer,
        ErrorsTimeout,
        ErrorsLimit,
        ErrorsFault,
        ErrorsOther,
        DurationSumUs,
        MaxDurationUs,
        ProcessorUs,
        BytesIn,
        BytesOut,
        PeakActiveStreams,
        PeakActiveSockets,
        BackgroundRuns,
        BackgroundFailures,
        DeadLetters,
        AppDurationHistogram.ToPairs(Histogram));

    public static AppMetricTotals FromPartialBucket(AppMetricPartialBucket bucket)
    {
        var totals = new AppMetricTotals
        {
            Requests = bucket.Requests,
            ErrorsClient = bucket.ErrorsClient,
            ErrorsServer = bucket.ErrorsServer,
            ErrorsTimeout = bucket.ErrorsTimeout,
            ErrorsLimit = bucket.ErrorsLimit,
            ErrorsFault = bucket.ErrorsFault,
            ErrorsOther = bucket.ErrorsOther,
            DurationSumUs = bucket.DurationSumUs,
            MaxDurationUs = bucket.MaxDurationUs,
            ProcessorUs = bucket.ProcessorUs,
            BytesIn = bucket.BytesIn,
            BytesOut = bucket.BytesOut,
            PeakActiveStreams = bucket.PeakActiveStreams,
            PeakActiveSockets = bucket.PeakActiveSockets,
            BackgroundRuns = bucket.BackgroundRuns,
            BackgroundFailures = bucket.BackgroundFailures,
            DeadLetters = bucket.DeadLetters,
        };
        if (bucket.HistogramPairs is { Length: > 0 } pairs)
        {
            AppDurationHistogram.AddPairsInto(pairs, totals.Histogram);
        }

        return totals;
    }

    public AppMetricsTotals ToApiTotals(long activeStreams, long activeSockets)
    {
        var duration = AppDurationHistogram.Compute(Histogram, DurationSumUs, MaxDurationUs);
        var errors = Errors;
        var errorRate = Requests > 0 ? Math.Round((double)errors / Requests, 6, MidpointRounding.AwayFromZero) : 0;
        return new AppMetricsTotals(
            Requests,
            errors,
            new AppMetricsErrorCounts(ErrorsClient, ErrorsServer, ErrorsTimeout, ErrorsLimit, ErrorsFault, ErrorsOther),
            errorRate,
            new AppMetricsDuration(duration.P50Ms, duration.P95Ms, duration.P99Ms, duration.AvgMs, duration.MaxMs, duration.Samples),
            AppDurationHistogram.Round(ProcessorUs / 1000.0),
            BytesIn,
            BytesOut,
            activeStreams,
            activeSockets,
            PeakActiveStreams,
            PeakActiveSockets,
            BackgroundRuns,
            BackgroundFailures,
            DeadLetters);
    }

    public AppMetricsPoint ToApiPoint(long bucketEpoch)
    {
        var duration = AppDurationHistogram.Compute(Histogram, DurationSumUs, MaxDurationUs);
        var errors = Errors;
        var errorRate = Requests > 0 ? Math.Round((double)errors / Requests, 6, MidpointRounding.AwayFromZero) : 0;
        return new AppMetricsPoint(
            DateTimeOffset.FromUnixTimeSeconds(bucketEpoch),
            Requests,
            errors,
            new AppMetricsErrorCounts(ErrorsClient, ErrorsServer, ErrorsTimeout, ErrorsLimit, ErrorsFault, ErrorsOther),
            errorRate,
            duration.P50Ms,
            duration.P95Ms,
            duration.P99Ms,
            duration.AvgMs,
            duration.MaxMs,
            duration.Samples,
            AppDurationHistogram.Round(ProcessorUs / 1000.0),
            BytesIn,
            BytesOut,
            PeakActiveStreams,
            PeakActiveSockets,
            BackgroundRuns,
            BackgroundFailures,
            DeadLetters);
    }

    private bool HistogramEmpty()
    {
        for (var i = 0; i < Histogram.Length; i++)
        {
            if (Histogram[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}

internal readonly record struct AppMetricDelta(AppMetricKey Key, AppMetricTotals Totals);

internal sealed record AppMetricsErrorCounts(long Client, long Server, long Timeout, long Limit, long Fault, long Other);

internal sealed record AppMetricsDuration(double P50, double P95, double P99, double Avg, double Max, long Samples);

internal sealed record AppMetricsTotals(
    long Requests,
    long Errors,
    AppMetricsErrorCounts ErrorsByKind,
    double ErrorRate,
    AppMetricsDuration DurationMs,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long ActiveStreams,
    long ActiveSockets,
    long PeakActiveStreams,
    long PeakActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters);

internal sealed record AppMetricsPoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors,
    AppMetricsErrorCounts ErrorsByKind,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double AvgMs,
    double MaxMs,
    long LatencySamples,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long PeakActiveStreams,
    long PeakActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters);

internal sealed record AppReleaseMetrics(
    string Version,
    AppMetricsTotals Totals,
    IReadOnlyList<AppMetricsPoint> Series);

internal sealed record AppMetricsNodeCoverage(string Node, string Region);

internal sealed record AppMetricsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

internal sealed record AppMetricsCoverage(
    bool Complete,
    IReadOnlyList<AppMetricsNodeCoverage> Nodes,
    IReadOnlyList<AppMetricsMissingNode> Missing);

internal sealed record AppMetricsResponse(
    string ProjectId,
    string App,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    long StepSeconds,
    AppMetricsTotals Totals,
    IReadOnlyList<AppMetricsPoint> Series,
    IReadOnlyList<AppReleaseMetrics> ByRelease,
    AppMetricsCoverage Coverage)
{
    public IReadOnlyList<AppInstanceNodeMetrics> InstanceNodes { get; init; } = [];
}

internal sealed record AppMetricPartialBucket(
    long Bucket,
    long Requests,
    long ErrorsClient,
    long ErrorsServer,
    long ErrorsTimeout,
    long ErrorsLimit,
    long ErrorsFault,
    long ErrorsOther,
    long DurationSumUs,
    long MaxDurationUs,
    long ProcessorUs,
    long BytesIn,
    long BytesOut,
    long PeakActiveStreams,
    long PeakActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters,
    long[] HistogramPairs);

internal sealed record AppMetricsPartialRelease(
    string Version,
    long ActiveStreams,
    long ActiveSockets,
    IReadOnlyList<AppMetricPartialBucket> Buckets);

internal sealed record AppMetricsPartialResponse(
    string Node,
    string Region,
    long ActiveStreams,
    long ActiveSockets,
    IReadOnlyList<AppMetricsPartialRelease> Releases)
{
    public AppInstanceNodeMetrics? Instances { get; init; }
}

internal sealed record AppMetricsPeerUnreachable(string Node, string Reason, long StartedTimestamp);

internal sealed record AppMetricsPeerRejected(string Node, int StatusCode, string Reason, long StartedTimestamp);

internal readonly union AppMetricsPartialOutcome(AppMetricsPartialResponse, AppMetricsPeerUnreachable, AppMetricsPeerRejected);

internal readonly record struct AppMetricsPeerReady(string Node);

internal readonly union AppMetricsProbeOutcome(AppMetricsPeerReady, AppMetricsPeerUnreachable, AppMetricsPeerRejected);

internal readonly union AppMetricsQueryOutcome(AppMetricsResponse, AppMetricsInvalidRange, AppMetricsStorageFailure);

internal sealed class AppMetricsLocalData
{
    public AppInstanceNodeMetrics? Instances { get; init; }
    public Dictionary<string, Dictionary<long, AppMetricTotals>> ByRelease { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (long Streams, long Sockets)> Gauges { get; } = new(StringComparer.Ordinal);
    public long ActiveStreams { get; set; }
    public long ActiveSockets { get; set; }

    public void Add(string version, long bucketEpoch, AppMetricTotals values, bool sumPeaks = true)
    {
        if (!ByRelease.TryGetValue(version, out var series))
        {
            ByRelease[version] = series = [];
        }

        if (!series.TryGetValue(bucketEpoch, out var target))
        {
            series[bucketEpoch] = target = new AppMetricTotals();
        }

        target.Add(values, sumPeaks);
    }

    public AppMetricsPartialResponse ToPartial(string node, string region)
    {
        var releases = new List<AppMetricsPartialRelease>(Math.Max(ByRelease.Count, Gauges.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (version, series) in ByRelease)
        {
            seen.Add(version);
            var gauge = Gauges.GetValueOrDefault(version);
            var buckets = new List<AppMetricPartialBucket>(series.Count);
            foreach (var (epoch, totals) in series)
            {
                if (!totals.IsEmpty)
                {
                    buckets.Add(totals.ToPartialBucket(epoch));
                }
            }

            releases.Add(new AppMetricsPartialRelease(version, gauge.Streams, gauge.Sockets, buckets));
        }

        foreach (var (version, gauge) in Gauges)
        {
            if (seen.Add(version) && (gauge.Streams > 0 || gauge.Sockets > 0))
            {
                releases.Add(new AppMetricsPartialRelease(version, gauge.Streams, gauge.Sockets, []));
            }
        }

        return new AppMetricsPartialResponse(node, region, ActiveStreams, ActiveSockets, releases) { Instances = Instances };
    }
}

internal readonly union AppMetricsLocalOutcome(AppMetricsLocalData, AppMetricsStorageFailure);

internal sealed record AppTrackedApp(string ProjectId, string App);
