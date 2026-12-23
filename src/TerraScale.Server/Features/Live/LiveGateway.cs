using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Live;

public sealed record LiveFeed(Func<SseClient, CancellationToken, Task> Handler) : IEndpointResponse<LiveFeed>
{
    static void IEndpointResponse<LiveFeed>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(string), StatusCodes.Status200OK, "text/event-stream");
    }

    public Task ExecuteAsync(HttpContext httpContext) => Sse.Stream(Handler, cancelOnShutdown: false).ExecuteAsync(httpContext);
}

public readonly union LiveResult(
    LiveFeed,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class LiveGateway(
    LiveConfig config,
    LiveRegistry registry,
    LiveUsageMeter meter,
    DatabaseAccess dbAccess,
    RequestAuth auth,
    BillingStore? billing = null)
{
    public async ValueTask<LiveResult> PostAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }

        var query = context.Request.Query;
        if (LiveDatastarFormatter.ValidateFormat(query) is { } badFormat)
        {
            return badFormat;
        }

        if (LiveRequestParser.UsesQueryString(query))
        {
            return await OpenAsync(context, LiveRequestParser.FromQueryString(query, null, config), cancellationToken);
        }

        var body = await LiveRequestParser.ReadBodyAsync(context.Request, cancellationToken);
        return body switch
        {
            ApiBadRequest invalid => invalid,
            LiveRequestBody request => await OpenAsync(context, LiveRequestParser.Plan(request, config), cancellationToken),
        };
    }

    public async ValueTask<LiveResult> GetAsync(HttpContext context, string? collection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }

        var query = context.Request.Query;
        if (LiveDatastarFormatter.ValidateFormat(query) is { } badFormat)
        {
            return badFormat;
        }

        return await OpenAsync(context, LiveRequestParser.FromQueryString(query, collection, config), cancellationToken);
    }

    private ApiServiceUnavailable? Unavailable() => config.Enabled ? null : DatabaseAccessResults.FeatureUnavailable("Live");

    private async ValueTask<LiveResult> OpenAsync(HttpContext context, LivePlanOutcome planned, CancellationToken cancellationToken) => WithQueryLimit(planned, context.Request.Query) switch
    {
        ApiBadRequest invalid => invalid,
        LivePlan { MaxEventBytes: not null } when LiveDatastarFormatter.Requested(context.Request.Query) =>
            new ApiBadRequest("maxEventBytes applies only to the JSON live format, not format=datastar.", LiveRequestParser.ValidationCode),
        LivePlan { Snapshots: true } when LiveDatastarFormatter.Requested(context.Request.Query) =>
            new ApiBadRequest("snapshots applies only to the JSON live format, not format=datastar.", LiveRequestParser.ValidationCode),
        LivePlan plan when LiveDatastarFormatter.Requested(context.Request.Query) =>
            LiveDatastarFormatter.Create(plan, context.Request.Query["signal"].ToString()) switch
            {
                ApiBadRequest rejected => rejected,
                LiveDatastarFormatter formatter => await AuthorizeAsync(context, plan, formatter, cancellationToken),
            },
        LivePlan plan => await AuthorizeAsync(context, plan, null, cancellationToken),
    };

    private static LivePlanOutcome WithQueryLimit(LivePlanOutcome planned, IQueryCollection query) => planned switch
    {
        ApiBadRequest invalid => invalid,
        LivePlan plan => RealtimeEndpointSupport.ParseMaxEventBytes(query["maxEventBytes"].ToString()) switch
        {
            ApiBadRequest invalid => invalid,
            RealtimeEventLimit { Bytes: null } => plan,
            RealtimeEventLimit limit when plan.MaxEventBytes is null || plan.MaxEventBytes == limit.Bytes => plan with { MaxEventBytes = limit.Bytes },
            RealtimeEventLimit => new ApiBadRequest("maxEventBytes is given both in the request and in the query string with different values; give it once.", LiveRequestParser.ValidationCode),
        },
    };

    private async ValueTask<LiveResult> AuthorizeAsync(HttpContext context, LivePlan plan, LiveDatastarFormatter? datastar, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(context, cancellationToken);
        return access switch
        {
            AccessDenied denied => DatabaseAccessResults.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiConflict conflict => conflict,
                ApiInternalError error => error,
            },
            AuthorizedDatabase database => await StartAsync(context, database, plan, datastar, cancellationToken),
        };
    }

    private async ValueTask<LiveResult> StartAsync(
        HttpContext context,
        AuthorizedDatabase database,
        LivePlan plan,
        LiveDatastarFormatter? datastar,
        CancellationToken cancellationToken)
    {
        var projectId = database.Project.Id;
        var identity = await RealtimeEndpointSupport.IdentifyAsync(auth, context, projectId, database.Database.Id, cancellationToken);
        var counter = meter.Start(context, projectId, database.Database.Name);
        var clearMiddlewareBilling = counter is not null;
        var options = new LiveStreamOptions(
            datastar,
            counter,
            identity.UserSession ? LiveReasons.SessionRevoked : LiveReasons.ApiKeyRevoked,
            token => ReauthorizeAsync(context, clearMiddlewareBilling, token),
            token => QuotaExceededAsync(projectId, token));
        var request = new LiveOpenRequest(identity, projectId, database.EngineKey, plan, options);
        return registry.Open(request) switch
        {
            LiveStreamSession stream => Feed(context, stream, clearMiddlewareBilling),
            RealtimeCapacityExceeded full => RejectCapacity(context, RealtimeEndpointSupport.CapacityExceeded(full)),
            LiveSharedCapacityExceeded full => RejectCapacity(context, new ApiServiceUnavailable(
                $"Live shared query limit of {full.Limit} per {full.Scope} is exhausted.",
                "live_capacity_exceeded",
                RealtimeAdmission.CapacityRetryAfter)),
            LiveDatabaseGone => new ApiNotFound("The database was deleted.", "database_not_found"),
        };
    }

    private static ApiServiceUnavailable RejectCapacity(HttpContext context, ApiServiceUnavailable rejection)
    {
        RequestAuth.ClearAuthorizedProject(context);
        return rejection;
    }

    private static LiveFeed Feed(HttpContext context, LiveStreamSession stream, bool clearMiddlewareBilling)
    {
        context.Response.RegisterForDispose(stream);
        return new LiveFeed(async (sse, cancellationToken) =>
        {
            if (clearMiddlewareBilling)
            {
                RequestAuth.ClearAuthorizedProject(context);
                context.Features.Set<OperationAllowance>(null);
            }

            await stream.RunAsync(sse, cancellationToken);
        });
    }

    private async ValueTask<bool> ReauthorizeAsync(HttpContext context, bool clearMiddlewareBilling, CancellationToken cancellationToken)
    {
        RequestAuth.InvalidateCallerCache(context);
        var access = await dbAccess.AuthorizeAsync(context, cancellationToken);
        if (clearMiddlewareBilling)
        {
            RequestAuth.ClearAuthorizedProject(context);
        }

        return access switch
        {
            AuthorizedDatabase => true,
            AccessDenied denied => RealtimeEndpointSupport.StillAuthorized(denied),
        };
    }

    private async ValueTask<bool> QuotaExceededAsync(string projectId, CancellationToken cancellationToken)
    {
        if (billing is null)
        {
            return false;
        }

        var owner = await billing.ResolveProjectOwnerAsync(projectId, cancellationToken);
        return owner switch
        {
            ProjectOwner found => await billing.CheckMonthlyRequestQuotaAsync(found.OwnerId, projectId, cancellationToken) switch
            {
                QuotaAvailable => false,
                PlanLimitExceeded => true,
                BillingStorageError => false,
            },
            BillingNotFound => false,
            BillingStorageError => false,
        };
    }
}
