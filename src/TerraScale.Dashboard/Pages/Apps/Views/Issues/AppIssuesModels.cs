using System.Text;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Issues;

public static class AppIssuesRoutes
{
    public const string SectionKey = "issues";
    public const string IssueQuery = "issue";
    public const string EventQuery = "event";
    public const string StatusQuery = "status";
    public const string SearchQuery = "q";
    public const string ReleaseQuery = "release";
    public const string LevelQuery = "level";
    public const string SourceQuery = "source";
    public const string AssigneeQuery = "assignee";
    public const string SortQuery = "sort";
    public const string RangeQuery = "range";
    public const string CursorQuery = "cursor";
    public const string AppFilterQuery = "filterApp";

    public const string UpdateAction = "issues-update";
    public const string NoteAction = "issues-note";
    public const string BulkAction = "issues-bulk";
    public const string DeleteAction = "issues-delete";

    public const string DistinctEstimateNote = "Counts above 32 are estimates, usually within 7%.";
    public const string DefaultStatus = "open";
    public const string DefaultSort = "lastSeen";
    public const string DefaultRange = "24h";
    public const string BulkFormId = "app-issues-bulk-form";
    public const string NoteFormId = "app-issue-note-form";
    public const string AssignFormId = "app-issue-assign-form";

    public static IReadOnlyList<string> Statuses { get; } = ["open", "resolved", "ignored", "all"];

    public static IReadOnlyList<string> Levels { get; } = ["error", "warn"];

    public static IReadOnlyList<string> Sources { get; } = ["auto", "telemetry", "browser"];

    public static IReadOnlyList<string> Sorts { get; } = ["lastSeen", "firstSeen", "count", "users"];

    public static IReadOnlyList<string> Ranges { get; } = ["1h", "6h", "24h", "7d", "30d"];

    public static string ParseStatus(string? value) => MatchOrDefault(value, Statuses, DefaultStatus);

    public static string ParseSort(string? value) => MatchOrDefault(value, Sorts, DefaultSort);

    public static string ParseRange(string? value) => MatchOrDefault(value, Ranges, DefaultRange);

    public static string? ParseOptional(string? value, IReadOnlyList<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        foreach (var item in allowed)
        {
            if (string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    public static string? ParseIssueId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length is < 1 or > 64)
        {
            return null;
        }

        return trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? trimmed : null;
    }

    public static string? ParseEventId(string? value) => ParseIssueId(value);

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

    public static string? CleanQuery(string? value, int maxLength = 128)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            trimmed = trimmed[..maxLength];
        }

