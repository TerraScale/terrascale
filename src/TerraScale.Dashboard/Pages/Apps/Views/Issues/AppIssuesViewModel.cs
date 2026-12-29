using System.Globalization;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Issues;

public static class AppIssuesViewModel
{
    private const int DefaultListLimit = 25;
    private const int DefaultDetailEventsLimit = 20;
    private const int MaxProjectAppConcurrency = 4;

    public static async ValueTask<AppIssuesSectionModel> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var issueId = AppIssuesRoutes.ParseIssueId(context.View[AppIssuesRoutes.IssueQuery]);
        if (issueId is not null)
        {
            var detail = await LoadDetailAsync(context, issueId, cancellationToken);
            return new AppIssuesSectionModel(Detail: detail);
        }

        var list = await LoadListAsync(context, cancellationToken);
        return new AppIssuesSectionModel(List: list);
    }

    public static async ValueTask<AppIssuesListModel> LoadListAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var view = context.View;
        var filters = new AppIssuesListFilters(
            AppIssuesRoutes.ParseStatus(view[AppIssuesRoutes.StatusQuery]),
            AppIssuesRoutes.ParseRange(view[AppIssuesRoutes.RangeQuery]),
            AppIssuesRoutes.ParseSort(view[AppIssuesRoutes.SortQuery]),
            AppIssuesRoutes.CleanQuery(view[AppIssuesRoutes.SearchQuery]),
            AppIssuesRoutes.CleanQuery(view[AppIssuesRoutes.ReleaseQuery], 64),
            AppIssuesRoutes.ParseOptional(view[AppIssuesRoutes.LevelQuery], AppIssuesRoutes.Levels),
            AppIssuesRoutes.ParseOptional(view[AppIssuesRoutes.SourceQuery], AppIssuesRoutes.Sources),
            AppIssuesRoutes.CleanQuery(view[AppIssuesRoutes.AssigneeQuery], 128),
            AppIssuesRoutes.CleanQuery(view[AppIssuesRoutes.CursorQuery], 256),
            await AppTenantFilter.LoadAsync(context, cancellationToken));

        var sdkFilter = new AppErrorIssueListFilter(
            Status: filters.Status,
            Query: filters.Query,
            Release: filters.Release,
            Level: filters.Level,
            Source: filters.Source,
            Assignee: filters.Assignee,
            TenantId: filters.Tenant?.Id,
            Sort: filters.Sort,
            Range: filters.Range,
            Limit: DefaultListLimit,
            Cursor: filters.Cursor);

        var retryUrl = AppIssuesRoutes.ListUrl(
            context.ProjectId,
            context.App.Name,
            filters.Status,
            filters.Range,
            filters.Sort,
            filters.Query,
            filters.Release,
            filters.Level,
            filters.Source,
            filters.Assignee,
            filters.Cursor,
            filters.Tenant?.Id);

        var releases = context.App.Releases
            .Select(static r => r.Version)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return await context.Client.Apps.ListIssuesAsync(context.ProjectId, context.App.Name, sdkFilter, cancellationToken) switch
        {
            AppErrorIssueListResponse response => new AppIssuesListModel(
                context.ProjectId,
                context.App.Name,
                context.App.Version,
                releases,
                context.CanManage,
                context.Now,
                context.PageUrl,
                retryUrl,
                filters,
                response),
            ApiFailure failure => new AppIssuesListModel(
                context.ProjectId,
                context.App.Name,
                context.App.Version,
                releases,
                context.CanManage,
                context.Now,
                context.PageUrl,
                retryUrl,
                filters,
                null,
                DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<AppIssueDetailModel> LoadDetailAsync(
        AppSectionContext context,
        string issueId,
        CancellationToken cancellationToken)
    {
        var range = AppIssuesRoutes.ParseRange(context.View[AppIssuesRoutes.RangeQuery]);
        var selectedEvent = AppIssuesRoutes.ParseEventId(context.View[AppIssuesRoutes.EventQuery]);
        var retryUrl = AppIssuesRoutes.DetailUrl(context.ProjectId, context.App.Name, issueId, range, selectedEvent);

        return await context.Client.Apps.GetIssueAsync(context.ProjectId, context.App.Name, issueId, DefaultDetailEventsLimit, range, cancellationToken) switch
        {
            AppErrorIssueDetailResponse detail => new AppIssueDetailModel(
                context.ProjectId,
                context.App.Name,
                issueId,
                context.App.Version,
                range,
                selectedEvent,
                context.CanManage,
                context.Now,
                context.PageUrl,
                retryUrl,
                detail),
            ApiFailure failure => new AppIssueDetailModel(
                context.ProjectId,
                context.App.Name,
                issueId,
                context.App.Version,
                range,
                selectedEvent,
                context.CanManage,
                context.Now,
                context.PageUrl,
                retryUrl,
                null,
                DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<ProjectIssuesModel> LoadProjectIssuesAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        WorkspaceView view,
        DateTimeOffset now,
        bool hostingEnabled,
        CancellationToken cancellationToken)
    {
        var status = AppIssuesRoutes.ParseStatus(view[AppIssuesRoutes.StatusQuery]);
        var range = AppIssuesRoutes.ParseRange(view[AppIssuesRoutes.RangeQuery]);
        var rawAppFilter = view[AppIssuesRoutes.AppFilterQuery];
        var appFilter = AppsRoutes.IsValidName(rawAppFilter) ? rawAppFilter : null;
        var query = AppIssuesRoutes.CleanQuery(view[AppIssuesRoutes.SearchQuery]);
        var pageUrl = AppIssuesRoutes.ProjectIssuesUrl(projectId, status, range, appFilter, query);

        var canManage = false;
        if (initialProject?.Id == projectId)
        {
            canManage = initialProject.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        }
        else
        {
            switch (await client.Projects.GetProjectAsync(projectId, cancellationToken))
            {
                case ProjectInfo info:
                    canManage = info.Role is ProjectRoles.Owner or ProjectRoles.Admin;
                    break;
                case ApiFailure failure:
                    return new ProjectIssuesModel(projectId, status, range, appFilter, query, false, now, pageUrl, pageUrl, [], [], [], 0, 0, 0, null, DashboardErrorMapper.Map(failure));
            }
        }

        if (!hostingEnabled)
        {
            var disabled = DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null));
            return new ProjectIssuesModel(projectId, status, range, appFilter, query, false, now, pageUrl, pageUrl, [], [], [], 0, 0, 0, null, disabled);
        }

        IReadOnlyList<HostedReleaseAppInfo> apps = [];
        switch (await client.Apps.ListAsync(projectId, cancellationToken))
        {
            case HostedReleaseAppList list:
                apps = list.Items;
                break;
            case ApiFailure failure:
                return new ProjectIssuesModel(projectId, status, range, appFilter, query, canManage, now, pageUrl, pageUrl, [], [], [], 0, 0, 0, null, DashboardErrorMapper.Map(failure));
        }

        var appNames = apps.Select(static a => a.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray();
        var targets = appFilter is not null
            ? appNames.Where(n => string.Equals(n, appFilter, StringComparison.Ordinal)).ToArray()
            : appNames;

        var filter = new AppErrorIssueListFilter(
            Status: status,
            Query: query,
            Sort: "firstSeen",
            Range: range,
            Limit: 25);

        var rows = new List<ProjectIssueRow>();
        var failures = new List<ProjectIssueAppFailure>();
        long openTotal = 0;
        long resolvedTotal = 0;
        long ignoredTotal = 0;
        string? precision = null;

        using var gate = new SemaphoreSlim(MaxProjectAppConcurrency);
        var tasks = targets.Select(async appName =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var outcome = await client.Apps.ListIssuesAsync(projectId, appName, filter, cancellationToken);
                return (appName, outcome);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var results = await Task.WhenAll(tasks);
        foreach (var (appName, outcome) in results)
        {
            switch (outcome)
            {
                case AppErrorIssueListResponse response:
                    openTotal += response.CountsByStatus.Open;
                    resolvedTotal += response.CountsByStatus.Resolved;
                    ignoredTotal += response.CountsByStatus.Ignored;
                    precision ??= response.DistinctPrecision;
                    foreach (var item in response.Items)
                    {
                        rows.Add(new ProjectIssueRow(appName, item));
                    }

                    break;
                case ApiFailure failure:
                    failures.Add(new ProjectIssueAppFailure(appName, DashboardErrorMapper.Map(failure)));
                    break;
            }
        }

        var ordered = rows
            .OrderByDescending(static r => r.Issue.FirstSeen)
            .ThenByDescending(static r => r.Issue.LastSeen)
            .Take(100)
            .ToArray();

        return new ProjectIssuesModel(
            projectId,
            status,
            range,
            appFilter,
            query,
            canManage,
            now,
            pageUrl,
            pageUrl,
            appNames,
            ordered,
            failures,
            openTotal,
            resolvedTotal,
            ignoredTotal,
            precision);
    }

    public static async ValueTask<ConsoleCommandOutcome> UpdateIssueAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var app = form["app"];
        var issueId = AppIssuesRoutes.ParseIssueId(form["issueId"]);
        if (!AppsRoutes.IsValidName(app) || issueId is null)
        {
            return new ConsoleInvalid("Invalid issue", "Refresh Issues and try again.");
        }

        var intent = form["intent"].Trim();
        var activeVersion = AppIssuesRoutes.CleanQuery(form["activeVersion"], 64);
        var now = timeProvider.GetUtcNow();

        UpdateAppErrorIssueRequest request;
        string title;
        string message;

        switch (intent)
        {
            case "resolve":
                request = new UpdateAppErrorIssueRequest(Status: "resolved", ResolvedInRelease: activeVersion);
                title = "Issue resolved";
                message = activeVersion is { Length: > 0 }
                    ? $"Marked resolved for {AppFormat.ShortVersion(activeVersion)} and older releases."
                    : "Issue marked resolved.";
                break;
            case "resolve-next":
                request = new UpdateAppErrorIssueRequest(Status: "resolved", ResolvedInRelease: activeVersion);
                title = "Resolved in next release";
                message = activeVersion is { Length: > 0 }
                    ? $"Stays closed on {AppFormat.ShortVersion(activeVersion)}. Reopens automatically as a regression in a newer release."
                    : "Issue marked resolved until a newer release reports it.";
                break;
            case "reopen":
                request = new UpdateAppErrorIssueRequest(Status: "open");
                title = "Issue reopened";
                message = "The issue is open again.";
                break;
            case "ignore-forever":
                request = new UpdateAppErrorIssueRequest(Status: "ignored");
                title = "Issue ignored";
                message = "The issue is ignored until you reopen it.";
                break;
            case "ignore-next":
                request = new UpdateAppErrorIssueRequest(Status: "ignored", IgnoreRule: new AppErrorIgnoreRule(UntilNextRelease: true));
                title = "Issue ignored";
                message = "Ignored until a newer release reports this error.";
                break;
            case "ignore-24h":
                request = new UpdateAppErrorIssueRequest(Status: "ignored", IgnoreRule: new AppErrorIgnoreRule(UntilTime: now.AddHours(24)));
                title = "Issue ignored";
                message = "Ignored for 24 hours.";
                break;
            case "ignore-7d":
                request = new UpdateAppErrorIssueRequest(Status: "ignored", IgnoreRule: new AppErrorIgnoreRule(UntilTime: now.AddDays(7)));
                title = "Issue ignored";
                message = "Ignored for 7 days.";
                break;
            case "ignore-count":
                var rawCount = form["untilCount"].Trim();
                var count = long.TryParse(rawCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 1_000_000
                    ? parsed
                    : 100L;
                request = new UpdateAppErrorIssueRequest(Status: "ignored", IgnoreRule: new AppErrorIgnoreRule(UntilCount: count));
                title = "Issue ignored";
                message = $"Ignored for the next {DashboardFormat.Count(count)} occurrences.";
                break;
            case "assign":
                var assignee = form["assignee"].Trim();
                if (assignee.Length == 0)
                {
                    request = new UpdateAppErrorIssueRequest(ClearAssignee: true);
                    title = "Assignee cleared";
                    message = "This issue is now unassigned.";
                }
                else
                {
                    if (assignee.Length > 128)
                    {
                        return new ConsoleInvalid("Assignee too long", "Use 128 characters or fewer.");
                    }

                    request = new UpdateAppErrorIssueRequest(Assignee: assignee);
                    title = "Issue assigned";
                    message = "Updated the assignee.";
                }

                break;
            case "unassign":
                request = new UpdateAppErrorIssueRequest(ClearAssignee: true);
                title = "Assignee cleared";
                message = "This issue is now unassigned.";
                break;
            default:
                return new ConsoleInvalid("Unknown action", "Refresh Issues and pick a valid action.");
        }

        return await client.Apps.UpdateIssueAsync(projectId, app, issueId, request, cancellationToken) switch
        {
            AppErrorIssueSummary => new ConsoleApplied(null, DashboardTones.Ok, message, title),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> AddNoteAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"];
        var issueId = AppIssuesRoutes.ParseIssueId(form["issueId"]);
        var body = form["body"].Trim();
        if (!AppsRoutes.IsValidName(app) || issueId is null)
        {
            return new ConsoleInvalid("Invalid issue", "Refresh Issues and try again.");
        }

        if (body.Length == 0)
        {
            return new ConsoleInvalid("Write a note first", "Enter a short note before saving.");
        }

        if (body.Length > 4000)
        {
            return new ConsoleInvalid("Note too long", "Keep notes under 4,000 characters.");
        }

        return await client.Apps.AddIssueNoteAsync(projectId, app, issueId, body, cancellationToken) switch
        {
            AppErrorIssueNote => new ConsoleApplied(AppIssuesRoutes.NoteFormId, DashboardTones.Ok, "Note saved on this issue.", "Note added"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> BulkUpdateAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        IReadOnlyList<string> selectedIds,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var app = form["app"];
        if (!AppsRoutes.IsValidName(app))
        {
            return new ConsoleInvalid("Invalid app", "Refresh Issues and try again.");
        }

        var issueIds = selectedIds
            .Select(AppIssuesRoutes.ParseIssueId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(100)
            .ToArray();

        if (issueIds.Length == 0)
        {
            return new ConsoleInvalid("Select at least one issue", "Check one or more issues before running a bulk action.");
        }

        var activeVersion = AppIssuesRoutes.CleanQuery(form["activeVersion"], 64);
        var bulkAction = form["bulkAction"].Trim();
        var now = timeProvider.GetUtcNow();

        BulkAppErrorIssuesRequest request;
        string noun = issueIds.Length == 1 ? "issue" : "issues";
        string verb;
        switch (bulkAction)
        {
            case "resolve":
                request = new BulkAppErrorIssuesRequest(issueIds, Action: "update", Status: "resolved", ResolvedInRelease: activeVersion);
                verb = "resolved";
                break;
            case "ignore-next":
                request = new BulkAppErrorIssuesRequest(issueIds, Action: "update", Status: "ignored", IgnoreRule: new AppErrorIgnoreRule(UntilNextRelease: true));
                verb = "ignored until the next release";
                break;
            case "ignore-24h":
                request = new BulkAppErrorIssuesRequest(issueIds, Action: "update", Status: "ignored", IgnoreRule: new AppErrorIgnoreRule(UntilTime: now.AddHours(24)));
                verb = "ignored for 24 hours";
                break;
            case "ignore":
                request = new BulkAppErrorIssuesRequest(issueIds, Action: "update", Status: "ignored");
                verb = "ignored";
                break;
            case "reopen":
                request = new BulkAppErrorIssuesRequest(issueIds, Action: "update", Status: "open");
                verb = "reopened";
                break;
            default:
                return new ConsoleInvalid("Unknown bulk action", "Choose Resolve, Ignore, or Reopen.");
        }

        return await client.Apps.BulkUpdateIssuesAsync(projectId, app, request, cancellationToken) switch
        {
            BulkAppErrorIssuesResponse result => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                result.Missing.Count > 0
                    ? $"{DashboardFormat.Count(result.Updated)} {noun} {verb}. {DashboardFormat.Count(result.Missing.Count)} no longer existed."
                    : $"{DashboardFormat.Count(result.Updated)} {noun} {verb}.",
                "Bulk update applied"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> DeleteIssueAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"];
        var issueId = AppIssuesRoutes.ParseIssueId(form["issueId"]);
        var range = AppIssuesRoutes.ParseRange(form["range"]);
        if (!AppsRoutes.IsValidName(app) || issueId is null)
        {
            return new ConsoleInvalid("Invalid issue", "Refresh Issues and try again.");
        }

        return await client.Apps.DeleteIssueAsync(projectId, app, issueId, cancellationToken) switch
        {
            DeletedAppErrorIssueResponse => new ConsoleRedirected(AppIssuesRoutes.ListUrl(projectId, app, range: range)),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }
}
