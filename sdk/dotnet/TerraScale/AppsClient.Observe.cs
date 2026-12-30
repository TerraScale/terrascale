using System.Globalization;

namespace TerraScale;

public sealed partial class AppsClient
{
    public Task<AppErrorIssueListOutcome> ListIssuesAsync(
        string projectId,
        string app,
        AppErrorIssueListFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        if (filter?.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        }

        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/issues",
            ("tenantId", filter?.TenantId),
            ("status", filter?.Status),
            ("q", filter?.Query),
            ("release", filter?.Release),
            ("level", filter?.Level),
            ("source", filter?.Source),
            ("assignee", filter?.Assignee),
            ("sort", filter?.Sort),
            ("range", filter?.Range),
            ("limit", filter?.Limit?.ToString(CultureInfo.InvariantCulture)),
            ("cursor", filter?.Cursor));

        return _transport.GetAsync<AppErrorIssueListResponse, AppErrorIssueListOutcome>(
            path,
            SdkObserveJsonContext.Default.AppErrorIssueListResponse,
            static body => body,
            cancellationToken);
    }

    public Task<AppErrorIssueDetailOutcome> GetIssueAsync(
        string projectId,
        string app,
        string issueId,
        int limit = 20,
        string range = "24h",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);

        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/issues/{SdkPath.Segment(issueId)}",
            ("limit", limit.ToString(CultureInfo.InvariantCulture)),
            ("range", range));

        return _transport.GetAsync<AppErrorIssueDetailResponse, AppErrorIssueDetailOutcome>(
            path,
            SdkObserveJsonContext.Default.AppErrorIssueDetailResponse,
            static body => body,
            cancellationToken);
    }

    public Task<AppErrorIssueSummaryOutcome> UpdateIssueAsync(
        string projectId,
        string app,
        string issueId,
        UpdateAppErrorIssueRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueId);
        ArgumentNullException.ThrowIfNull(request);

        return _transport.SendBodyAsync<UpdateAppErrorIssueRequest, AppErrorIssueSummary, AppErrorIssueSummaryOutcome>(
            HttpMethod.Patch,
            $"{AppPath(projectId, app)}/issues/{SdkPath.Segment(issueId)}",
            request,
            SdkObserveJsonContext.Default.UpdateAppErrorIssueRequest,
            SdkObserveJsonContext.Default.AppErrorIssueSummary,
            static body => body,
            cancellationToken);
    }

    public Task<AppErrorIssueNoteOutcome> AddIssueNoteAsync(
        string projectId,
        string app,
        string issueId,
        string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueId);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);

        return _transport.SendBodyAsync<AddAppErrorIssueNoteRequest, AppErrorIssueNote, AppErrorIssueNoteOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/issues/{SdkPath.Segment(issueId)}/notes",
            new AddAppErrorIssueNoteRequest(body),
            SdkObserveJsonContext.Default.AddAppErrorIssueNoteRequest,
            SdkObserveJsonContext.Default.AppErrorIssueNote,
            static item => item,
            cancellationToken);
    }

    public Task<BulkAppErrorIssuesOutcome> BulkUpdateIssuesAsync(
        string projectId,
        string app,
        BulkAppErrorIssuesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfZero(request.IssueIds.Count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.IssueIds.Count, 100);

        return _transport.SendBodyAsync<BulkAppErrorIssuesRequest, BulkAppErrorIssuesResponse, BulkAppErrorIssuesOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/issues/bulk",
            request,
            SdkObserveJsonContext.Default.BulkAppErrorIssuesRequest,
            SdkObserveJsonContext.Default.BulkAppErrorIssuesResponse,
            static item => item,
            cancellationToken);
    }

    public Task<DeletedAppErrorIssueOutcome> DeleteIssueAsync(
        string projectId,
        string app,
        string issueId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issueId);

        return _transport.DeleteAsync<DeletedAppErrorIssueResponse, DeletedAppErrorIssueOutcome>(
            $"{AppPath(projectId, app)}/issues/{SdkPath.Segment(issueId)}",
            SdkObserveJsonContext.Default.DeletedAppErrorIssueResponse,
            static item => item,
            cancellationToken);
    }

    public Task<AppErrorAlertRuleOutcome> GetErrorAlertsAsync(
        string projectId,
        string app,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppErrorAlertRuleResponse, AppErrorAlertRuleOutcome>(
            $"{AppPath(projectId, app)}/error-alerts",
            SdkObserveJsonContext.Default.AppErrorAlertRuleResponse,
            static item => item,
            cancellationToken);

    public Task<AppErrorAlertRuleOutcome> PutErrorAlertsAsync(
        string projectId,
        string app,
        PutAppErrorAlertRuleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return _transport.SendBodyAsync<PutAppErrorAlertRuleRequest, AppErrorAlertRuleResponse, AppErrorAlertRuleOutcome>(
            HttpMethod.Put,
            $"{AppPath(projectId, app)}/error-alerts",
            request,
            SdkObserveJsonContext.Default.PutAppErrorAlertRuleRequest,
            SdkObserveJsonContext.Default.AppErrorAlertRuleResponse,
            static item => item,
            cancellationToken);
    }

    public Task<AppAnalyticsOutcome> GetAnalyticsAsync(
        string projectId,
        string app,
        string? range = null,
        string? from = null,
        string? to = null,
        CancellationToken cancellationToken = default)
    {
        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/analytics",
            ("range", range),
            ("from", from),
            ("to", to));

        return _transport.GetAsync<AppAnalyticsResponse, AppAnalyticsOutcome>(
            path,
            SdkObserveJsonContext.Default.AppAnalyticsResponse,
            static item => item,
            cancellationToken);
    }

    public Task<AppAnalyticsFunnelOutcome> GetAnalyticsFunnelAsync(
        string projectId,
        string app,
        string day,
        IReadOnlyList<string> steps,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(day);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentOutOfRangeException.ThrowIfZero(steps.Count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(steps.Count, 6);

        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/analytics/funnel",
            ("day", day),
            ("steps", string.Join(',', steps)));

        return _transport.GetAsync<AppAnalyticsFunnelResponse, AppAnalyticsFunnelOutcome>(
            path,
            SdkObserveJsonContext.Default.AppAnalyticsFunnelResponse,
            static item => item,
            cancellationToken);
    }

    public Task<AppTraceListOutcome> ListTracesAsync(
        string projectId,
        string app,
        AppTraceListFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        if (filter?.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        }

        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/traces",
            ("tenantId", filter?.TenantId),
            ("range", filter?.Range),
            ("from", filter?.From?.ToString("O", CultureInfo.InvariantCulture)),
            ("to", filter?.To?.ToString("O", CultureInfo.InvariantCulture)),
            ("route", filter?.Route),
            ("status", filter?.Status),
            ("minDurationMs", filter?.MinDurationMs?.ToString(CultureInfo.InvariantCulture)),
            ("maxDurationMs", filter?.MaxDurationMs?.ToString(CultureInfo.InvariantCulture)),
            ("sort", filter?.Sort),
            ("limit", filter?.Limit?.ToString(CultureInfo.InvariantCulture)));

        return _transport.GetAsync<AppTraceListResponse, AppTraceListOutcome>(
            path,
            SdkObserveJsonContext.Default.AppTraceListResponse,
            static item => item,
            cancellationToken);
    }

    public Task<AppTraceWaterfallOutcome> GetTraceAsync(
        string projectId,
        string app,
        string traceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(traceId);

        return _transport.GetAsync<AppTraceWaterfallResponse, AppTraceWaterfallOutcome>(
            $"{AppPath(projectId, app)}/traces/{SdkPath.Segment(traceId)}",
            SdkObserveJsonContext.Default.AppTraceWaterfallResponse,
            static item => item,
            cancellationToken);
    }

    public Task<AppCustomMetricsOutcome> GetCustomMetricsAsync(
        string projectId,
        string app,
        string? range = null,
        string? name = null,
        IReadOnlyList<string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/custom-metrics",
            ("range", range),
            ("name", name));

        if (tags is { Count: > 0 })
        {
            var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var extra = new string[tags.Count];
            for (var i = 0; i < tags.Count; i++)
            {
                extra[i] = $"tag={Uri.EscapeDataString(tags[i])}";
            }
            path = $"{path}{separator}{string.Join('&', extra)}";
        }

        return _transport.GetAsync<AppCustomMetricsResponse, AppCustomMetricsOutcome>(
            path,
            SdkObserveJsonContext.Default.AppCustomMetricsResponse,
            static item => item,
            cancellationToken);
    }
}