        return trimmed;
    }

    public static string StatusLabel(string status) => status.ToLowerInvariant() switch
    {
        "open" => "Open",
        "resolved" => "Resolved",
        "ignored" => "Ignored",
        "all" => "All states",
        _ => "Unknown",
    };

    public static string StatusTone(string status) => status.ToLowerInvariant() switch
    {
        "open" => DashboardTones.Danger,
        "resolved" => DashboardTones.Ok,
        "ignored" => DashboardTones.Muted,
        _ => DashboardTones.Muted,
    };

    public static string LevelLabel(string level) => level.ToLowerInvariant() switch
    {
        "warn" or "warning" => "Warning",
        "error" => "Error",
        _ => level,
    };

    public static string LevelTone(string level) => level.ToLowerInvariant() switch
    {
        "error" or "fatal" or "critical" => DashboardTones.Danger,
        "warn" or "warning" => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public static string SourceLabel(string source) => source.ToLowerInvariant() switch
    {
        "auto" => "Automatic",
        "telemetry" => "Reported",
        "browser" => "Browser",
        _ => source,
    };

    public static string SortLabel(string sort) => sort switch
    {
        "lastSeen" => "Last seen",
        "firstSeen" => "First seen",
        "count" => "Most frequent",
        "users" => "Most users",
        _ => sort,
    };

    public static string OutcomeLabel(string outcome) => outcome.ToLowerInvariant() switch
    {
        "ok" => "OK",
        "error" or "failed" => "Failed",
        "timeout" => "Timeout",
        _ => outcome,
    };

    public static string OutcomeTone(string outcome) => outcome.ToLowerInvariant() switch
    {
        "ok" => DashboardTones.Ok,
        "timeout" => DashboardTones.Warn,
        _ => DashboardTones.Danger,
    };

    public static string ListUrl(
        string projectId,
        string app,
        string status = DefaultStatus,
        string range = DefaultRange,
        string sort = DefaultSort,
        string? query = null,
        string? release = null,
        string? level = null,
        string? source = null,
        string? assignee = null,
        string? cursor = null,
        string? tenantId = null) =>
        SectionUrl(
            projectId,
            app,
            SectionKey,
            (StatusQuery, status),
            ("tenantId", tenantId),
            (RangeQuery, range),
            (SortQuery, sort),
            (SearchQuery, query),
            (ReleaseQuery, release),
            (LevelQuery, level),
            (SourceQuery, source),
            (AssigneeQuery, assignee),
            (CursorQuery, cursor));

    public static string DetailUrl(
        string projectId,
        string app,
        string issueId,
        string range = DefaultRange,
        string? eventId = null) =>
        SectionUrl(
            projectId,
            app,
            SectionKey,
            (IssueQuery, issueId),
            (RangeQuery, range),
            (EventQuery, eventId));

    public static string TraceUrl(string projectId, string app, string traceId) =>
        SectionUrl(projectId, app, "traces", ("trace", traceId));

    public static string SectionUrl(
        string projectId,
        string app,
        string section,
        params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        var url = new StringBuilder(DashboardTabs.PageUrl(AppsRoutes.Tab, projectId));
        Append(url, AppsRoutes.AppQuery, app);
        Append(url, AppsRoutes.SectionQuery, section);
        foreach (var (name, value) in extra)
        {
            if (value is { Length: > 0 })
            {
                Append(url, name, value);
            }
        }

        return url.ToString();
    }

    public static string ProjectIssuesUrl(
        string projectId,
        string? status = null,
        string? range = null,
        string? appFilter = null,
        string? query = null)
    {
        var url = new StringBuilder(DashboardTabs.PageUrl(AppsRoutes.Tab, projectId));
        Append(url, AppsRoutes.PanelQuery, SectionKey);
        if (status is { Length: > 0 })
        {
            Append(url, StatusQuery, status);
        }

        if (range is { Length: > 0 })
        {
            Append(url, RangeQuery, range);
        }

        if (appFilter is { Length: > 0 })
        {
            Append(url, AppFilterQuery, appFilter);
        }

        if (query is { Length: > 0 })
        {
            Append(url, SearchQuery, query);
        }

        return url.ToString();
    }

    public static string ExactTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture);

    public static string BucketLabel(DateTimeOffset value, string range) => range switch
    {
        "1h" or "6h" or "24h" => value.ToUniversalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToUniversalTime().ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture),
    };

    public static string IgnoreRuleSummary(AppErrorIgnoreRule? rule, DateTimeOffset now)
    {
        if (rule is null)
        {
            return "Ignored indefinitely";
        }

        var parts = new List<string>(3);
        if (rule.UntilNextRelease == true)
        {
            parts.Add("until next release");
        }

        if (rule.UntilTime is { } untilTime)
        {
            parts.Add($"until {AppFormat.RelativeTime(untilTime, now)}");
        }

        if (rule.UntilCount is { } untilCount)
        {
            parts.Add($"for +{DashboardFormat.Count(untilCount)} events");
        }

        return parts.Count == 0 ? "Ignored indefinitely" : $"Ignored {string.Join(" · ", parts)}";
    }

    private static string MatchOrDefault(string? value, IReadOnlyList<string> allowed, string fallback) =>
        ParseOptional(value, allowed) ?? fallback;

    private static void Append(StringBuilder url, string name, string value) =>
        url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append(Uri.EscapeDataString(name))
            .Append('=')
            .Append(Uri.EscapeDataString(value));
}

public sealed record AppIssuesListFilters(
    string Status,
    string Range,
    string Sort,
    string? Query,
    string? Release,
    string? Level,
    string? Source,
    string? Assignee,
    string? Cursor,
    AppTenantFilter? Tenant)
{
    public bool HasActiveFilter =>
        Tenant?.Id is not null
        || !string.Equals(Status, AppIssuesRoutes.DefaultStatus, StringComparison.Ordinal)
        || Query is { Length: > 0 }
        || Release is { Length: > 0 }
        || Level is { Length: > 0 }
        || Source is { Length: > 0 }
        || Assignee is { Length: > 0 };
}

