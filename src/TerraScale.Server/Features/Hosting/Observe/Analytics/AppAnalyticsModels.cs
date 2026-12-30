using System.Globalization;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed record AppAnalyticsConfig(
    string DatabasePath,
    string Node,
    string Region,
    TimeSpan FlushInterval,
    TimeSpan Retention,
    TimeSpan PruneInterval,
    TimeSpan KeyRolloverGrace,
    int MaxQueueCapacity,
    int MaxPathsPerDay,
    int MaxReferrersPerDay,
    int MaxCampaignsPerDay,
    int MaxCountriesPerDay,
    int MaxEventsPerDay,
    int MaxVisitorsInMemoryPerAppDay,
    int MaxFunnelStepsPerVisitor,
    int TopItemsLimit)
{
    public const string DatabaseFileName = "_app_analytics.db";
    public const int DefaultFlushIntervalSeconds = 15;
    public const int DefaultRetentionDays = 396;
    public const int DefaultPruneIntervalMinutes = 60;
    public const int DefaultMaxQueueCapacity = 65_536;
    public const int DefaultMaxPathsPerDay = 256;
    public const int DefaultMaxReferrersPerDay = 256;
    public const int DefaultMaxCampaignsPerDay = 128;
    public const int DefaultMaxCountriesPerDay = 128;
    public const int DefaultMaxEventsPerDay = 128;
    public const int DefaultMaxVisitorsInMemoryPerAppDay = 50_000;
    public const int DefaultMaxFunnelStepsPerVisitor = 64;
    public const int DefaultTopItemsLimit = 50;
    public const int MaxPropKeysPerEvent = 10;
    public const int MaxPropValuesPerKey = 20;
    public const int MaxFunnelSteps = 6;
    public const int MaxTimeOnPageMs = 1_800_000;
    public const int VisitTimeoutMs = 1_800_000;
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);
    public const string VisitorNoteText = "Visitors are counted per UTC day and cannot be followed across days, because the daily key lives only in memory and is zeroed at day end. If all servers restart on the same day, a new key starts and visitors of that day may be counted twice.";

    public static AppAnalyticsConfig FromEnvironment(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var flushSeconds = ReadInt("TS_APP_ANALYTICS_FLUSH_INTERVAL_SECONDS", DefaultFlushIntervalSeconds, 1, 300);
        var queueCap = ReadInt("TS_APP_ANALYTICS_QUEUE_CAPACITY", DefaultMaxQueueCapacity, 1024, 262_144);
        var graceSeconds = ReadInt("TS_APP_ANALYTICS_KEY_GRACE_SECONDS", 0, 0, 3600);
        return new AppAnalyticsConfig(
            Path.Combine(server.DataDirectory, DatabaseFileName),
            server.Node,
            server.Region,
            TimeSpan.FromSeconds(flushSeconds),
            TimeSpan.FromDays(DefaultRetentionDays),
            TimeSpan.FromMinutes(DefaultPruneIntervalMinutes),
            TimeSpan.FromSeconds(graceSeconds),
            queueCap,
            DefaultMaxPathsPerDay,
            DefaultMaxReferrersPerDay,
            DefaultMaxCampaignsPerDay,
            DefaultMaxCountriesPerDay,
            DefaultMaxEventsPerDay,
            DefaultMaxVisitorsInMemoryPerAppDay,
            DefaultMaxFunnelStepsPerVisitor,
            DefaultTopItemsLimit);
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

internal static class AppAnalyticsDimKinds
{
    public const string Page = "page";
    public const string Referrer = "ref";
    public const string Campaign = "camp";
    public const string Country = "country";
    public const string Device = "device";
}

internal static class AppAnalyticsDevices
{
    public const string Desktop = "desktop";
    public const string Mobile = "mobile";
    public const string Tablet = "tablet";
    public const string Unknown = "unknown";
}

internal interface IAppAnalyticsSink
{
    void RecordServerEvent(AppKey key, string? tenantId, string name, IReadOnlyDictionary<string, string>? properties = null);

    void RecordServerPageView(
        AppKey key,
        string? tenantId,
        string path,
        string? referrerHost,
        string? country,
        string? device,
        string? ip,
        string? userAgent,
        bool dntOrGpc);
}

internal sealed record AppBrowserError(
    AppKey Key,
    string Version,
    string? TenantId,
    string Type,
    string Message,
    string? Stack,
    string? SourceFile,
    int? Line,
    int? Column,
    string Path,
    bool UnhandledRejection,
    DateTimeOffset OccurredAt);

internal interface IAppBrowserErrorSink
{
    void RecordBrowserError(AppBrowserError error);
}

internal readonly record struct AppAnalyticsInvalidRange(string Range, string Message);

internal readonly record struct AppAnalyticsInvalidFunnel(string Code, string Message);

internal readonly record struct AppAnalyticsStorageFailure(string Message);

internal readonly record struct AppAnalyticsFlushed(int Days, long Events);

internal readonly record struct AppAnalyticsKeyFailure(string Message);

internal readonly record struct AppAnalyticsKeyValue(string Day, byte[] Key);

internal readonly union AppAnalyticsKeyOutcome(AppAnalyticsKeyValue, AppAnalyticsKeyFailure);

internal readonly union AppAnalyticsWindowOutcome(AppAnalyticsWindow, AppAnalyticsInvalidRange);

internal readonly union AppAnalyticsFlushOutcome(AppAnalyticsFlushed, AppAnalyticsStorageFailure);

internal readonly record struct AppAnalyticsWindow(string Range, string StartDay, string EndDay)
{
    public const int MaxDays = 396;

    public static string FormatDay(DateTimeOffset utc) => utc.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string FormatCompactDay(string day) => day.Replace("-", string.Empty, StringComparison.Ordinal);

    public static bool TryParseDay(string? raw, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length != 10)
        {
            return false;
        }

        return DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    public static AppAnalyticsWindowOutcome Resolve(string? range, string? fromRaw, string? toRaw, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (!string.IsNullOrWhiteSpace(fromRaw) || !string.IsNullOrWhiteSpace(toRaw))
        {
            if (!TryParseDay(fromRaw, out var fromDay) || !TryParseDay(toRaw, out var toDay))
            {
                return new AppAnalyticsInvalidRange("custom", "from and to must be valid YYYY-MM-DD dates.");
            }

            if (fromDay > toDay)
            {
                return new AppAnalyticsInvalidRange("custom", "from must be on or before to.");
            }

            if (toDay.DayNumber - fromDay.DayNumber + 1 > MaxDays)
            {
                return new AppAnalyticsInvalidRange("custom", $"Date range cannot exceed {MaxDays} days.");
            }

            return new AppAnalyticsWindow(
                "custom",
                fromDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                toDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        var normalized = string.IsNullOrWhiteSpace(range) ? "1d" : range.Trim().ToLowerInvariant();
        var days = normalized switch
        {
            "1d" => 1,
            "7d" => 7,
            "30d" => 30,
            "90d" => 90,
            "13m" => MaxDays,
            _ => 0,
        };
        if (days == 0)
        {
            return new AppAnalyticsInvalidRange(normalized, "range must be one of 1d, 7d, 30d, 90d, 13m.");
        }

        var start = today.AddDays(-(days - 1));
        return new AppAnalyticsWindow(
            normalized,
            start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}

internal enum AppAnalyticsEventKind : byte
{
    PageView = 1,
    Leave = 2,
    Vitals = 3,
    CustomEvent = 4,
}

internal sealed record AppAnalyticsIngestItem(
    AppAnalyticsEventKind Kind,
    AppKey Key,
    string Day,
    long TimestampMs,
    ulong VisitorHash,
    bool HasVisitor,
    string? Path,
    string? ReferrerHost,
    string? CampaignKey,
    string? Country,
    string? Device,
    long DurationMs,
    double? LcpMs,
    double? InpMs,
    double? Cls,
    string? EventName,
    KeyValuePair<string, string>[]? Properties);

internal readonly record struct AppAnalyticsDimKey(string Kind, string Key);

internal readonly record struct AppAnalyticsEventPropKey(string EventName, string PropKey, string PropValue);

internal sealed record AppAnalyticsCampaignParts(string Source, string Medium, string Campaign, string Term, string Content)
{
    public string Encode() => string.Join('\t', Source, Medium, Campaign, Term, Content);

    public static AppAnalyticsCampaignParts Decode(string encoded)
    {
        var parts = encoded.Split('\t');
        return new AppAnalyticsCampaignParts(
            parts.Length > 0 ? parts[0] : string.Empty,
            parts.Length > 1 ? parts[1] : string.Empty,
            parts.Length > 2 ? parts[2] : string.Empty,
            parts.Length > 3 ? parts[3] : string.Empty,
            parts.Length > 4 ? parts[4] : string.Empty);
    }
}

internal sealed record AppAnalyticsPartialDay(
    string Day,
    long PageViews,
    long Visits,
    long Bounces,
    long TimeSumMs,
    long TimeSamples,
    long Events,
    byte[] VisitorHll,
    byte[] LcpHist,
    byte[] InpHist,
    byte[] ClsHist);

internal sealed record AppAnalyticsPartialDim(
    string Day,
    string Kind,
    string Key,
    long Count,
    long Visits,
    long TimeSumMs,
    long TimeSamples,
    byte[] VisitorHll);

internal sealed record AppAnalyticsPartialEvent(
    string Day,
    string Name,
    long Count,
    byte[] VisitorHll);

internal sealed record AppAnalyticsPartialEventProp(
    string Day,
    string EventName,
    string PropKey,
    string PropValue,
    long Count);

internal sealed record AppAnalyticsPartialResponse(
    string Node,
    string Region,
    IReadOnlyList<AppAnalyticsPartialDay> Days,
    IReadOnlyList<AppAnalyticsPartialDim> Dimensions,
    IReadOnlyList<AppAnalyticsPartialEvent> Events,
    IReadOnlyList<AppAnalyticsPartialEventProp> EventProperties);

internal sealed record AppAnalyticsFunnelStepInput(string Kind, string Target);

internal readonly record struct AppAnalyticsFunnelHit(long TimestampMs, byte StepIndex);

internal sealed record AppAnalyticsFunnelVisitorMatch(ulong VisitorHash, IReadOnlyList<AppAnalyticsFunnelHit> Hits);

internal sealed record AppAnalyticsFunnelPartialResponse(
    string Node,
    string Region,
    string Day,
    IReadOnlyList<AppAnalyticsFunnelVisitorMatch> Matches);

internal sealed record AppAnalyticsNodeCoverage(string Node, string Region);

internal sealed record AppAnalyticsMissingNode(string Node, string Region, string Reason);

internal sealed record AppAnalyticsCoverage(
    bool Complete,
    IReadOnlyList<AppAnalyticsNodeCoverage> Nodes,
    IReadOnlyList<AppAnalyticsMissingNode> Missing);

internal sealed record AppAnalyticsVitalValue(double? P75, long Samples);

internal sealed record AppAnalyticsWebVitals(
    AppAnalyticsVitalValue Lcp,
    AppAnalyticsVitalValue Inp,
    AppAnalyticsVitalValue Cls);

internal sealed record AppAnalyticsTotals(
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

internal sealed record AppAnalyticsPoint(
    string Day,
    long PageViews,
    long Visitors,
    long Visits,
    long Bounces,
    double BounceRate,
    double AvgTimeOnPageMs,
    long Events);

internal sealed record AppAnalyticsPageRow(string Path, long PageViews, long Visitors, double AvgTimeOnPageMs);

internal sealed record AppAnalyticsReferrerRow(string Host, long Visits, long Visitors);

internal sealed record AppAnalyticsCampaignRow(
    string Source,
    string Medium,
    string Campaign,
    string Term,
    string Content,
    long Visits,
    long Visitors);

internal sealed record AppAnalyticsCountryRow(string Country, long Visits, long Visitors);

internal sealed record AppAnalyticsDeviceRow(string Device, long Visits, long Visitors);

internal sealed record AppAnalyticsPropValueRow(string Value, long Count);

internal sealed record AppAnalyticsPropRow(string Key, IReadOnlyList<AppAnalyticsPropValueRow> Values);

internal sealed record AppAnalyticsEventRow(
    string Name,
    long Count,
    long Visitors,
    IReadOnlyList<AppAnalyticsPropRow> Properties);

internal sealed record AppAnalyticsResponse(
    string ProjectId,
    string App,
    string Range,
    string StartDay,
    string EndDay,
    string VisitorNote,
    string BotMethod,
    AppAnalyticsTotals Totals,
    IReadOnlyList<AppAnalyticsPoint> Series,
    IReadOnlyList<AppAnalyticsPageRow> TopPages,
    IReadOnlyList<AppAnalyticsReferrerRow> Referrers,
    IReadOnlyList<AppAnalyticsCampaignRow> Campaigns,
    IReadOnlyList<AppAnalyticsCountryRow> Countries,
    IReadOnlyList<AppAnalyticsDeviceRow> Devices,
    AppAnalyticsWebVitals WebVitals,
    IReadOnlyList<AppAnalyticsEventRow> CustomEvents,
    AppAnalyticsCoverage Coverage);

internal sealed record AppAnalyticsFunnelStepResult(
    int Index,
    string Kind,
    string Target,
    long Visitors,
    double ConversionFromPrevious,
    double ConversionFromStart);

internal sealed record AppAnalyticsFunnelResponse(
    string ProjectId,
    string App,
    string Day,
    string VisitorNote,
    IReadOnlyList<AppAnalyticsFunnelStepResult> Steps,
    AppAnalyticsCoverage Coverage);

internal readonly union AppAnalyticsLocalOutcome(AppAnalyticsLocalData, AppAnalyticsStorageFailure);

internal readonly union AppAnalyticsQueryOutcome(AppAnalyticsResponse, AppAnalyticsInvalidRange, AppAnalyticsStorageFailure);

internal readonly union AppAnalyticsFunnelQueryOutcome(AppAnalyticsFunnelResponse, AppAnalyticsInvalidFunnel, AppAnalyticsStorageFailure);

internal readonly record struct AppAnalyticsPeerUnreachable(string Node, string Reason);

internal readonly record struct AppAnalyticsPeerRejected(string Node, int StatusCode, string Reason);

internal readonly record struct AppAnalyticsPeerReady(string Node);

internal readonly union AppAnalyticsPartialOutcome(AppAnalyticsPartialResponse, AppAnalyticsPeerUnreachable, AppAnalyticsPeerRejected);

internal readonly union AppAnalyticsFunnelPartialOutcome(AppAnalyticsFunnelPartialResponse, AppAnalyticsPeerUnreachable, AppAnalyticsPeerRejected);

internal readonly union AppAnalyticsProbeOutcome(AppAnalyticsPeerReady, AppAnalyticsPeerUnreachable, AppAnalyticsPeerRejected);

internal sealed class AppAnalyticsLocalDayBucket
{
    public long PageViews { get; set; }
    public long Visits { get; set; }
    public long Bounces { get; set; }
    public long TimeSumMs { get; set; }
    public long TimeSamples { get; set; }
    public long Events { get; set; }
    public AppHyperLogLog Visitors { get; } = new(AppHyperLogLog.AppPrecision);
    public AppVitalHistogram Lcp { get; } = new(AppVitalHistogram.LcpMaxValue);
    public AppVitalHistogram Inp { get; } = new(AppVitalHistogram.InpMaxValue);
    public AppVitalHistogram Cls { get; } = new(AppVitalHistogram.ClsMaxValue);

    public void MergeFrom(AppAnalyticsLocalDayBucket other)
    {
        PageViews += other.PageViews;
        Visits += other.Visits;
        Bounces += other.Bounces;
        TimeSumMs += other.TimeSumMs;
        TimeSamples += other.TimeSamples;
        Events += other.Events;
        Visitors.MergeFrom(other.Visitors);
        Lcp.MergeFrom(other.Lcp);
        Inp.MergeFrom(other.Inp);
        Cls.MergeFrom(other.Cls);
    }

    public AppAnalyticsPartialDay ToPartial(string day) =>
        new(
            day,
            PageViews,
            Math.Max(0, Visits),
            Math.Max(0, Bounces),
            TimeSumMs,
            TimeSamples,
            Events,
            Visitors.Encode(),
            Lcp.EncodeSparse(),
            Inp.EncodeSparse(),
            Cls.EncodeSparse());
}

internal sealed class AppAnalyticsLocalDimBucket
{
    public long Count { get; set; }
    public long Visits { get; set; }
    public long TimeSumMs { get; set; }
    public long TimeSamples { get; set; }
    public AppHyperLogLog Visitors { get; } = new(AppHyperLogLog.DimPrecision);

    public void MergeFrom(AppAnalyticsLocalDimBucket other)
    {
        Count += other.Count;
        Visits += other.Visits;
        TimeSumMs += other.TimeSumMs;
        TimeSamples += other.TimeSamples;
        Visitors.MergeFrom(other.Visitors);
    }
}

internal sealed class AppAnalyticsLocalEventBucket
{
    public long Count { get; set; }
    public AppHyperLogLog Visitors { get; } = new(AppHyperLogLog.DimPrecision);
    public Dictionary<(string Key, string Value), long> Properties { get; } = new();

    public void MergeFrom(AppAnalyticsLocalEventBucket other)
    {
        Count += other.Count;
        Visitors.MergeFrom(other.Visitors);
        foreach (var (kv, count) in other.Properties)
        {
            Properties[kv] = Properties.TryGetValue(kv, out var existing) ? existing + count : count;
        }
    }
}

internal sealed class AppAnalyticsDayDelta(string day, AppKey key)
{
    public string Day { get; } = day;
    public AppKey Key { get; } = key;
    public AppAnalyticsLocalDayBucket Totals { get; } = new();
    public Dictionary<AppAnalyticsDimKey, AppAnalyticsLocalDimBucket> Dimensions { get; } = new();
    public Dictionary<string, AppAnalyticsLocalEventBucket> Events { get; } = new();

    public void MergeFrom(AppAnalyticsDayDelta other)
    {
        Totals.MergeFrom(other.Totals);
        foreach (var (dimKey, bucket) in other.Dimensions)
        {
            if (!Dimensions.TryGetValue(dimKey, out var target))
            {
                target = new AppAnalyticsLocalDimBucket();
                Dimensions[dimKey] = target;
            }

            target.MergeFrom(bucket);
        }

        foreach (var (name, bucket) in other.Events)
        {
            if (!Events.TryGetValue(name, out var target))
            {
                target = new AppAnalyticsLocalEventBucket();
                Events[name] = target;
            }

            target.MergeFrom(bucket);
        }
    }
}

internal sealed class AppAnalyticsLocalData
{
    public Dictionary<string, AppAnalyticsLocalDayBucket> Days { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string Day, string Kind, string Key), AppAnalyticsLocalDimBucket> Dimensions { get; } = new();
    public Dictionary<(string Day, string Name), AppAnalyticsLocalEventBucket> Events { get; } = new();

    public void MergeDelta(AppAnalyticsDayDelta delta)
    {
        if (!Days.TryGetValue(delta.Day, out var dayBucket))
        {
            dayBucket = new AppAnalyticsLocalDayBucket();
            Days[delta.Day] = dayBucket;
        }

        dayBucket.MergeFrom(delta.Totals);

        foreach (var (dimKey, bucket) in delta.Dimensions)
        {
            var fullKey = (delta.Day, dimKey.Kind, dimKey.Key);
            if (!Dimensions.TryGetValue(fullKey, out var target))
            {
                target = new AppAnalyticsLocalDimBucket();
                Dimensions[fullKey] = target;
            }

            target.MergeFrom(bucket);
        }

        foreach (var (name, bucket) in delta.Events)
        {
            var fullKey = (delta.Day, name);
            if (!Events.TryGetValue(fullKey, out var target))
            {
                target = new AppAnalyticsLocalEventBucket();
                Events[fullKey] = target;
            }

            target.MergeFrom(bucket);
        }
    }

    public AppAnalyticsPartialResponse ToPartial(string node, string region)
    {
        var days = new List<AppAnalyticsPartialDay>(Days.Count);
        foreach (var (day, bucket) in Days)
        {
            days.Add(bucket.ToPartial(day));
        }

        var dims = new List<AppAnalyticsPartialDim>(Dimensions.Count);
        foreach (var ((day, kind, key), bucket) in Dimensions)
        {
            dims.Add(new AppAnalyticsPartialDim(day, kind, key, bucket.Count, bucket.Visits, bucket.TimeSumMs, bucket.TimeSamples, bucket.Visitors.Encode()));
        }

        var events = new List<AppAnalyticsPartialEvent>(Events.Count);
        var props = new List<AppAnalyticsPartialEventProp>();
        foreach (var ((day, name), bucket) in Events)
        {
            events.Add(new AppAnalyticsPartialEvent(day, name, bucket.Count, bucket.Visitors.Encode()));
            foreach (var ((pk, pv), count) in bucket.Properties)
            {
                props.Add(new AppAnalyticsPartialEventProp(day, name, pk, pv, count));
            }
        }

        return new AppAnalyticsPartialResponse(node, region, days, dims, events, props);
    }
}
