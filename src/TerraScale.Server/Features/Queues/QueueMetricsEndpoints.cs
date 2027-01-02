using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Queues;

public readonly union ProjectQueuesResult(
    ProjectQueuesResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public readonly union ProjectQueueMetricsResult(
    ProjectQueueMetricsResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public readonly union QueueMetricsResult(
    QueueMetricsResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public readonly union QueueErrorsResult(
    QueueErrorsResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

public sealed record ProjectQueuesRequest(
    [property: Description("Queues per page as an integer, 1-100 (default 50).")] string? Limit = null,
    [property: Description("Opaque pagination cursor from the previous page's nextCursor.")] string? Cursor = null,
    [property: Description("Limit queues to one database by name.")] string? Database = null,
    [property: Description("Filter queues by database or queue name substring.")] string? Search = null,
    [property: Description("Sort order: problems (default), depth, throughput, failures or name.")] string? Sort = null);

public sealed record ProjectQueueMetricsRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null,
    [property: Description("Limit metrics to one database by name.")] string? Database = null);

public sealed record QueueMetricsRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null);

public sealed partial class GetProjectQueuesEndpoint(RequestAuth auth, ILogger<GetProjectQueuesEndpoint> logger, DashboardOptions console, QueueMetricsCluster? cluster = null)
    : Endpoint<ProjectQueuesRequest, ProjectQueuesResult>
{
    public const int DefaultLimit = 50;

    public override void Configure()
    {
        Get("/projects/{projectId}/queues");
        Alias("/queues");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("List project queues");
        Description("Lists queues across all databases in the project from recorded metrics without opening every database. Supports limit (1-100), cursor, database, search and sort (problems, depth, throughput, failures or name). Requires db:read scope and Viewer role. When an API key omits /projects/{projectId}, the key determines the project.");
    }

    public override async ValueTask<ProjectQueuesResult> HandleAsync(ProjectQueuesRequest request, CancellationToken cancellationToken)
    {
        if (cluster is null)
        {
            return new ApiServiceUnavailable("Queue metrics are unavailable.", "feature_unavailable");
        }

        if (!QueueEndpointSupport.TryParseLimit(request.Limit, DefaultLimit, out var limit, out var limitError))
        {
            return limitError!;
        }

        if (!QueueMetricsEndpointSupport.TryParseSort(request.Sort, out var sort, out var sortError))
        {
            return sortError!;
        }

        var database = AnalyticsQuery.Normalize(request.Database);
        var authOutcome = await QueueMetricsEndpointSupport.AuthorizeProjectAsync(HttpContext, auth, database, cancellationToken);
        if (authOutcome.Error is { } error)
        {
            return ToResult(error);
        }

        var search = AnalyticsQuery.Normalize(request.Search);
        var (outcome, refresh) = await cluster.ReadProjectQueuesAsync(
            authOutcome.Project!.Id,
            database,
            search,
            sort,
            limit,
            request.Cursor,
            authOutcome.HideTenantHandles,
            console.IsFirstPaint(HttpContext),
            cancellationToken);
        FirstPaint.Report(HttpContext, refresh);
        return outcome switch
        {
            ProjectQueuesResponse response => response,
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => StorageUnavailable(failure),
        };
    }

    private ProjectQueuesResult StorageUnavailable(AnalyticsStorageFailure failure)
    {
        QueueMetricsEndpointSupport.LogStorageFailure(logger, failure.Message);
        return new ApiInternalError("Queue metrics storage is unavailable.", "storage_error");
    }

    private static ProjectQueuesResult ToResult(QueueApiError error) => error switch
    {
        ApiBadRequest bad => bad,
        ApiUnauthorized unauthorized => unauthorized,
        ApiForbidden forbidden => forbidden,
        ApiNotFound notFound => notFound,
        ApiConflict conflict => conflict,
        ApiUnprocessableEntity unprocessable => unprocessable,
        ApiServiceUnavailable unavailable => unavailable,
        ApiInternalError internalError => internalError,
        ApiGatewayTimeout timeout => timeout,
    };
}

public sealed partial class GetProjectQueueMetricsEndpoint(RequestAuth auth, ILogger<GetProjectQueueMetricsEndpoint> logger, DashboardOptions console, QueueMetricsCluster? cluster = null)
    : Endpoint<ProjectQueueMetricsRequest, ProjectQueueMetricsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/queue-metrics");
        Alias("/queue-metrics");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Get project queue metrics");
        Description("Returns queue totals, comparison totals for the previous period, a gap-preserving time series and top 10 queues by volume, failures and waiting time for range 1h, 24h, 7d or 30d, optionally filtered by database. Requires db:read scope and Viewer role. When an API key omits /projects/{projectId}, the key determines the project.");
    }

    public override async ValueTask<ProjectQueueMetricsResult> HandleAsync(ProjectQueueMetricsRequest request, CancellationToken cancellationToken)
    {
        if (cluster is null)
        {
            return new ApiServiceUnavailable("Queue metrics are unavailable.", "feature_unavailable");
        }

        var database = AnalyticsQuery.Normalize(request.Database);
        var authOutcome = await QueueMetricsEndpointSupport.AuthorizeProjectAsync(HttpContext, auth, database, cancellationToken);
        if (authOutcome.Error is { } error)
        {
            return ToResult(error);
        }

        var (outcome, refresh) = await cluster.ReadProjectMetricsAsync(
            authOutcome.Project!.Id,
            AnalyticsQuery.Normalize(request.Range),
            database,
            authOutcome.HideTenantHandles,
            console.IsFirstPaint(HttpContext),
            cancellationToken);
        FirstPaint.Report(HttpContext, refresh);
        return outcome switch
        {
            ProjectQueueMetricsResponse response => response,
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => StorageUnavailable(failure),
        };
    }

    private ProjectQueueMetricsResult StorageUnavailable(AnalyticsStorageFailure failure)
    {
        QueueMetricsEndpointSupport.LogStorageFailure(logger, failure.Message);
        return new ApiInternalError("Queue metrics storage is unavailable.", "storage_error");
    }

    private static ProjectQueueMetricsResult ToResult(QueueApiError error) => error switch
    {
        ApiBadRequest bad => bad,
        ApiUnauthorized unauthorized => unauthorized,
        ApiForbidden forbidden => forbidden,
        ApiNotFound notFound => notFound,
        ApiConflict conflict => conflict,
        ApiUnprocessableEntity unprocessable => unprocessable,
        ApiServiceUnavailable unavailable => unavailable,
        ApiInternalError internalError => internalError,
        ApiGatewayTimeout timeout => timeout,
    };
}

