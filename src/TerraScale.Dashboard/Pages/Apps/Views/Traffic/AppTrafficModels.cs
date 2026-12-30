using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traffic;

public static class AppTrafficRoutes
{
    public const string RangeQuery = "range";
    public const string ReleaseQuery = "release";
    public const string DefaultRange = "1h";
    public const string AlertsAction = "alerts";
    public const string AlertsFormId = "app-alerts-form";
    public const long MinLatencySamples = 20;

    public static IReadOnlyList<string> Ranges { get; } = ["1h", "6h", "24h", "7d", "30d", "90d"];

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

    public static string? ParseRelease(string? value) =>
        AppsRoutes.IsValidVersion(value) ? value : null;

    public static IReadOnlyList<string> WiderRanges(string current)
    {
        var index = -1;
        for (var i = 0; i < Ranges.Count; i++)
        {
            if (string.Equals(Ranges[i], current, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        return index < 0 || index >= Ranges.Count - 1
            ? []
            : [.. Ranges.Skip(index + 1).Take(3)];
    }

    public static string RangeLabel(string range) => range switch
    {
        "1h" => "Last hour",
        "6h" => "Last 6 hours",
        "24h" => "Last 24 hours",
        "7d" => "Last 7 days",
        "30d" => "Last 30 days",
        "90d" => "Last 90 days",
        _ => range,
    };

    public static string StepLabel(long stepSeconds) => stepSeconds switch
    {
        <= 0 => "auto",
        < 60 => $"{stepSeconds}s buckets",
        < 3600 => $"{stepSeconds / 60}m buckets",
        < 86400 => $"{stepSeconds / 3600}h buckets",
        _ => $"{stepSeconds / 86400}d buckets",
    };
}

public sealed record AppAlertStateSummary(
    string Kind,
    string Label,
    string State,
    DateTimeOffset? Since,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastRecoveredAt,
    double? TriggeredValue,
    double? LastValue,
    double? LastLimit,
    DateTimeOffset? UpdatedAt);

public sealed record AppAlertsModel(
    string ProjectId,
    string AppName,
    string PageUrl,
    bool CanManage,
    DateTimeOffset Now,
    AppAlertRuleResponse? Rule = null,
    DashboardError? Error = null,
    IReadOnlyList<AppAlertStateSummary>? States = null,
    DateTimeOffset? LastAlertAt = null)
{
    public string SaveUrl => AppsRoutes.ActionUrl(ProjectId, AppTrafficRoutes.AlertsAction);

    public bool IsEnabled => Rule?.Enabled ?? false;

    public bool IsConfigured => Rule?.Configured ?? false;

    public double ErrorRatePercent => (Rule?.ErrorRateLimit ?? 0.05) * 100d;

    public double P95DurationMsLimit => Rule?.P95DurationMsLimit ?? 2000d;

    public long MinRequests => Rule?.MinRequests ?? 20;

    public int SustainedMinutes => Rule?.SustainedMinutes ?? 5;

    public int RecoveryMinutes => Rule?.RecoveryMinutes ?? 2;

    public bool DeadLetterEnabled => Rule?.DeadLetterEnabled ?? false;

    public bool EmailEnabled => Rule?.EmailEnabled ?? true;

    public bool WebhookEnabled => Rule?.WebhookEnabled ?? true;

    public string OverallStatusLabel => Rule switch
    {
        null => "Unavailable",
        { Enabled: false } => "Off",
        _ when States is { Count: > 0 } s && s.Any(static x => x.State == "firing") => "Firing",
        _ when States is { Count: > 0 } s && s.Any(static x => x.State == "recovering") => "Recovering",
        _ when States is { Count: > 0 } s && s.All(static x => x.State == "unknown") => "Unknown",
        _ when States is { Count: > 0 } => "OK",
        _ => "Enabled",
    };

    public string OverallStatusTone => Rule switch
    {
        null => DashboardTones.Muted,
        { Enabled: false } => DashboardTones.Muted,
        _ when States is { Count: > 0 } s && s.Any(static x => x.State == "firing") => DashboardTones.Danger,
        _ when States is { Count: > 0 } s && s.Any(static x => x.State == "recovering") => DashboardTones.Warn,
        _ when States is { Count: > 0 } s && s.All(static x => x.State == "unknown") => DashboardTones.Muted,
        _ => DashboardTones.Ok,
    };

    public static AppAlertsModel FromRule(
        string projectId,
        string appName,
        string pageUrl,
        bool canManage,
        DateTimeOffset now,
        AppAlertRuleResponse rule)
    {
        IReadOnlyList<AppAlertStateSummary>? states = null;
        DateTimeOffset? lastAlertAt = null;
        if (rule.States is { Count: > 0 } raw)
        {
            var mapped = new AppAlertStateSummary[raw.Count];
            for (var i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                mapped[i] = new AppAlertStateSummary(
                    item.Kind,
                    KindLabel(item.Kind),
                    item.State,
                    item.Since,
                    item.LastStartedAt,
                    item.LastRecoveredAt,
                    item.TriggeredValue,
                    item.LastValue,
                    item.LastLimit,
                    item.UpdatedAt);
                if (item.LastStartedAt is { } started && (lastAlertAt is null || started > lastAlertAt))
                {
                    lastAlertAt = started;
                }
            }

            states = mapped;
        }

        return new AppAlertsModel(
            projectId,
            appName,
            pageUrl,
            canManage,
            now,
            Rule: rule,
            States: states,
            LastAlertAt: lastAlertAt);
    }

    private static string KindLabel(string kind) => kind switch
    {
        "error_rate" => "Error rate",
        "p95_duration" => "Response time (p95)",
        "dead_letter" => "Failed background messages",
        _ => kind,
    };
}

public sealed record AppTrafficModel(
    string ProjectId,
    string AppName,
    string ActiveVersion,
    string Range,
    string? SelectedRelease,
    bool CanManage,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    AppMetricsResponse? Metrics,
    AppAlertsModel Alerts,
    DashboardError? Error = null)
{
    public bool LongLived { get; init; }

    public string RangeUrl(string range) =>
        AppsRoutes.AppUrl(ProjectId, AppName, AppSection.Traffic, (AppTrafficRoutes.RangeQuery, range), (AppTrafficRoutes.ReleaseQuery, SelectedRelease));

    public string ReleaseUrl(string? release) =>
        AppsRoutes.AppUrl(ProjectId, AppName, AppSection.Traffic, (AppTrafficRoutes.RangeQuery, Range), (AppTrafficRoutes.ReleaseQuery, release));

    public bool HasAnyTraffic => Metrics?.Totals is { } t
        && (t.Requests > 0 || t.BackgroundRuns > 0 || t.DeadLetters > 0 || t.ActiveStreams > 0 || t.ActiveSockets > 0);

    public bool HasMissingServers => Metrics?.Coverage is { } c && (c.Missing.Count == 0 ? !c.Complete : c.Missing.Any(static node => node.Reason != FirstPaint.PendingReason));

    public bool HasLatency => Metrics?.Totals.DurationMs.Samples >= AppTrafficRoutes.MinLatencySamples;

    public string ErrorTone
    {
        get
        {
            if (Metrics?.Totals is not { } totals || totals.Errors == 0)
            {
                return DashboardTones.Ok;
            }

            var severe = totals.ErrorsByKind.Server + totals.ErrorsByKind.Timeout + totals.ErrorsByKind.Fault;
            return severe > 0 && totals.ErrorRate >= 0.05 ? DashboardTones.Danger : DashboardTones.Warn;
        }
    }
}

public sealed record AppRegistryModel(
    string ProjectId,
    string PageUrl,
    DateTimeOffset Now,
    string? SelectedTenant,
    IReadOnlyList<TenantInfo> Tenants,
    AppRegistryResponse? Registry,
    DashboardError? Error = null)
{
    public string FilterUrl(string? tenant)
    {
        var baseUrl = AppsRoutes.ListUrl(ProjectId, AppsListPanel.Registry);
        return AppDisplayFormat.AppendQuery(baseUrl, (AppsRoutes.TenantQuery, tenant));
    }

    public int TotalMenuItems => Registry?.Apps.Sum(static a => a.Menu.Count) ?? 0;

    public int TotalPermissions => Registry?.Apps.Sum(static a => a.Permissions.Count) ?? 0;

    public int TotalTools => Registry?.Apps.Sum(static a => a.Tools.Count) ?? 0;
}
