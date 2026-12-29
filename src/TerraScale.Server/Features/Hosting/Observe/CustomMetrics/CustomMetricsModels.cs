using System.Globalization;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal sealed record CustomMetricsConfig(
    string DatabasePath,
    string Node,
    string Region,
    TimeSpan FlushInterval,
    TimeSpan MinuteRetention,
    TimeSpan HourRetention,
    TimeSpan PruneInterval,
    int MaxNamesPerApp,
    int MaxSeriesPerMetric,
    int MaxSeriesPerApp,
    int MaxTagsPerMetric,
    int MaxInflightBuckets)
{
    public const string DatabaseFileName = "_app_custom_metrics.db";
    public const int DefaultFlushIntervalSeconds = 15;
    public const int DefaultMinuteRetentionHours = 24;
    public const int DefaultHourRetentionDays = 90;
    public const int DefaultPruneIntervalMinutes = 60;
    public const int DefaultMaxNamesPerApp = 100;
    public const int DefaultMaxSeriesPerMetric = 200;
    public const int DefaultMaxSeriesPerApp = 1_000;
    public const int DefaultMaxTagsPerMetric = 8;
    public const int DefaultMaxInflightBuckets = 50_000;
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    public static CustomMetricsConfig FromEnvironment(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var flushSeconds = ReadInt("TS_APP_CUSTOM_METRICS_FLUSH_INTERVAL_SECONDS", DefaultFlushIntervalSeconds, 1, 300);
        var maxNames = ReadInt("TS_APP_CUSTOM_METRICS_MAX_NAMES", DefaultMaxNamesPerApp, 1, 10_000);
        var maxSeriesPerMetric = ReadInt("TS_APP_CUSTOM_METRICS_MAX_SERIES_PER_METRIC", DefaultMaxSeriesPerMetric, 1, 10_000);
        var maxSeriesPerApp = ReadInt("TS_APP_CUSTOM_METRICS_MAX_SERIES_PER_APP", DefaultMaxSeriesPerApp, 1, 50_000);
        var maxBuckets = ReadInt("TS_APP_CUSTOM_METRICS_MAX_INFLIGHT_BUCKETS", DefaultMaxInflightBuckets, 64, 500_000);
        return new CustomMetricsConfig(
            Path.Combine(server.DataDirectory, DatabaseFileName),
            server.Node,
            server.Region,
            TimeSpan.FromSeconds(flushSeconds),
            TimeSpan.FromHours(DefaultMinuteRetentionHours),
            TimeSpan.FromDays(DefaultHourRetentionDays),
            TimeSpan.FromMinutes(DefaultPruneIntervalMinutes),
            maxNames,
            maxSeriesPerMetric,
            maxSeriesPerApp,
            DefaultMaxTagsPerMetric,
            maxBuckets);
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

internal enum CustomMetricKind : byte
{
    Count = 0,
    Gauge = 1,
    Distribution = 2,
}

internal static class CustomMetricKindCodec
{
    public static bool TryParse(string? raw, out CustomMetricKind kind)
    {
        kind = CustomMetricKind.Count;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "count", StringComparison.OrdinalIgnoreCase))
        {
            kind = CustomMetricKind.Count;
            return true;
        }

        if (string.Equals(trimmed, "gauge", StringComparison.OrdinalIgnoreCase))
        {
            kind = CustomMetricKind.Gauge;
            return true;
        }

        if (string.Equals(trimmed, "distribution", StringComparison.OrdinalIgnoreCase))
        {
            kind = CustomMetricKind.Distribution;
            return true;
        }

        return false;
    }

    public static string ToWire(CustomMetricKind kind) => kind switch
    {
        CustomMetricKind.Count => "count",
        CustomMetricKind.Gauge => "gauge",
        CustomMetricKind.Distribution => "distribution",
        _ => "count",
    };
}

internal static class CustomMetricValidation
{
    public static bool IsSafeSample(double value) => Math.Abs(value) <= 1e288;

    public static double Saturate(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, -double.MaxValue, double.MaxValue);

    public const int MaxNameLength = 64;
    public const int MaxTagKeyLength = 32;
    public const int MaxTagValueLength = 64;

    public static bool TryNormalizeName(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > MaxNameLength)
        {
            return false;
        }

