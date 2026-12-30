using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Analytics;

public sealed record AppObservabilityFlags(bool Errors, bool Browser, bool Analytics);

public sealed record AppVitalRating(string Label, string Tone, string ThresholdText, string ValueText, long Samples);

public static class AppAnalyticsRoutes
{
    public const string SectionKey = "analytics";
    public const string RangeQuery = "range";
    public const string FunnelStepsQuery = "steps";
    public const string FunnelDayQuery = "day";
    public const string DefaultRange = "7d";
    public const int MaxFunnelSteps = 6;

    public const string PrivacyNote =
        "Visitors are counted per UTC day without cookies, local storage, or saved IP addresses. The daily counting key is destroyed at day end, so visitors cannot be followed across days. Do Not Track and Global Privacy Control are respected.";

    public const string EnableManifestSnippet =
        """
        {
          "observability": {
            "errors": true,
            "browser": true,
            "analytics": true
          }
        }
        """;

    public static IReadOnlyList<string> Ranges { get; } = ["1d", "7d", "30d", "90d", "13m"];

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

    public static string RangeLabel(string range) => range switch
    {
        "1d" => "Today",
        "7d" => "7 days",
        "30d" => "30 days",
        "90d" => "90 days",
        "13m" => "13 months",
        _ => range,
    };