public sealed partial class GetQueueMetricsEndpoint(DatabaseAccess dbAccess, ILogger<GetQueueMetricsEndpoint> logger, QueueMetricsCluster? cluster = null)
    : Endpoint<QueueMetricsRequest, QueueMetricsResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase + "/{queue}/metrics");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/metrics");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Get queue metrics");
        Description("Returns totals, comparison totals for the previous period and a gap-preserving time series of counts, backlog and waiting/processing percentiles for one queue across range 1h, 24h, 7d or 30d. Requires db:read scope and Viewer role.");
    }

    public override async ValueTask<QueueMetricsResult> HandleAsync(QueueMetricsRequest request, CancellationToken cancellationToken)
    {
        if (cluster is null)
        {
            return new ApiServiceUnavailable("Queue metrics are unavailable.", "feature_unavailable");
        }

        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        if (access is AccessDenied denied)
        {
            return ToResult(QueueEndpointSupport.MapAccessDenied(denied));
        }

        var db = access switch
        {
            AuthorizedDatabase authorized => authorized,
            AccessDenied => throw new InvalidOperationException(),
        };
        var queue = QueueEndpointSupport.Queue(HttpContext);
        var outcome = await cluster.QueryQueueMetricsAsync(
            db.Project.Id,
            db.Database.Name,
            queue,
            AnalyticsQuery.Normalize(request.Range),
            cancellationToken);
        return outcome switch
        {
            QueueMetricsResponse response => response,
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => StorageUnavailable(failure),
        };
    }

    private QueueMetricsResult StorageUnavailable(AnalyticsStorageFailure failure)
    {
        QueueMetricsEndpointSupport.LogStorageFailure(logger, failure.Message);
        return new ApiInternalError("Queue metrics storage is unavailable.", "storage_error");
    }

    private static QueueMetricsResult ToResult(QueueApiError error) => error switch
    {
        ApiBadRequest bad => bad,
        ApiUnauthorized unauthorized => unauthorized,
        ApiForbidden forbidden => forbidden,
        ApiNotFound notFound => notFound,
        ApiConflict conflict => conflict,
        ApiUnprocessableEntity unprocessable => unprocessable,
        ApiServiceUnavailable unavailable => unavailable,
        ApiInternalError internalError => internalError,
        ApiGatewayTimeout timeout => timeout,
    };
}

