using System.Globalization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal static class AppErrorEndpointSupport
{
    internal const string IssuesRoute = "/projects/{projectId}/apps/{app}/issues";
    internal const string IssueRoute = "/projects/{projectId}/apps/{app}/issues/{issueId}";
    internal const string IssueNotesRoute = "/projects/{projectId}/apps/{app}/issues/{issueId}/notes";
    internal const string IssuesBulkRoute = "/projects/{projectId}/apps/{app}/issues/bulk";
    internal const string AuditTarget = "app_error_issue";

    internal static async ValueTask<string> ActorAsync(HttpContext context, RequestAuth auth, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(context, cancellationToken).ConfigureAwait(false) switch
        {
            AuthenticatedUser user => $"user:{user.UserId}",
            AuthenticatedApiKey apiKey => $"key:{apiKey.KeyId}",
            UnauthorizedCaller => "unknown",
        };
}

internal sealed class ListAppErrorIssuesEndpoint(
    RequestAuth auth,
    FirstPaintReads reads,
    AppReleaseStore? releases = null,
    AppErrorCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppErrorEndpointSupport.IssuesRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List and search app error issues");
        Description("Lists grouped error issues for a hosted app with cluster-merged counts, affected users and tenants, trends, and peer coverage. Requires Viewer, or apps:read or metrics:read for API keys.");
        QueryParameter("status", "Filter by status: open (default), resolved, ignored, or all.", JsonSchemaType.String);
        QueryParameter("q", "Free-text search over type, title, culprit, fingerprint, release, assignee, and notes.", JsonSchemaType.String);
        QueryParameter("release", "Optional release version filter.", JsonSchemaType.String);
        QueryParameter("level", "Optional level filter: error or warn.", JsonSchemaType.String);
        QueryParameter("source", "Optional source filter: auto, telemetry, or browser.", JsonSchemaType.String);
        QueryParameter("tenantId", "Only issues with a retained event for this tenant. Counts and trends remain app-wide.", JsonSchemaType.String);
        QueryParameter("assignee", "Optional assignee filter or 'unassigned'.", JsonSchemaType.String);
        QueryParameter("sort", "Sort order: lastSeen (default), firstSeen, count, or users.", JsonSchemaType.String);
        QueryParameter("range", "Trend window: 1h, 6h, 24h (default), 7d, or 30d.", JsonSchemaType.String);
        QueryParameter("limit", "Page size from 1 to 100 (default 25).", JsonSchemaType.Integer);
        QueryParameter("cursor", "Pagination cursor from a previous response.", JsonSchemaType.String);
        Produces<AppErrorIssueListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || cluster is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await ListAsync(granted.Project.Id, releases, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ListAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppErrorCluster errorCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var q = HttpContext.Request.Query;
        var limit = 25;
        if (q.TryGetValue("limit", out var rawLimit) && !string.IsNullOrWhiteSpace(rawLimit.ToString()))
        {
            if (!int.TryParse(rawLimit.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_limit", "limit must be between 1 and 100.");
            }
        }

        var status = q["status"].ToString();
        if (!string.IsNullOrWhiteSpace(status) && status is not ("open" or "resolved" or "ignored" or "all"))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_status", "status must be open, resolved, ignored, or all.");
        }

        var tenantId = q["tenantId"].FirstOrDefault();
        if (q.ContainsKey("tenantId") && (q["tenantId"].Count != 1 || string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_filter", "Provide one tenant ID.");
        }

        var listQuery = new AppErrorListQuery(
            TenantId: tenantId,
            Status: string.IsNullOrWhiteSpace(status) ? null : status,
            Search: q["q"].ToString(),
            Release: q["release"].ToString(),
            Level: q["level"].ToString(),
            Source: q["source"].ToString(),
            Assignee: q["assignee"].ToString(),
            Sort: q["sort"].ToString(),
            Range: q["range"].ToString(),
            Limit: limit,
            Cursor: q["cursor"].ToString());

        return await reads.ReadAsync(
            HttpContext,
            (askPeers, token) => errorCluster.ListIssuesAsync(key, listQuery, askPeers, token),
            static outcome => outcome is AppErrorIssueListResponse,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppErrorIssueListResponse response => Results.Json(response, ServerJson.Options),
            AppErrorInvalidRequest invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppErrorStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppErrorIssueEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppErrorCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppErrorEndpointSupport.IssueRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app error issue with sampled events");
        Description("Returns one grouped error issue, its notes, trend, and cluster-merged sampled events with stack frames, log lines, and host calls. Names any servers that did not answer.");
        QueryParameter("limit", "Number of sampled events from 1 to 100 (default 20).", JsonSchemaType.Integer);
        QueryParameter("range", "Trend window: 1h, 6h, 24h (default), 7d, or 30d.", JsonSchemaType.String);
        Produces<AppErrorIssueDetailResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || cluster is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await GetAsync(granted.Project.Id, releases, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> GetAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppErrorCluster errorCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        var issueId = DatabaseAccess.RouteValue(HttpContext, "issueId");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var q = HttpContext.Request.Query;
        var limit = 20;
        if (q.TryGetValue("limit", out var rawLimit) && !string.IsNullOrWhiteSpace(rawLimit.ToString()))
        {
            if (!int.TryParse(rawLimit.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_limit", "limit must be between 1 and 100.");
            }
        }

        var range = q["range"].ToString();
        return await errorCluster.GetIssueDetailAsync(key, issueId, string.IsNullOrWhiteSpace(range) ? null : range, limit, cancellationToken).ConfigureAwait(false) switch
        {
            AppErrorIssueDetailResponse response => Results.Json(response, ServerJson.Options),
            AppErrorNotFound notFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "issue_not_found", notFound.Message),
            AppErrorInvalidRequest invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppErrorStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class UpdateAppErrorIssueEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppErrorIssueStore? issueStore = null,
    AppErrorCluster? cluster = null) : Endpoint<UpdateErrorIssueRequest, IResult>
{
    public override void Configure()
    {
        Patch(AppErrorEndpointSupport.IssueRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Update error issue state, assignee, or ignore rule");
        Description("Updates replicated issue state (open, resolved, ignored), assignee, resolved release, or ignore rule. Requires Admin, or apps:deploy for API keys.");
        Produces<AppErrorIssueDetailResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateErrorIssueRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || issueStore is null || cluster is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await UpdateAsync(granted.Project.Id, request, releases, issueStore, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> UpdateAsync(
        string projectId,
        UpdateErrorIssueRequest request,
        AppReleaseStore releaseStore,
        AppErrorIssueStore issues,
        AppErrorCluster errorCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        var issueId = DatabaseAccess.RouteValue(HttpContext, "issueId");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        if (!ErrorGrouping.IsValidFingerprint(issueId))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_issue", "Issue id must be a 32-character lowercase hex fingerprint.");
        }

        if (request.Validate() is { } validationError)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", validationError);
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var loaded = await issues.GetAsync(key, issueId, cancellationToken).ConfigureAwait(false);
        if (loaded is AppErrorNotFound notFound)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "issue_not_found", notFound.Message);
        }

        if (loaded is AppErrorStorageFailure loadFailure)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", loadFailure.Message);
        }

        var totalCount = request.Status == ErrorIssueStatuses.Ignored && request.IgnoreRule?.UntilCount is not null
            ? await errorCluster.ReadClusterIssueCountAsync(key, issueId, cancellationToken).ConfigureAwait(false)
            : 0L;
        var actor = await AppErrorEndpointSupport.ActorAsync(HttpContext, auth, cancellationToken).ConfigureAwait(false);
        AppErrorIssueRecord? updated = null;
        AppErrorStorageFailure? saveErr = null;
        switch (await issues.UpdateStateAsync(key, issueId, request, totalCount, actor, cancellationToken).ConfigureAwait(false))
        {
            case AppErrorIssueRecord rec:
                updated = rec;
                break;
            case AppErrorStorageFailure saveFailure:
                saveErr = saveFailure;
                break;
        }
        if (updated is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", saveErr!.Value.Message);
        }
        var detail = await errorCluster.GetIssueDetailAsync(key, issueId, null, 20, cancellationToken).ConfigureAwait(false);
        IResult okResult = detail switch
        {
            AppErrorIssueDetailResponse d => Results.Json(d.Issue, ServerJson.Options),
            AppErrorNotFound => Results.Json(updated, ServerJson.Options),
            AppErrorInvalidRequest => Results.Json(updated, ServerJson.Options),
            AppErrorStorageFailure => Results.Json(updated, ServerJson.Options),
        };

        return await audit.RecordedAsync(
            HttpContext,
            okResult,
            key.ProjectId,
            "app_error_issue.updated",
            AppErrorEndpointSupport.AuditTarget,
            $"{key.Name}/{issueId}",
            AuditStore.Details(("status", updated.Status), ("assignee", updated.Assignee ?? string.Empty))).ConfigureAwait(false);
    }
}

internal sealed class AddAppErrorIssueNoteEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppErrorIssueStore? issueStore = null) : Endpoint<CreateErrorIssueNoteRequest, IResult>
{
    public override void Configure()
    {
        Post(AppErrorEndpointSupport.IssueNotesRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Add a note to an error issue");
        Description("Appends a scrubbed note to a replicated error issue. Requires Admin, or apps:deploy for API keys.");
        Produces<AppErrorIssueNote>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateErrorIssueNoteRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || issueStore is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await AddNoteAsync(granted.Project.Id, request, releases, issueStore, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> AddNoteAsync(
        string projectId,
        CreateErrorIssueNoteRequest request,
        AppReleaseStore releaseStore,
        AppErrorIssueStore issues,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        var issueId = DatabaseAccess.RouteValue(HttpContext, "issueId");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        if (!ErrorGrouping.IsValidFingerprint(issueId))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_issue", "Issue id must be a 32-character lowercase hex fingerprint.");
        }

        if (request.Validate() is { } validationError)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", validationError);
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var loaded = await issues.GetAsync(key, issueId, cancellationToken).ConfigureAwait(false);
        if (loaded is AppErrorNotFound notFound)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "issue_not_found", notFound.Message);
        }

        if (loaded is AppErrorStorageFailure loadFailure)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", loadFailure.Message);
        }

        var actor = await AppErrorEndpointSupport.ActorAsync(HttpContext, auth, cancellationToken).ConfigureAwait(false);
        return await issues.AddNoteAsync(key, issueId, request.Body, actor, cancellationToken).ConfigureAwait(false) switch
        {
            AppErrorIssueRecord saved => await audit.RecordedAsync(
                HttpContext,
                Results.Json(saved.Notes[^1], ServerJson.Options, statusCode: StatusCodes.Status201Created),
                key.ProjectId,
                "app_error_issue.note_added",
                AppErrorEndpointSupport.AuditTarget,
                $"{key.Name}/{issueId}").ConfigureAwait(false),
            AppErrorStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class BulkUpdateAppErrorIssuesEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppErrorIssueStore? issueStore = null,
    AppErrorStore? localStore = null,
    AppErrorCluster? cluster = null) : Endpoint<BulkUpdateErrorIssuesRequest, IResult>
{
    public override void Configure()
    {
        Post(AppErrorEndpointSupport.IssuesBulkRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Bulk update or delete error issues");
        Description("Changes state, assignee, or ignore rules for up to 100 issues at once, or deletes them in bulk. Requires Admin, or apps:deploy for API keys.");
        Produces<BulkUpdateErrorIssuesResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(BulkUpdateErrorIssuesRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || issueStore is null || localStore is null || cluster is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await BulkAsync(granted.Project.Id, request, releases, issueStore, localStore, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> BulkAsync(
        string projectId,
        BulkUpdateErrorIssuesRequest request,
        AppReleaseStore releaseStore,
        AppErrorIssueStore issues,
        AppErrorStore local,
        AppErrorCluster errorCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        if (request.Validate() is { } validationError)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", validationError);
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missingApp)
        {
            return AppEndpointSupport.Error(missingApp);
        }

        var action = string.IsNullOrWhiteSpace(request.Action) ? "update" : request.Action.Trim().ToLowerInvariant();
        var actor = await AppErrorEndpointSupport.ActorAsync(HttpContext, auth, cancellationToken).ConfigureAwait(false);
        var updated = 0;
        var deleted = 0;
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < request.IssueIds.Count; i++)
        {
            var fp = request.IssueIds[i];
            if (!seen.Add(fp))
            {
                continue;
            }

            if (action == "delete")
            {
                var delDoc = await issues.DeleteAsync(key, fp, cancellationToken).ConfigureAwait(false);
                var delLocal = await local.DeleteIssueAsync(key, fp, cancellationToken).ConfigureAwait(false);
                if (delDoc || delLocal > 0)
                {
                    deleted++;
                }
                else
                {
                    missing.Add(fp);
                }

                continue;
            }

            var existing = await issues.GetAsync(key, fp, cancellationToken).ConfigureAwait(false);
            if (existing is AppErrorNotFound)
            {
                missing.Add(fp);
                continue;
            }

            if (existing is AppErrorStorageFailure)
            {
                missing.Add(fp);
                continue;
            }

            var totalCount = request.Status == ErrorIssueStatuses.Ignored && request.IgnoreRule?.UntilCount is not null
                ? await errorCluster.ReadClusterIssueCountAsync(key, fp, cancellationToken).ConfigureAwait(false)
                : 0L;
            var singleReq = new UpdateErrorIssueRequest(
                request.Status,
                request.Assignee,
                request.ClearAssignee,
                request.ResolvedInRelease,
                request.IgnoreRule);
            if (await issues.UpdateStateAsync(key, fp, singleReq, totalCount, actor, cancellationToken).ConfigureAwait(false) is AppErrorIssueRecord)
            {
                updated++;
            }
            else
            {
                missing.Add(fp);
            }
        }

        var response = new BulkUpdateErrorIssuesResponse(updated, deleted, missing);
        return await audit.RecordedAsync(
            HttpContext,
            Results.Json(response, ServerJson.Options),
            key.ProjectId,
            "app_error_issue.bulk_updated",
            AppErrorEndpointSupport.AuditTarget,
            key.Name,
            AuditStore.Details(
                ("action", action),
                ("updated", updated.ToString(CultureInfo.InvariantCulture)),
                ("deleted", deleted.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false);
    }
}

internal sealed class DeleteAppErrorIssueEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppErrorIssueStore? issueStore = null,
    AppErrorStore? localStore = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(AppErrorEndpointSupport.IssueRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete an error issue");
        Description("Deletes the replicated issue state and local sampled events for this issue. Requires Admin, or apps:deploy for API keys.");
        Produces<DeletedErrorIssueResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || issueStore is null || localStore is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await DeleteAsync(granted.Project.Id, releases, issueStore, localStore, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> DeleteAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppErrorIssueStore issues,
        AppErrorStore local,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        var issueId = DatabaseAccess.RouteValue(HttpContext, "issueId");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        if (!ErrorGrouping.IsValidFingerprint(issueId))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_issue", "Issue id must be a 32-character lowercase hex fingerprint.");
        }

        var key = new AppKey(projectId, appName);
        if (await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is HostingError missing)
        {
            return AppEndpointSupport.Error(missing);
        }

        var deletedDoc = await issues.DeleteAsync(key, issueId, cancellationToken).ConfigureAwait(false);
        var deletedEvents = await local.DeleteIssueAsync(key, issueId, cancellationToken).ConfigureAwait(false);
        if (!deletedDoc && deletedEvents == 0)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "issue_not_found", "Error issue was not found.");
        }

        var response = new DeletedErrorIssueResponse(issueId, deletedEvents);
        return await audit.RecordedAsync(
            HttpContext,
            Results.Json(response, ServerJson.Options),
            key.ProjectId,
            "app_error_issue.deleted",
            AppErrorEndpointSupport.AuditTarget,
            $"{key.Name}/{issueId}").ConfigureAwait(false);
    }
}

internal sealed class GetAppErrorsPartialEndpoint(
    PeerAuth peerAuth,
    TimeProvider timeProvider,
    AppErrorConfig? config = null,
    AppErrorStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppErrorPeerClient.PartialPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppErrorPartialResponse>(StatusCodes.Status200OK);
        Produces(StatusCodes.Status204NoContent);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ServeAsync(CancellationToken cancellationToken)
    {
        if (config is null || store is null)
        {
            return Results.NoContent();
        }

        var query = HttpContext.Request.Query;
        if (query.ContainsKey(AppErrorPeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = query["project"].ToString();
        var app = query["app"].ToString();
        var kind = query["kind"].ToString();
        if (!Identifiers.IsValidDocumentId(project) || !AppOrigins.IsValidName(app))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Valid project and app are required.");
        }

        var key = new AppKey(project, app);

        if (kind == "spike")
        {
            if (!long.TryParse(query["since"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var since)
                || !long.TryParse(query["baselineFrom"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var baselineFrom)
                || !long.TryParse(query["baselineTo"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var baselineTo))
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "since, baselineFrom, and baselineTo are required for spike.");
            }

            return await store.ReadLocalSpikeAsync(key, since, baselineFrom, baselineTo, cancellationToken).ConfigureAwait(false) switch
            {
                AppErrorLocalSpike spike => Results.Json(new AppErrorPartialSpikeResponse(config.Node, config.Region, spike.RecentCount, spike.BaselineCount, spike.BaselineHours), ServerJson.Options),
                AppErrorStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
            };
        }

        var resolved = ErrorTrendWindow.Resolve(query["range"].ToString(), timeProvider.GetUtcNow());
        if (resolved is ErrorTrendWindow window)
        {
            return await ServeWindowAsync(key, kind, query, window, cancellationToken).ConfigureAwait(false);
        }

        var invalid = resolved is AppErrorInvalidRequest err ? err : new AppErrorInvalidRequest("invalid_range", "Invalid time range.");
        return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message);
    }

    private async ValueTask<IResult> ServeWindowAsync(
        AppKey key, string kind, IQueryCollection query, ErrorTrendWindow window, CancellationToken cancellationToken)
    {
        if (config is null || store is null)
        {
            return Results.NoContent();
        }

        if (kind == "detail")
        {
            var issue = query["issue"].ToString();
            if (!ErrorGrouping.IsValidFingerprint(issue))
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Valid issue fingerprint is required.");
            }

            var limit = 20;
            if (int.TryParse(query["limit"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                limit = Math.Clamp(parsed, 1, 100);
            }

            return await store.ReadLocalDetailAsync(key, issue, window, limit, cancellationToken).ConfigureAwait(false) switch
            {
                AppErrorLocalDetail detail => Results.Json(new AppErrorPartialDetailResponse(config.Node, config.Region, detail.Issue, detail.Events), ServerJson.Options),
                AppErrorStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
            };
        }

        return await store.ReadLocalSummaryAsync(key, window, query["tenantId"].FirstOrDefault(), cancellationToken).ConfigureAwait(false) switch
        {
            AppErrorLocalSummary summary => Results.Json(new AppErrorPartialResponse(config.Node, config.Region, summary.Issues, summary.TenantMatches), ServerJson.Options),
            AppErrorStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}