        Span<char> buf = stackalloc char[trimmed.Length];
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = char.ToLowerInvariant(trimmed[i]);
            if (i == 0)
            {
                if (!char.IsAsciiLetterLower(c))
                {
                    return false;
                }
            }
            else if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('_' or '.' or ':' or '-'))
            {
                return false;
            }

            buf[i] = c;
        }

        normalized = new string(buf);
        return true;
    }

    public static bool IsValidTagKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxTagKeyLength)
        {
            return false;
        }

        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static string CanonicalizeTags(
        IReadOnlyDictionary<string, string>? tags,
        int maxTags,
        out Dictionary<string, string> normalized)
    {
        normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        if (tags is null || tags.Count == 0)
        {
            return string.Empty;
        }

        var keys = new List<string>(Math.Min(tags.Count, maxTags));
        foreach (var (rawKey, rawValue) in tags)
        {
            if (keys.Count >= maxTags)
            {
                break;
            }

            var key = rawKey?.Trim();
            if (!IsValidTagKey(key))
            {
                continue;
            }

            var value = AppLogScrubber.IsSecretFieldName(key!)
                ? AppLogScrubber.Redacted
                : AppLogScrubber.EscapeAndTruncateUtf8(
                    AppLogScrubber.ScrubText(rawValue ?? string.Empty),
                    MaxTagValueLength);

            if (normalized.TryAdd(key!, value))
            {
                keys.Add(key!);
            }
        }

        if (keys.Count == 0)
        {
            return string.Empty;
        }

        keys.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder(keys.Count * 24);
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('\u001E');
            }

            var k = keys[i];
            sb.Append(k);
            sb.Append('\u001F');
            sb.Append(normalized[k]);
        }

        return sb.ToString();
    }

    public static Dictionary<string, string> DecodeTagsKey(string tagsKey)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(tagsKey))
        {
            return result;
        }

        var start = 0;
        while (start < tagsKey.Length)
        {
            var end = tagsKey.IndexOf('\u001E', start);
            if (end < 0)
            {
                end = tagsKey.Length;
            }

            var sep = tagsKey.IndexOf('\u001F', start, end - start);
            if (sep > start)
            {
                var k = tagsKey[start..sep];
                var v = tagsKey[(sep + 1)..end];
                result[k] = v;
            }

            start = end + 1;
        }

        return result;
    }

    public static bool MatchesTagFilters(
        IReadOnlyDictionary<string, string> tags,
        IReadOnlyList<KeyValuePair<string, string>> filters)
    {
        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if (!tags.TryGetValue(filter.Key, out var actual)
                || !string.Equals(actual, filter.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

internal readonly record struct CustomMetricSeriesKey(string Name, CustomMetricKind Kind, string TagsKey);

internal readonly record struct CustomMetricBucketKey(
    long MinuteEpoch,
    string ProjectId,
    string App,
    string Name,
    CustomMetricKind Kind,
    string TagsKey);

internal sealed record CustomMetricsInvalidRange(string Range, string Message);
internal sealed record CustomMetricsStorageFailure(string Message);
internal sealed record CustomMetricsFlushed(int Buckets, long Samples);

internal readonly union CustomMetricsWindowOutcome(CustomMetricsWindow, CustomMetricsInvalidRange);
internal readonly union CustomMetricsFlushOutcome(CustomMetricsFlushed, CustomMetricsStorageFailure);

internal readonly record struct CustomMetricsWindow(
    string Range,
    string Table,
    long StartEpoch,
    long EndEpoch,
    long StepSeconds)
{
    public const string MinuteTable = "app_custom_metrics_1m";
    public const string HourTable = "app_custom_metrics_1h";
    public const long MinuteStep = 60;
    public const long HourStep = 3600;
    public const long DayStep = 86400;

    public static CustomMetricsWindowOutcome Resolve(string? range, DateTimeOffset now)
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
            var other => new CustomMetricsInvalidRange(other, "range must be one of 1h, 6h, 24h, 7d, 30d, 90d."),
        };
    }

    public long Floor(long epoch) => Floor(epoch, StepSeconds);

    public static long Floor(long epoch, long step) => epoch - (((epoch % step) + step) % step);

    private static CustomMetricsWindow Build(string range, string table, long epoch, long step, int points)
    {
        var end = Floor(epoch, step) + step;
        return new CustomMetricsWindow(range, table, end - (step * points), end, step);
    }
}

internal sealed class CustomMetricTotals
{
    public long Samples { get; set; }
    public double Sum { get; set; }
    public double Min { get; set; } = double.PositiveInfinity;
    public double Max { get; set; } = double.NegativeInfinity;
    public double Last { get; set; }
    public long LastTsMs { get; set; }
    public long[]? Histogram { get; set; }

    public bool IsEmpty => Samples == 0;

    public void RecordSample(CustomMetricKind kind, double value, long tsMs)
    {
        Samples++;
        Sum = CustomMetricValidation.Saturate(Sum + value);
        if (value < Min)
        {
            Min = value;
        }

        if (value > Max)
        {
            Max = value;
        }

        if (tsMs >= LastTsMs)
        {
            LastTsMs = tsMs;
            Last = value;
        }

        if (kind == CustomMetricKind.Distribution)
        {
            Histogram ??= new long[CustomMetricHistogram.BucketCount];
            Histogram[CustomMetricHistogram.IndexFor(value)]++;
        }
    }

    public void MergeFrom(CustomMetricTotals other, CustomMetricKind kind)
    {
        if (other.Samples == 0)
        {
            return;
        }

        if (Samples == 0)
        {
            Min = other.Min;
            Max = other.Max;
            Last = other.Last;
            LastTsMs = other.LastTsMs;
        }
        else
        {
            if (other.Min < Min)
            {
                Min = other.Min;
            }

            if (other.Max > Max)
            {
                Max = other.Max;
            }

            if (other.LastTsMs >= LastTsMs)
            {
                LastTsMs = other.LastTsMs;
                Last = other.Last;
            }
        }

        Samples += other.Samples;
        Sum = CustomMetricValidation.Saturate(Sum + other.Sum);

        if (kind == CustomMetricKind.Distribution && other.Histogram is { } src)
        {
            Histogram ??= new long[CustomMetricHistogram.BucketCount];
            for (var i = 0; i < Histogram.Length; i++)
            {
                Histogram[i] += src[i];
            }
        }
    }

    public CustomMetricPartialBucket ToPartialBucket(long bucketEpoch) => new(
        bucketEpoch,
        Samples,
        Sum,
        Samples > 0 ? Min : 0,
        Samples > 0 ? Max : 0,
        Last,
        LastTsMs,
        Histogram is null ? [] : CustomMetricHistogram.ToPairs(Histogram));

    public static CustomMetricTotals FromPartialBucket(CustomMetricPartialBucket bucket, CustomMetricKind kind)
    {
        var totals = new CustomMetricTotals
        {
            Samples = bucket.Samples,
            Sum = bucket.Sum,
            Min = bucket.Samples > 0 ? bucket.Min : double.PositiveInfinity,
            Max = bucket.Samples > 0 ? bucket.Max : double.NegativeInfinity,
            Last = bucket.Last,
            LastTsMs = bucket.LastTsMs,
        };
        if (kind == CustomMetricKind.Distribution && bucket.HistogramPairs is { Length: > 0 } pairs)
        {
            totals.Histogram = new long[CustomMetricHistogram.BucketCount];
            CustomMetricHistogram.AddPairsInto(pairs, totals.Histogram);
        }

        return totals;
    }

    public AppCustomMetricTotalsView ToApiTotals(CustomMetricKind kind)
    {
        if (Samples == 0)
        {
            return new AppCustomMetricTotalsView(0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        var avg = CustomMetricHistogram.Round(Sum / Samples);
        var min = CustomMetricHistogram.Round(Min);
        var max = CustomMetricHistogram.Round(Max);
        var sum = CustomMetricHistogram.Round(Sum);
        var last = CustomMetricHistogram.Round(Last);
        var (p50, p95, p99) = kind == CustomMetricKind.Distribution && Histogram is not null
            ? CustomMetricHistogram.ComputeQuantiles(Histogram, Min, Max)
            : (0.0, 0.0, 0.0);

        return new AppCustomMetricTotalsView(Samples, sum, avg, min, max, last, p50, p95, p99);
    }

    public AppCustomMetricPoint ToApiPoint(long bucketEpoch, CustomMetricKind kind)
    {
        var ts = DateTimeOffset.FromUnixTimeSeconds(bucketEpoch);
        if (Samples == 0)
        {
            return new AppCustomMetricPoint(ts, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        var avg = CustomMetricHistogram.Round(Sum / Samples);
        var min = CustomMetricHistogram.Round(Min);
        var max = CustomMetricHistogram.Round(Max);
        var sum = CustomMetricHistogram.Round(Sum);
        var last = CustomMetricHistogram.Round(Last);
        var (p50, p95, p99) = kind == CustomMetricKind.Distribution && Histogram is not null
            ? CustomMetricHistogram.ComputeQuantiles(Histogram, Min, Max)
            : (0.0, 0.0, 0.0);
        var value = kind switch
        {
            CustomMetricKind.Count => sum,
            CustomMetricKind.Gauge => last,
            CustomMetricKind.Distribution => p50,
            _ => sum,
        };
        return new AppCustomMetricPoint(ts, Samples, value, sum, avg, min, max, last, p50, p95, p99);
    }
}

internal readonly record struct CustomMetricDelta(CustomMetricBucketKey Key, CustomMetricTotals Totals);

internal sealed record AppCustomMetricTotalsView(
    long Samples,
    double Sum,
    double Avg,
    double Min,
    double Max,
    double Last,
    double P50,
    double P95,
    double P99);

internal sealed record AppCustomMetricPoint(
    DateTimeOffset BucketStart,
    long Samples,
    double Value,
    double Sum,
    double Avg,
    double Min,
    double Max,
    double Last,
    double P50,
    double P95,
    double P99);

internal sealed record AppCustomMetricSeries(
    IReadOnlyDictionary<string, string> Tags,
    AppCustomMetricTotalsView Totals,
    IReadOnlyList<AppCustomMetricPoint> Points);

internal sealed record AppCustomMetricGroup(
    string Name,
    string Kind,
    IReadOnlyList<AppCustomMetricSeries> Series);

internal sealed record AppCustomMetricsNodeCoverage(string Node, string Region);
internal sealed record AppCustomMetricsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);
internal sealed record AppCustomMetricsCoverage(
    bool Complete,
    IReadOnlyList<AppCustomMetricsNodeCoverage> Nodes,
    IReadOnlyList<AppCustomMetricsMissingNode> Missing);

internal sealed record AppCustomMetricsResponse(
    string ProjectId,
    string App,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    long StepSeconds,
    IReadOnlyList<AppCustomMetricGroup> Metrics,
    AppCustomMetricsCoverage Coverage);

internal sealed record CustomMetricPartialBucket(
    long Bucket,
    long Samples,
    double Sum,
    double Min,
    double Max,
    double Last,
    long LastTsMs,
    long[] HistogramPairs);

internal sealed record CustomMetricPartialSeries(
    string Name,
    string Kind,
    string TagsKey,
    IReadOnlyList<CustomMetricPartialBucket> Buckets);

internal sealed record CustomMetricsPartialResponse(
    string Node,
    string Region,
    IReadOnlyList<CustomMetricPartialSeries> Series);

internal sealed record CustomMetricsPeerUnreachable(string Node, string Reason, long StartedTimestamp);
internal sealed record CustomMetricsPeerRejected(string Node, int StatusCode, string Reason, long StartedTimestamp);
internal sealed record CustomMetricsPeerReady(string Node);

internal readonly union CustomMetricsPartialOutcome(CustomMetricsPartialResponse, CustomMetricsPeerUnreachable, CustomMetricsPeerRejected);
internal readonly union CustomMetricsProbeOutcome(CustomMetricsPeerReady, CustomMetricsPeerUnreachable, CustomMetricsPeerRejected);
internal readonly union CustomMetricsQueryOutcome(AppCustomMetricsResponse, CustomMetricsInvalidRange, CustomMetricsStorageFailure);

internal sealed class CustomMetricsLocalData
{
    public Dictionary<CustomMetricSeriesKey, Dictionary<long, CustomMetricTotals>> Series { get; } = [];

    public void Add(CustomMetricSeriesKey seriesKey, long bucketEpoch, CustomMetricTotals totals)
    {
        if (!Series.TryGetValue(seriesKey, out var buckets))
        {
            Series[seriesKey] = buckets = [];
        }

        if (!buckets.TryGetValue(bucketEpoch, out var target))
        {
            buckets[bucketEpoch] = target = new CustomMetricTotals();
        }

        target.MergeFrom(totals, seriesKey.Kind);
    }

    public CustomMetricsPartialResponse ToPartial(string node, string region)
    {
        var list = new List<CustomMetricPartialSeries>(Series.Count);
        foreach (var (seriesKey, buckets) in Series)
        {
            var items = new List<CustomMetricPartialBucket>(buckets.Count);
            foreach (var (epoch, totals) in buckets)
            {
                if (!totals.IsEmpty)
                {
                    items.Add(totals.ToPartialBucket(epoch));
                }
            }

            if (items.Count > 0)
            {
                list.Add(new CustomMetricPartialSeries(
                    seriesKey.Name,
                    CustomMetricKindCodec.ToWire(seriesKey.Kind),
                    seriesKey.TagsKey,
                    items));
            }
        }

        return new CustomMetricsPartialResponse(node, region, list);
    }
}

internal readonly union CustomMetricsLocalOutcome(CustomMetricsLocalData, CustomMetricsStorageFailure);