public sealed record AppIssuesListModel(
    string ProjectId,
    string AppName,
    string ActiveVersion,
    IReadOnlyList<string> AvailableReleases,
    bool CanManage,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    AppIssuesListFilters Filters,
    AppErrorIssueListResponse? Response,
    DashboardError? Error = null)
{
    public string BulkActionUrl => AppsRoutes.ActionUrl(ProjectId, AppIssuesRoutes.BulkAction);

    public string ListUrl(
        string? status = null,
        string? range = null,
        string? sort = null,
        string? query = null,
        string? release = null,
        string? level = null,
        string? source = null,
        string? assignee = null,
        string? cursor = null,
        bool clearOptional = false) =>
        AppIssuesRoutes.ListUrl(
            ProjectId,
            AppName,
            status ?? Filters.Status,
            range ?? Filters.Range,
            sort ?? Filters.Sort,
            clearOptional ? query : query ?? Filters.Query,
            clearOptional ? release : release ?? Filters.Release,
            clearOptional ? level : level ?? Filters.Level,
            clearOptional ? source : source ?? Filters.Source,
            clearOptional ? assignee : assignee ?? Filters.Assignee,
            cursor,
            clearOptional ? null : Filters.Tenant?.Id);

    public string IssueUrl(string issueId) =>
        AppIssuesRoutes.DetailUrl(ProjectId, AppName, issueId, Filters.Range);

    public bool HasMissingServers => Response?.Coverage is { } c && (c.Missing.Count == 0 ? !c.Complete : c.Missing.Any(static node => node.Reason != FirstPaint.PendingReason));
}

public sealed record AppIssueDetailModel(
    string ProjectId,
    string AppName,
    string IssueId,
    string ActiveVersion,
    string Range,
    string? SelectedEventId,
    bool CanManage,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    AppErrorIssueDetailResponse? Detail,
    DashboardError? Error = null)
{
    public string UpdateActionUrl => AppsRoutes.ActionUrl(ProjectId, AppIssuesRoutes.UpdateAction);

    public string NoteActionUrl => AppsRoutes.ActionUrl(ProjectId, AppIssuesRoutes.NoteAction);

    public string DeleteActionUrl => AppsRoutes.ActionUrl(ProjectId, AppIssuesRoutes.DeleteAction);

    public string BackToListUrl => AppIssuesRoutes.ListUrl(ProjectId, AppName, range: Range);

    public string RangeUrl(string range) => AppIssuesRoutes.DetailUrl(ProjectId, AppName, IssueId, range, SelectedEventId);

    public string EventUrl(string eventId) => AppIssuesRoutes.DetailUrl(ProjectId, AppName, IssueId, Range, eventId);

    public AppErrorEventDetail? SelectedEvent => Detail?.Events switch
    {
        null or { Count: 0 } => null,
        var events when SelectedEventId is { Length: > 0 } id =>
            events.FirstOrDefault(e => string.Equals(e.EventId, id, StringComparison.Ordinal)) ?? events[0],
        var events => events[0],
    };

    public string? SafeTraceUrl => SelectedEvent?.TraceId is { } raw
        && AppIssuesRoutes.ParseTraceId(raw) is { } valid
            ? AppIssuesRoutes.TraceUrl(ProjectId, AppName, valid)
            : null;

    public bool HasMissingServers => Detail?.Coverage is { } c && (!c.Complete || c.Missing.Count > 0);
}

public sealed record AppIssuesSectionModel(
    AppIssuesListModel? List = null,
    AppIssueDetailModel? Detail = null)
{
    public bool IsDetail => Detail is not null;
}

public sealed record ProjectIssueRow(
    string AppName,
    AppErrorIssueSummary Issue);

public sealed record ProjectIssueAppFailure(
    string AppName,
    DashboardError Error);

public sealed record ProjectIssuesModel(
    string ProjectId,
    string Status,
    string Range,
    string? AppFilter,
    string? Query,
    bool CanManage,
    DateTimeOffset Now,
    string PageUrl,
    string RetryUrl,
    IReadOnlyList<string> AppNames,
    IReadOnlyList<ProjectIssueRow> Items,
    IReadOnlyList<ProjectIssueAppFailure> PartialFailures,
    long OpenTotal,
    long ResolvedTotal,
    long IgnoredTotal,
    string? DistinctPrecision,
    DashboardError? Error = null)
{
    public string FilterUrl(string? status = null, string? range = null, string? appFilter = null, string? query = null, bool clearApp = false, bool clearQuery = false) =>
        AppIssuesRoutes.ProjectIssuesUrl(
            ProjectId,
            status ?? Status,
            range ?? Range,
            clearApp ? null : appFilter ?? AppFilter,
            clearQuery ? null : query ?? Query);

    public string IssueUrl(string appName, string issueId) =>
        AppIssuesRoutes.DetailUrl(ProjectId, appName, issueId, Range);

    public string AppIssuesUrl(string appName) =>
        AppIssuesRoutes.ListUrl(ProjectId, appName, status: Status, range: Range);
}
