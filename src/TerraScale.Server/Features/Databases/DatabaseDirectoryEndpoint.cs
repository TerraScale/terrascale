using TerraScale.Endpoints;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DatabaseDirectoryEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    ServerConfig config,
    PeerDiscovery discovery,
    AnalyticsStore? analytics = null) : Endpoint<DatabaseDirectoryQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/database-directory");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("List project database directory");
        Description(
            "Lists project databases with bounded indexed keyset pagination, name and exact canonical handle search, "
            + "optional tenant scoping for admins and batched 24h traffic and storage metadata.");
        Produces<DatabaseDirectoryPage>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(DatabaseDirectoryQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await HandleAuthorizedAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> HandleAuthorizedAsync(
        ProjectInfo project,
        DatabaseDirectoryQuery request,
        CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        var isAdmin = caller switch
        {
            AuthenticatedUser => ProjectRoles.Parse(project.Role) >= ProjectRole.Admin,
            AuthenticatedApiKey key => key.Scopes.HasFlag(ApiKeyScopes.Admin),
            UnauthorizedCaller => false,
        };
        var includeSystem = !PlatformIdentity.IsPlatformProject(project.Id)
            || caller switch
            {
                AuthenticatedUser user => string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal),
                AuthenticatedApiKey => false,
                UnauthorizedCaller => false,
            };

        if (DatabaseDirectoryQueryParser.HasTenantFilter(request))
        {
            if (PlatformIdentity.IsPlatformProject(project.Id) && !includeSystem)
            {
                return RequestAuth.ErrorResult(
                    StatusCodes.Status403Forbidden,
                    "platform_owner_only",
                    "Only the signed-in platform owner can inspect platform databases.");
            }

            if (!isAdmin)
            {
                return DenyTenantSelection(caller, project);
            }
        }

        var parsed = DatabaseDirectoryQueryParser.Parse(request, isAdmin);
        return parsed switch
        {
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            ParsedDatabaseDirectoryQuery valid => await ReadDirectoryPageAsync(project, valid, includeSystem, cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadDirectoryPageAsync(
        ProjectInfo project,
        ParsedDatabaseDirectoryQuery query,
        bool includeSystem,
        CancellationToken cancellationToken)
    {
        var spec = new DatabaseDirectorySpec(query.Mode, query.Search, query.Limit, query.Cursor, includeSystem);
        var outcome = await systemStore.QueryDatabaseDirectoryAsync(project.Id, spec, cancellationToken);
        return outcome switch
        {
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            DatabaseDirectorySlice slice => await EnrichAndRespondAsync(project.Id, slice, cancellationToken),
        };
    }

    private async ValueTask<IResult> EnrichAndRespondAsync(
        string projectId,
        DatabaseDirectorySlice slice,
        CancellationToken cancellationToken)
    {
        if (slice.Items.Count == 0)
        {
            return Results.Json(new DatabaseDirectoryPage([], slice.NextCursor, slice.Total), ServerJson.Options);
        }

        var knownRegions = DatabaseRegions.KnownRegions(config, discovery);
        IReadOnlyDictionary<string, DatabaseStorageSummary>? storageMap = null;
        IReadOnlyDictionary<string, DatabaseTrafficSummary>? trafficMap = null;

        if (slice.Items.Count <= SystemStore.MaxDirectorySummaryBatch)
        {
            var names = new string[slice.Items.Count];
            for (var i = 0; i < slice.Items.Count; i++)
            {
                names[i] = slice.Items[i].Name;
            }

            var storageTask = systemStore.BatchDatabaseStorageSummariesAsync(projectId, slice.Items, cancellationToken).AsTask();
            var trafficTask = analytics is not null
                ? analytics.BatchDatabaseTraffic24hAsync(projectId, names, cancellationToken).AsTask()
                : null;

            var storageOutcome = await storageTask;
            storageMap = storageOutcome switch
            {
                IReadOnlyDictionary<string, DatabaseStorageSummary> found => found,
                StorageSummarySkipped => null,
            };

            if (trafficTask is not null)
            {
                var trafficOutcome = await trafficTask;
                trafficMap = trafficOutcome switch
                {
                    IReadOnlyDictionary<string, DatabaseTrafficSummary> found => found,
                    AnalyticsDirectorySkipped => null,
                    AnalyticsStorageFailure => null,
                };
            }
        }

        var entries = new DatabaseDirectoryEntry[slice.Items.Count];
        for (var i = 0; i < slice.Items.Count; i++)
        {
            var db = slice.Items[i];
            var normalized = db.Regions.Count > 0 ? db : db with { Regions = knownRegions };

            long? requests = null;
            long? errors = null;
            if (trafficMap is not null && trafficMap.TryGetValue(db.Name, out var traffic))
            {
                requests = traffic.Requests;
                errors = traffic.Errors;
            }

            long? storageBytes = null;
            string? tier = null;
            if (storageMap is not null && storageMap.TryGetValue(db.Name, out var storage))
            {
                storageBytes = storage.StorageBytes;
                tier = storage.Tier;
            }

            entries[i] = new DatabaseDirectoryEntry(normalized, requests, errors, storageBytes, tier);
        }

        return Results.Json(new DatabaseDirectoryPage(entries, slice.NextCursor, slice.Total), ServerJson.Options);
    }

    private static IResult DenyTenantSelection(CallerIdentity caller, ProjectInfo project) => caller switch
    {
        AuthenticatedUser => RequestAuth.ErrorResult(
            StatusCodes.Status403Forbidden,
            "insufficient_role",
            ProjectRoles.InsufficientMessage(ProjectRoles.Parse(project.Role), ProjectRole.Admin)),
        AuthenticatedApiKey => RequestAuth.ErrorResult(
            StatusCodes.Status403Forbidden,
            "insufficient_scope",
            $"This API key lacks the '{ApiKeyScopePolicy.Describe(ApiKeyScopes.Admin)}' scope required for this operation."),
        UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
    };
}
