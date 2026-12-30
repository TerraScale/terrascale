using System.Globalization;
using System.Text;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traces;

public static class AppTracesRoutes
{
    public const string SectionKey = "traces";
    public const string TraceQuery = "trace";
    public const string RangeQuery = "range";
    public const string RouteQuery = "route";
    public const string StatusQuery = "status";
    public const string MinDurationQuery = "minDurationMs";
    public const string MaxDurationQuery = "maxDurationMs";
    public const string SortQuery = "sort";

    public const string DefaultRange = "24h";
    public const string DefaultSort = "recent";

    public static IReadOnlyList<string> Ranges { get; } = ["1h", "6h", "24h", "7d"];

    public static IReadOnlyList<string> Sorts { get; } = ["recent", "slowest"];

    public static IReadOnlyList<string> StatusFilters { get; } = ["error", "5xx", "4xx", "2xx", "ok"];

    public static string ParseRange(string? value) => MatchOrDefault(value, Ranges, DefaultRange);

    public static string ParseSort(string? value) => MatchOrDefault(value, Sorts, DefaultSort);

    public static string? ParseStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        if (StatusFilters.Contains(trimmed, StringComparer.Ordinal))
        {
            return trimmed;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code is >= 100 and <= 599)
        {
            return code.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    public static long? ParseNonNegativeLong(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0
            && parsed <= 3_600_000
                ? parsed
                : null;
    }

    public static string? ParseRoute(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length > 256 ? trimmed[..256] : trimmed;
    }

    public static string? ParseTraceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.Length != 32)
        {
            return null;
        }

        return trimmed.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f') ? trimmed : null;
    }

    public static string SortLabel(string sort) => sort switch
    {
        "slowest" => "Slowest first",
        "recent" => "Most recent",
        _ => sort,
    };

    public static string StatusFilterLabel(string status) => status switch
    {
        "error" => "Errors",
        "5xx" => "Server 5xx",
        "4xx" => "Client 4xx",
        "2xx" => "Success 2xx",
        "ok" => "OK",
        _ => status,
    };

    public static string SampleReasonLabel(string reason) => reason.ToLowerInvariant() switch
    {
        "error" => "Error",
        "slow" => "Slow (≥ 1 s)",
        "sample" => "Sampled (1%)",
        _ => reason,
    };

    public static string SampleReasonTone(string reason) => reason.ToLowerInvariant() switch
    {
        "error" => DashboardTones.Danger,
        "slow" => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public static string OutcomeLabel(string outcome) => outcome.ToLowerInvariant() switch
    {
        "ok" => "OK",
        "timeout" => "Timeout",
        "error" or "failed" => "Failed",
        _ => outcome,
    };

    public static string OutcomeTone(string outcome) => outcome.ToLowerInvariant() switch
    {
        "ok" or "hit" or "start" => DashboardTones.Ok,
        _ when int.TryParse(outcome, out var status) => StatusTone(status, null),
        "timeout" => DashboardTones.Warn,
        _ => DashboardTones.Danger,
    };

    public static string StatusTone(int? status, string? errorCode)
    {
        if (!string.IsNullOrEmpty(errorCode) || status >= 500)
        {
            return DashboardTones.Danger;
        }

        if (status >= 400)
        {
            return DashboardTones.Warn;
        }

        return status is >= 200 and < 400 ? DashboardTones.Ok : DashboardTones.Muted;
    }

    public static string ListUrl(
        string projectId,
        string app,
        string range = DefaultRange,
        string sort = DefaultSort,
        string? route = null,
        string? status = null,
        long? minDurationMs = null,
        long? maxDurationMs = null,
        string? tenantId = null) =>
        SectionUrl(
            projectId,
            app,
            ("tenantId", tenantId),
            (RangeQuery, range),
            (SortQuery, sort),
            (RouteQuery, route),
            (StatusQuery, status),
            (MinDurationQuery, minDurationMs?.ToString(CultureInfo.InvariantCulture)),
            (MaxDurationQuery, maxDurationMs?.ToString(CultureInfo.InvariantCulture)));

    public static string DetailUrl(string projectId, string app, string traceId, string range = DefaultRange) =>
        SectionUrl(projectId, app, (TraceQuery, traceId), (RangeQuery, range));

    public static string ExactTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture);

    private static string SectionUrl(string projectId, string app, params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        var url = new StringBuilder(DashboardTabs.PageUrl(AppsRoutes.Tab, projectId));
        Append(url, AppsRoutes.AppQuery, app);
        Append(url, AppsRoutes.SectionQuery, SectionKey);
        foreach (var (name, value) in extra)
        {
            if (value is { Length: > 0 })
            {
                Append(url, name, value);
            }
        }

        return url.ToString();
    }

    private static string MatchOrDefault(string? value, IReadOnlyList<string> allowed, string fallback)
    {
        if (value is { Length: > 0 })
        {
            foreach (var item in allowed)
            {
                if (string.Equals(item, value.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        return fallback;
    }

    private static void Append(StringBuilder url, string name, string value) =>
        url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append(Uri.EscapeDataString(name))
            .Append('=')
            .Append(Uri.EscapeDataString(value));
}

public sealed record AppTracesListFilters(
    string Range,
    string Sort,
    string? Route,
    string? Status,
    long? MinDurationMs,
    long? MaxDurationMs,
    AppTenantFilter? Tenant)
{
    public bool HasActiveFilter =>
        Tenant?.Id is not null
        || Route is { Length: > 0 }
        || Status is { Length: > 0 }
        || MinDurationMs is not null
        || MaxDurationMs is not null;
}

public sealed record AppTracesListModel(
    string ProjectId,
    string AppName,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    AppTracesListFilters Filters,
    AppTraceListResponse? Response,
    DashboardError? Error = null)
{
    public string ListUrl(string? range = null, string? sort = null, string? status = null, bool clearOptional = false) =>
        AppTracesRoutes.ListUrl(
            ProjectId,
            AppName,
            range ?? Filters.Range,
            sort ?? Filters.Sort,
            clearOptional ? null : Filters.Route,
            clearOptional ? status : status ?? Filters.Status,
            clearOptional ? null : Filters.MinDurationMs,
            clearOptional ? null : Filters.MaxDurationMs,
            clearOptional ? null : Filters.Tenant?.Id);

    public string TraceUrl(string traceId) =>
        AppTracesRoutes.DetailUrl(ProjectId, AppName, traceId, Filters.Range);

    public bool HasMissingServers => Response?.Coverage is { } c && (c.Missing.Count == 0 ? !c.Complete : c.Missing.Any(static node => node.Reason != FirstPaint.PendingReason));
}

public sealed record AppTraceWaterfallModel(
    string ProjectId,
    string AppName,
    string TraceId,
    string Range,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    AppTraceWaterfallResponse? Waterfall,
    DashboardError? Error = null)
{
    public string BackToListUrl => AppTracesRoutes.ListUrl(ProjectId, AppName, range: Range);

    public bool HasMissingServers => Waterfall?.Coverage is { } c && (!c.Complete || c.Missing.Count > 0);
}

public sealed record AppTracesSectionModel(
    AppTracesListModel? List = null,
    AppTraceWaterfallModel? Waterfall = null);