    public static string TodayDay(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string ParseDay(string? value, DateTimeOffset now)
    {
        if (value is { Length: 10 }
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return TodayDay(now);
    }

    public static IReadOnlyList<string> ParseFunnelSteps(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(Math.Min(parts.Length, MaxFunnelSteps));
        foreach (var part in parts)
        {
            if (result.Count >= MaxFunnelSteps)
            {
                break;
            }

            if (part.StartsWith("page:", StringComparison.OrdinalIgnoreCase) && part.Length > 5)
            {
                result.Add("page:" + part[5..].Trim());
            }
            else if (part.StartsWith("event:", StringComparison.OrdinalIgnoreCase) && part.Length > 6)
            {
                result.Add("event:" + part[6..].Trim());
            }
        }

        return result;
    }

    public static AppObservabilityFlags ReadFlags(HostedReleaseAppInfo app)
    {
        var active = app.Releases.FirstOrDefault(r => string.Equals(r.Version, app.Version, StringComparison.Ordinal))
            ?? (app.Releases.Count > 0 ? app.Releases[0] : null);

        if (active?.Manifest is not { ValueKind: JsonValueKind.Object } root)
        {
            return new AppObservabilityFlags(Errors: true, Browser: false, Analytics: false);
        }

        if (!root.TryGetProperty("observability", out var obs) || obs.ValueKind != JsonValueKind.Object)
        {
            return new AppObservabilityFlags(Errors: true, Browser: false, Analytics: false);
        }

        var errors = !obs.TryGetProperty("errors", out var e) || e.ValueKind != JsonValueKind.False;
        var browser = obs.TryGetProperty("browser", out var b) && b.ValueKind == JsonValueKind.True;
        var analytics = obs.TryGetProperty("analytics", out var a) && a.ValueKind == JsonValueKind.True;
        return new AppObservabilityFlags(errors, browser, analytics);
    }

    public static AppVitalRating RateLcp(AppAnalyticsVitalMetric metric)
    {
        if (metric.Samples <= 0 || metric.P75 is not { } value || !double.IsFinite(value))
        {
            return new AppVitalRating("No data", DashboardTones.Muted, "Good <= 2.5 s · Fair <= 4 s · Poor > 4 s", "—", 0);
        }

        var (label, tone) = value switch
        {
            <= 2500d => ("Good", DashboardTones.Ok),
            <= 4000d => ("Fair", DashboardTones.Warn),
            _ => ("Poor", DashboardTones.Danger),
        };
        return new AppVitalRating(label, tone, "Good <= 2.5 s · Fair <= 4 s · Poor > 4 s", AppFormat.Duration(value), metric.Samples);
    }

    public static AppVitalRating RateInp(AppAnalyticsVitalMetric metric)
    {
        if (metric.Samples <= 0 || metric.P75 is not { } value || !double.IsFinite(value))
        {
            return new AppVitalRating("No data", DashboardTones.Muted, "Good <= 200 ms · Fair <= 500 ms · Poor > 500 ms", "—", 0);
        }

        var (label, tone) = value switch
        {
            <= 200d => ("Good", DashboardTones.Ok),
            <= 500d => ("Fair", DashboardTones.Warn),
            _ => ("Poor", DashboardTones.Danger),
        };
        return new AppVitalRating(label, tone, "Good <= 200 ms · Fair <= 500 ms · Poor > 500 ms", AppFormat.Duration(value), metric.Samples);
    }

    public static AppVitalRating RateCls(AppAnalyticsVitalMetric metric)
    {
        if (metric.Samples <= 0 || metric.P75 is not { } value || !double.IsFinite(value))
        {
            return new AppVitalRating("No data", DashboardTones.Muted, "Good <= 0.1 · Fair <= 0.25 · Poor > 0.25", "—", 0);
        }

        var (label, tone) = value switch
        {
            <= 0.1d => ("Good", DashboardTones.Ok),
            <= 0.25d => ("Fair", DashboardTones.Warn),
            _ => ("Poor", DashboardTones.Danger),
        };
        return new AppVitalRating(label, tone, "Good <= 0.1 · Fair <= 0.25 · Poor > 0.25", value.ToString("0.###", CultureInfo.InvariantCulture), metric.Samples);
    }

    public static string ShortDay(string isoDay) =>
        isoDay.Length == 10 ? isoDay[5..] : isoDay;

    public static string Percent(double ratio) =>
        double.IsFinite(ratio) ? Math.Clamp(ratio * 100d, 0d, 100d).ToString("0.#", CultureInfo.InvariantCulture) + "%" : "0%";

    public static string PageUrl(string projectId, string app, string range, string? funnelDay = null, string? funnelSteps = null)
    {
        var url = new StringBuilder(DashboardTabs.PageUrl(AppsRoutes.Tab, projectId));
        Append(url, AppsRoutes.AppQuery, app);
        Append(url, AppsRoutes.SectionQuery, SectionKey);
        Append(url, RangeQuery, range);
        if (funnelDay is { Length: > 0 })
        {
            Append(url, FunnelDayQuery, funnelDay);
        }

        if (funnelSteps is { Length: > 0 })
        {
            Append(url, FunnelStepsQuery, funnelSteps);
        }

        return url.ToString();
    }

    public static string ExactTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static void Append(StringBuilder url, string name, string value) =>
        url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append(Uri.EscapeDataString(name))
            .Append('=')
            .Append(Uri.EscapeDataString(value));
}

public sealed record AppAnalyticsModel(
    string ProjectId,
    string AppName,
    string Range,
    string FunnelDay,
    string FunnelStepsRaw,
    IReadOnlyList<string> FunnelSteps,
    AppObservabilityFlags Flags,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    AppAnalyticsResponse? Analytics,
    AppAnalyticsFunnelResponse? Funnel,
    DashboardError? Error = null,
    DashboardError? FunnelError = null)
{
    public string RangeUrl(string range) =>
        AppAnalyticsRoutes.PageUrl(ProjectId, AppName, range, FunnelDay, FunnelStepsRaw);

    public bool HasMissingServers => Analytics?.Coverage is { } c && (c.Missing.Count == 0 ? !c.Complete : c.Missing.Any(static node => node.Reason != FirstPaint.PendingReason));

    public bool HasAnyTraffic => Analytics?.Totals is { } t && (t.PageViews > 0 || t.Visitors > 0 || t.Events > 0);

    public bool IsAnalyticsOff => !Flags.Analytics;
}