public sealed partial class GetQueueErrorsEndpoint(DatabaseAccess dbAccess, TenantReadView reads, DocumentEngine engine, ILogger<GetQueueErrorsEndpoint> logger)
    : EndpointWithoutRequest<QueueErrorsResult>
{
    private const int MaxScanned = 1000;

    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectBase + "/{queue}/errors");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/errors");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Group queue dead-letter errors");
        Description("Groups live dead-letter messages for one queue by normalized error text, scanning at most the newest 1,000 dead letters. Error texts are never stored in analytics or telemetry. Requires db:read scope and Viewer role.");
    }

    public override async ValueTask<QueueErrorsResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeUnionAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return ToResult(access.Error!.Value);
        }

        var queue = QueueEndpointSupport.Queue(HttpContext);
        var view = await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken);
        switch (view)
        {
            case TemplateDatabaseRead:
                return new ApiNotFound($"Queue '{queue}' was not found.", "queue_not_found");
            case ApiServiceUnavailable unavailable:
                return unavailable;
            case LiveDatabaseRead:
                break;
        }

        var outcome = await engine.ReadNewestDeadLettersAsync(db.EngineKey, queue, MaxScanned, cancellationToken);
        if (outcome is QueueFailure failure)
        {
            return ToResult(QueueEndpointSupport.MapQueueFailure(failure));
        }

        if (outcome is StorageFailure storage)
        {
            if (storage.Kind is StorageFault)
            {
                QueueMetricsEndpointSupport.LogStorageFailure(logger, storage.Detail);
            }
            return ToResult(QueueEndpointSupport.MapStorageFailure(storage));
        }

        if (outcome is not QueueMessagesPage page)
        {
            return new ApiInternalError("The queue returned an unexpected result.", "internal_error");
        }

        var scanned = page.Messages.Count;
        var truncated = !string.IsNullOrEmpty(page.NextCursor);
        var groups = new Dictionary<string, ErrorAccumulator>(StringComparer.Ordinal);
        for (var i = 0; i < scanned; i++)
        {
            var message = page.Messages[i];
            var rawError = message.LastError ?? message.DeadReason;
            var signature = QueueErrorNormalizer.Normalize(rawError);
            var seenAt = message.DueAt ?? message.EnqueuedAt;
            if (!groups.TryGetValue(signature, out var acc))
            {
                groups[signature] = new ErrorAccumulator(1, seenAt, seenAt, message.Id, rawError);
            }
            else
            {
                acc.Count++;
                if (seenAt < acc.FirstSeenAt)
                {
                    acc.FirstSeenAt = seenAt;
                }

                if (seenAt > acc.LastSeenAt)
                {
                    acc.LastSeenAt = seenAt;
                }
            }
        }

        var result = groups
            .Select(static pair => new QueueErrorGroup(pair.Key, pair.Value.Count, pair.Value.FirstSeenAt, pair.Value.LastSeenAt, pair.Value.ExampleMessageId, pair.Value.ExampleError))
            .OrderByDescending(static g => g.Count)
            .ThenByDescending(static g => g.LastSeenAt)
            .ThenBy(static g => g.Signature, StringComparer.Ordinal)
            .ToArray();
        QueueEndpointSupport.Work(HttpContext, read: scanned);
        return new QueueErrorsResponse(db.Project.Id, db.Database.Name, queue, scanned, truncated, result);
    }

    private static QueueErrorsResult ToResult(QueueApiError error) => error switch
    {
        ApiBadRequest bad => bad,
        ApiUnauthorized unauthorized => unauthorized,
        ApiForbidden forbidden => forbidden,
        ApiNotFound notFound => notFound,
        ApiConflict conflict => conflict,
        ApiUnprocessableEntity unprocessable => unprocessable,
        ApiServiceUnavailable unavailable => unavailable,
        ApiInternalError internalError => internalError,
        ApiGatewayTimeout timeout => timeout,
    };

    private sealed class ErrorAccumulator(int count, DateTimeOffset firstSeenAt, DateTimeOffset lastSeenAt, string exampleMessageId, string? exampleError)
    {
        public int Count { get; set; } = count;
        public DateTimeOffset FirstSeenAt { get; set; } = firstSeenAt;
        public DateTimeOffset LastSeenAt { get; set; } = lastSeenAt;
        public string ExampleMessageId { get; } = exampleMessageId;
        public string? ExampleError { get; } = exampleError;
    }
}

