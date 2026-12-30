using System.Globalization;
using System.Text;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public static class AppsFleetRoutes
{
    public const string RangeQuery = "range";
    public const string SortQuery = "sort";
    public const string DirQuery = "dir";
    public const string SearchQuery = "q";
    public const string DefaultRange = "1h";
    public const string DefaultSort = "requests";
    public const bool DefaultDescending = true;
    public const int DefaultPlanAppLimit = 50;
    public const long MinLatencySamples = 20;

    public static IReadOnlyList<string> Ranges { get; } = ["1h", "24h", "7d", "30d"];

    public static IReadOnlyList<string> SortColumns { get; } =
    [
        "requests",
        "errorRate",
        "p95",
        "processor",
        "lastDeploy",
        "state",
        "app",
    ];

    public static string ParseRange(string? value)
    {
        if (value is { Length: > 0 })
        {
            foreach (var range in Ranges)
            {
                if (string.Equals(range, value, StringComparison.OrdinalIgnoreCase))
                {
                    return range;
                }
            }
        }

        return DefaultRange;
    }

    public static string ParseSort(string? value)
    {
        if (value is { Length: > 0 })
        {
            foreach (var column in SortColumns)
            {
                if (string.Equals(column, value, StringComparison.OrdinalIgnoreCase))
                {
                    return column;
                }
            }
        }

        return DefaultSort;
    }

    public static bool ParseDescending(string? dir, string sort)
    {
        if (string.Equals(dir, "asc", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return sort is not "app";
    }

    public static string? CleanQuery(string? value, int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }

    public static string RangeLabel(string range) => range switch
    {
        "1h" => "last hour",
        "24h" => "last 24 hours",
        "7d" => "last 7 days",
        "30d" => "last 30 days",
        _ => range,
    };

    public static string StepLabel(long stepSeconds) => stepSeconds switch
    {
        <= 0 => string.Empty,
        < 60 => $"{stepSeconds}s buckets",
        < 3600 => $"{stepSeconds / 60}m buckets",
        < 86400 => $"{stepSeconds / 3600}h buckets",
        _ => $"{stepSeconds / 86400}d buckets",
    };

    public static string SortLabel(string sort) => sort switch
    {
        "app" => "App name",
        "state" => "State",
        "requests" => "Requests",
        "errorRate" => "Error rate",
        "p95" => "p95 latency",
        "processor" => "Processor time",
        "lastDeploy" => "Last deploy",
        _ => sort,
    };

    public static string StateLabel(string state, int? rolloutPercent) => state switch
    {
        "needs_redeploy" => "Needs redeploy",
        "degraded" => "Degraded",
        "rollout" => rolloutPercent is { } pct ? $"Rolling out {pct}%" : "Rolling out",
        "healthy" => "Live",
        "idle" => "Idle",
        "unknown" => "Unknown",
        _ => state,
    };

    public static string StateTone(string state) => state switch
    {
        "needs_redeploy" => DashboardTones.Warn,
        "degraded" => DashboardTones.Danger,
        "rollout" => DashboardTones.Info,
        "healthy" => DashboardTones.Ok,
        _ => DashboardTones.Muted,
    };

    public static int StateRank(string state) => state switch
    {
        "degraded" => 5,
        "needs_redeploy" => 4,
        "rollout" => 3,
        "healthy" => 2,
        "idle" => 1,
        _ => 0,
    };

    public static string ListUrl(
        string projectId,
        AppsListPanel panel = AppsListPanel.Apps,
        string? range = null,
        string? sort = null,
        bool? descending = null,
        string? query = null) =>
        BuildUrl(AppsRoutes.ListUrl(projectId, panel), range, sort, descending, query);

    public static string FragmentUrl(
        string projectId,
        AppsListPanel panel = AppsListPanel.Apps,
        string? range = null,
        string? sort = null,
        bool? descending = null,
        string? query = null) =>
        BuildUrl(AppsRoutes.ListFragmentUrl(projectId, panel), range, sort, descending, query);

    private static string BuildUrl(
        string baseUrl,
        string? range,
        string? sort,
        bool? descending,
        string? query)
    {
        var url = new StringBuilder(baseUrl);
        if (range is { Length: > 0 } && !string.Equals(range, DefaultRange, StringComparison.Ordinal))
        {
            Append(url, RangeQuery, range);
        }

        if (sort is { Length: > 0 } && !string.Equals(sort, DefaultSort, StringComparison.Ordinal))
        {
            Append(url, SortQuery, sort);
        }

        if (descending is { } desc)
        {
            var effectiveSort = sort ?? DefaultSort;
            var defaultDesc = effectiveSort is not "app";
            if (desc != defaultDesc)
            {
                Append(url, DirQuery, desc ? "desc" : "asc");
            }
        }

        if (query is { Length: > 0 })
        {
            Append(url, SearchQuery, query);
        }

        return url.ToString();
    }

    private static void Append(StringBuilder url, string name, string value) =>
        url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append(Uri.EscapeDataString(name))
            .Append('=')
            .Append(Uri.EscapeDataString(value));
}

public sealed record RisingErrorInfo(
    bool IsRising,
    double EarlierRate,
    double RecentRate,
    long EarlierErrors,
    long RecentErrors,
    string Summary)
{
    public static RisingErrorInfo None { get; } = new(false, 0, 0, 0, 0, string.Empty);
}

public sealed record AppsFleetRow(
    string App,
    string Url,
    string Version,
    DateTimeOffset LastDeploy,
    string State,
    bool NeedsRedeploy,
    int? RolloutPercent,
    ProjectAppMetricsRow? Metrics,
    RisingErrorInfo Rising,
    int? ReleaseCount = null)
{
    public bool HasMetrics => Metrics is not null;

    public bool HasTraffic => Metrics is { Requests: > 0 };

    public bool HasLatency => Metrics is { LatencySamples: >= AppsFleetRoutes.MinLatencySamples };

    public string FilterText => DashboardFilter.Text(
        App,
        Url,
        State,
        AppsFleetRoutes.StateLabel(State, RolloutPercent),
        NeedsRedeploy ? "legacy c# needs redeploy rebuild" : null,
        Rising.IsRising ? "rising errors" : null);
}

public sealed record AppsFleetViewData(
    string Range,
    string Sort,
    bool Descending,
    string? Query,
    ProjectAppsMetricsTotals? Totals,
    AppMetricsCoverage? Coverage,
    IReadOnlyList<AppsFleetRow> AllRows,
    IReadOnlyList<AppsFleetRow> VisibleRows,
    int PlanAppLimit,
    string? PlanName,
    string? MetricsNotice,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    long StepSeconds)
{
    public bool HasMissingServers => Coverage is { } c && (c.Missing.Count == 0 ? !c.Complete : c.Missing.Any(static node => node.Reason != FirstPaint.PendingReason));

    public bool HasServerData => Totals is not null && (Coverage is null || Coverage.Complete || Coverage.Nodes.Count > 0);

    public bool HasTotalLatency => HasServerData && Totals is { LatencySamples: >= AppsFleetRoutes.MinLatencySamples };

    public bool AllQuiet => HasServerData && Totals is { Requests: 0 } && AllRows.Count > 0;

    public int RisingCount => AllRows.Count(static row => row.Rising.IsRising);

    public int DegradedCount => AllRows.Count(static row => string.Equals(row.State, "degraded", StringComparison.Ordinal));

    public int QuotaPercent => PlanAppLimit <= 0
        ? 0
        : (int)Math.Clamp(Math.Round((double)AllRows.Count / PlanAppLimit * 100d), 0, 999);

    public string QuotaTone => QuotaPercent >= 100
        ? DashboardTones.Danger
        : QuotaPercent >= 80
            ? DashboardTones.Warn
            : DashboardTones.Ok;

    public string? FirstLiveAppUrl =>
        AllRows.FirstOrDefault(static r => !r.NeedsRedeploy && AppFormat.SafeHttpUrl(r.Url) is not null)?.Url
        ?? AllRows.FirstOrDefault(static r => AppFormat.SafeHttpUrl(r.Url) is not null)?.Url;

    public string Url(string projectId, string? range = null, string? sort = null, bool? descending = null, string? query = null, bool clearQuery = false) =>
        AppsFleetRoutes.ListUrl(
            projectId,
            AppsListPanel.Apps,
            range ?? Range,
            sort ?? Sort,
            descending ?? Descending,
            clearQuery ? null : query ?? Query);

    public string SortUrl(string projectId, string column)
    {
        var nextDescending = string.Equals(Sort, column, StringComparison.Ordinal)
            ? !Descending
            : column is not "app";
        return Url(projectId, sort: column, descending: nextDescending);
    }

    public string AriaSort(string column) =>
        string.Equals(Sort, column, StringComparison.Ordinal)
            ? (Descending ? "descending" : "ascending")
            : "none";
}

public static class AppsFleetAnalysis
{
    public static RisingErrorInfo AnalyzeRisingErrors(IReadOnlyList<ProjectAppSparklinePoint>? series)
    {
        if (series is null || series.Count < 4)
        {
            return RisingErrorInfo.None;
        }

        var split = series.Count / 2;
        long earlierReq = 0;
        long earlierErr = 0;
        long recentReq = 0;
        long recentErr = 0;

        for (var i = 0; i < series.Count; i++)
        {
            var point = series[i];
            if (i < split)
            {
                earlierReq += Math.Max(0, point.Requests);
                earlierErr += Math.Max(0, point.Errors);
            }
            else
            {
                recentReq += Math.Max(0, point.Requests);
                recentErr += Math.Max(0, point.Errors);
            }
        }

        if (recentErr < 3 || recentReq <= 0)
        {
            return RisingErrorInfo.None;
        }

        var earlierRate = earlierReq > 0 ? (double)earlierErr / earlierReq : 0d;
        var recentRate = (double)recentErr / recentReq;
        var rateJump = recentRate - earlierRate;

        var jumpedFromZero = earlierErr == 0 && recentRate >= 0.02d;
        var spikedRate = earlierErr > 0 && rateJump >= 0.02d && recentRate >= earlierRate * 1.5d;
        var doubledCount = earlierErr > 0 && recentErr >= earlierErr * 2 && recentRate >= 0.01d;

        if (!jumpedFromZero && !spikedRate && !doubledCount)
        {
            return RisingErrorInfo.None;
        }

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Errors rose from {FormatPct(earlierRate)} ({DashboardFormat.Count(earlierErr)}) to {FormatPct(recentRate)} ({DashboardFormat.Count(recentErr)}) in the second half of this window.");
        return new RisingErrorInfo(true, earlierRate, recentRate, earlierErr, recentErr, summary);
    }

    public static IReadOnlyList<AppsFleetRow> FilterAndSort(
        IReadOnlyList<AppsFleetRow> rows,
        string? query,
        string sort,
        bool descending)
    {
        ArgumentNullException.ThrowIfNull(rows);
        IEnumerable<AppsFleetRow> filtered = rows;
        if (query is { Length: > 0 })
        {
            var needle = query.ToLowerInvariant();
            filtered = rows.Where(row => row.FilterText.Contains(needle, StringComparison.Ordinal));
        }

        return [.. filtered.Order(new RowComparer(sort, descending))];
    }

    public static string FirstRequestHint(string? rawUrl)
    {
        if (AppFormat.SafeHttpUrl(rawUrl) is { } safeUrl)
        {
            return $"curl -i {safeUrl}";
        }

        return "ts app dev";
    }

    public static string DurationOrDash(double ms)
    {
        if (!double.IsFinite(ms) || ms < 0)
        {
            return "—";
        }

        if (ms == 0)
        {
            return "0 ms";
        }

        if (ms < 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms:0.##} ms");
        }

        if (ms < 100)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms:0.#} ms");
        }

        if (ms >= 1000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms / 1000:0.##} s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ms):0} ms");
    }

    public static string PercentOrDash(double? ratio)
    {
        if (ratio is not { } value || !double.IsFinite(value))
        {
            return "—";
        }

        if (value <= 0)
        {
            return "0%";
        }

        var pct = Math.Clamp(value * 100d, 0d, 100d);
        return pct < 1
            ? string.Create(CultureInfo.InvariantCulture, $"{pct:0.##}%")
            : string.Create(CultureInfo.InvariantCulture, $"{pct:0.#}%");
    }

    public static string? PlanNameOf(ProjectUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var slug = usage.EffectivePlanSlug ?? usage.PlanSlug;
        return slug is { Length: > 0 }
            ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(slug)
            : null;
    }

    public static int PlanAppLimitOf(ProjectUsage? usage) => usage?.Limits.MaxAppsPerProject ?? AppsFleetRoutes.DefaultPlanAppLimit;

    private static string FormatPct(double ratio) => PercentOrDash(ratio);

    private sealed class RowComparer(string sort, bool descending) : IComparer<AppsFleetRow>
    {
        public int Compare(AppsFleetRow? x, AppsFleetRow? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return 1;
            }

            if (y is null)
            {
                return -1;
            }

            var result = sort switch
            {
                "app" => CompareDirectional(string.Compare(x.App, y.App, StringComparison.OrdinalIgnoreCase)),
                "state" => CompareDirectional(AppsFleetRoutes.StateRank(x.State).CompareTo(AppsFleetRoutes.StateRank(y.State))),
                "lastDeploy" => CompareDirectional(x.LastDeploy.CompareTo(y.LastDeploy)),
                "requests" => CompareNullable(
                    x.Metrics?.Requests,
                    y.Metrics?.Requests),
                "errorRate" => CompareNullable<double>(
                    x.HasTraffic ? x.Metrics!.ErrorRate : null,
                    y.HasTraffic ? y.Metrics!.ErrorRate : null),
                "p95" => CompareNullable<double>(
                    x.HasLatency ? x.Metrics!.P95Ms : null,
                    y.HasLatency ? y.Metrics!.P95Ms : null),
                "processor" => CompareNullable<double>(
                    x.HasTraffic ? x.Metrics!.ProcessorMs : null,
                    y.HasTraffic ? y.Metrics!.ProcessorMs : null),
                _ => CompareNullable(x.Metrics?.Requests, y.Metrics?.Requests),
            };

            if (result != 0)
            {
                return result;
            }

            var byErrors = (y.Metrics?.Errors ?? -1).CompareTo(x.Metrics?.Errors ?? -1);
            if (byErrors != 0)
            {
                return byErrors;
            }

            return string.Compare(x.App, y.App, StringComparison.OrdinalIgnoreCase);
        }

        private int CompareDirectional(int cmp) => descending ? -cmp : cmp;

        private int CompareNullable<T>(T? left, T? right) where T : struct, IComparable<T>
        {
            if (left is null && right is null)
            {
                return 0;
            }

            if (left is null)
            {
                return 1;
            }

            if (right is null)
            {
                return -1;
            }

            var cmp = left.Value.CompareTo(right.Value);
            return descending ? -cmp : cmp;
        }
    }
}