internal readonly record struct QueueProjectAuth(ProjectInfo? Project, bool HideTenantHandles, QueueApiError? Error);

internal static partial class QueueMetricsEndpointSupport
{
    [LoggerMessage(EventId = 7682, Level = LogLevel.Error, Message = "Queue metrics storage failure: {Reason}")]
    public static partial void LogStorageFailure(ILogger logger, string reason);
    public static bool TryParseSort(string? raw, out ProjectQueueSort sort, out ApiBadRequest? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            sort = ProjectQueueSort.Problems;
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "problems":
                sort = ProjectQueueSort.Problems;
                return true;
            case "depth":
                sort = ProjectQueueSort.Depth;
                return true;
            case "throughput":
                sort = ProjectQueueSort.Throughput;
                return true;
            case "failures":
                sort = ProjectQueueSort.Failures;
                return true;
            case "name":
                sort = ProjectQueueSort.Name;
                return true;
            default:
                sort = ProjectQueueSort.Problems;
                error = QueueEndpointSupport.BadRequest("sort must be one of problems, depth, throughput, failures or name.", "invalid_sort");
                return false;
        }
    }

    public static async ValueTask<QueueProjectAuth> AuthorizeProjectAsync(
        HttpContext context,
        RequestAuth auth,
        string? database,
        CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        if (access is AccessDenied denied)
        {
            return new QueueProjectAuth(null, false, QueueEndpointSupport.MapAccessDenied(denied));
        }

        var project = access switch
        {
            AuthorizedProjectAccess granted => granted.Project,
            AccessDenied => throw new InvalidOperationException(),
        };

        if (database is not null)
        {
            if (!Identifiers.IsValidName(database))
            {
                return new QueueProjectAuth(null, false, new ApiBadRequest("database must match ^[a-z][a-z0-9_]{0,62}$.", "invalid_database"));
            }

            var scope = await auth.AuthorizeDatabaseScopeAsync(context, project, database, cancellationToken);
            return scope switch
            {
                OrdinaryDatabaseScope => new QueueProjectAuth(project, false, null),
                TenantAccessGranted => new QueueProjectAuth(project, false, null),
                AccessDenied scopeDenied => new QueueProjectAuth(null, false, QueueEndpointSupport.MapAccessDenied(scopeDenied)),
            };
        }

        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedApiKey key when !key.ProjectDatabases => new QueueProjectAuth(null, false, QueueEndpointSupport.MapAccessDenied(RequestAuth.ProjectDatabasesDenied(context.TraceIdentifier))),
            AuthenticatedApiKey key => new QueueProjectAuth(project, !key.TenantAccess.IsAll, null),
            AuthenticatedUser => new QueueProjectAuth(project, ProjectRoles.Parse(project.Role) < ProjectRole.Admin, null),
            UnauthorizedCaller u => new QueueProjectAuth(null, false, new ApiUnauthorized(u.Reason, u.Code)),
        };
    }
}
