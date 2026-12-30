using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed class GetAppAnalyticsEndpoint(
    RequestAuth auth,
    FirstPaintReads reads,
    AppReleaseStore? releases = null,
    AppAnalyticsCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/analytics");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app product analytics");
        Description("Returns cookie-free product analytics: page views, daily visitors, visits, bounces, time on page, top pages, referrers, campaigns, countries, devices, Web Vitals (LCP, INP, CLS p75), and custom events with properties. Visitors are counted per UTC day and cannot be followed across days because the daily key is destroyed.");
        QueryParameter("range", "Time window: 1d (default), 7d, 30d, 90d, or 13m.", JsonSchemaType.String);
        QueryParameter("from", "Optional start UTC date (YYYY-MM-DD).", JsonSchemaType.String);
        QueryParameter("to", "Optional end UTC date (YYYY-MM-DD).", JsonSchemaType.String);
        Produces<AppAnalyticsResponse>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess granted => await QueryAsync(granted.Project.Id, releases, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> QueryAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppAnalyticsCluster analyticsCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var key = new AppKey(projectId, appName);
        var lookup = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (lookup is HostingError error)
        {
            return AppEndpointSupport.Error(error);
        }

        var q = HttpContext.Request.Query;
        var range = q.TryGetValue("range", out var rv) && rv.Count == 1 ? rv[0] : null;
        var from = q.TryGetValue("from", out var fv) && fv.Count == 1 ? fv[0] : null;
        var to = q.TryGetValue("to", out var tv) && tv.Count == 1 ? tv[0] : null;

        return await reads.ReadAsync(
            HttpContext,
            (askPeers, token) => analyticsCluster.QueryAsync(key, range, from, to, askPeers, token),
            static outcome => outcome is AppAnalyticsResponse,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppAnalyticsResponse response => Results.Json(response, ServerJson.Options),
            AppAnalyticsInvalidRange invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_range", invalid.Message),
            AppAnalyticsStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppAnalyticsFunnelEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppAnalyticsCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/analytics/funnel");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Evaluate a same-day product analytics funnel");
        Description("Evaluates an ordered funnel of 1 to 6 steps (page:/path or event:name) within the current UTC day across all servers. Past days return funnel_day_expired because per-visitor sequences and the daily key are destroyed at day end.");
        QueryParameter("day", "Optional UTC day (YYYY-MM-DD, defaults to today).", JsonSchemaType.String);
        QueryParameter("steps", "Comma-separated steps (1 to 6), each page:/path or event:name.", JsonSchemaType.String);
        Produces<AppAnalyticsFunnelResponse>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess granted => await QueryAsync(granted.Project.Id, releases, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> QueryAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppAnalyticsCluster analyticsCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var key = new AppKey(projectId, appName);
        var lookup = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (lookup is HostingError error)
        {
            return AppEndpointSupport.Error(error);
        }

        var q = HttpContext.Request.Query;
        var day = q.TryGetValue("day", out var dv) && dv.Count == 1 ? dv[0] : null;
        var steps = q.TryGetValue("steps", out var sv) && sv.Count == 1 ? sv[0] : null;

        return await analyticsCluster.QueryFunnelAsync(key, day, steps, cancellationToken).ConfigureAwait(false) switch
        {
            AppAnalyticsFunnelResponse response => Results.Json(response, ServerJson.Options),
            AppAnalyticsInvalidFunnel invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppAnalyticsStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppAnalyticsPartialEndpoint(
    PeerAuth peerAuth,
    AppAnalyticsConfig? config = null,
    AppAnalyticsStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppAnalyticsPeerClient.PartialPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppAnalyticsPartialResponse>(StatusCodes.Status200OK);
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

        var q = HttpContext.Request.Query;
        if (q.ContainsKey(AppAnalyticsPeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = q["project"].ToString();
        var app = q["app"].ToString();
        var from = q["from"].ToString();
        var to = q["to"].ToString();
        if (!Identifiers.IsValidDocumentId(project)
            || !AppOrigins.IsValidName(app)
            || !AppAnalyticsWindow.TryParseDay(from, out var fromDate)
            || !AppAnalyticsWindow.TryParseDay(to, out var toDate)
            || fromDate > toDate)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "project, app, from, and to are required.");
        }

        var window = new AppAnalyticsWindow("custom", from, to);
        var outcome = await store.ReadLocalAsync(new AppKey(project, app), window, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppAnalyticsLocalData data => Results.Json(data.ToPartial(config.Node, config.Region), ServerJson.Options),
            AppAnalyticsStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppAnalyticsFunnelPartialEndpoint(
    PeerAuth peerAuth,
    TimeProvider timeProvider,
    AppAnalyticsConfig? config = null,
    AppAnalyticsAggregator? aggregator = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppAnalyticsPeerClient.FunnelPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppAnalyticsFunnelPartialResponse>(StatusCodes.Status200OK);
        Produces(StatusCodes.Status204NoContent);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return ValueTask.FromResult<IResult>(peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Serve(),
        });
    }

    private IResult Serve()
    {
        if (config is null || aggregator is null)
        {
            return Results.NoContent();
        }

        var q = HttpContext.Request.Query;
        if (q.ContainsKey(AppAnalyticsPeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = q["project"].ToString();
        var app = q["app"].ToString();
        var day = q["day"].ToString();
        var today = AppAnalyticsWindow.FormatDay(timeProvider.GetUtcNow());
        if (!Identifiers.IsValidDocumentId(project)
            || !AppOrigins.IsValidName(app)
            || !string.Equals(day, today, StringComparison.Ordinal)
            || !AppAnalyticsFunnels.TryParseSteps(q["steps"].ToString(), out var steps, out _))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Valid project, app, current UTC day, and steps are required.");
        }

        var matches = aggregator.EvaluateFunnelLocal(new AppKey(project, app), day, steps);
        return Results.Json(new AppAnalyticsFunnelPartialResponse(config.Node, config.Region, day, matches), ServerJson.Options);
    }
}

internal sealed class GetAppAnalyticsKeyEndpoint(
    PeerAuth peerAuth,
    TimeProvider timeProvider,
    AppAnalyticsKeyStore? keyStore = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppAnalyticsPeerClient.KeyPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppAnalyticsKeyWire>(StatusCodes.Status200OK);
        Produces(StatusCodes.Status204NoContent);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return ValueTask.FromResult<IResult>(peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Serve(),
        });
    }

    private IResult Serve()
    {
        if (keyStore is null)
        {
            return Results.NoContent();
        }

        var day = HttpContext.Request.Query["day"].ToString();
        if (!keyStore.IsDayActive(day, timeProvider.GetUtcNow()))
        {
            return Results.NoContent();
        }

        if (!keyStore.TryGetOffer(day, out var offer))
        {
            return Results.NoContent();
        }

        var wire = new AppAnalyticsKeyWire(
            offer.Day,
            CryptoService.Base64UrlEncode(offer.Key),
            offer.CreatedAtMs,
            offer.CreatorNode,
            offer.IsOwner);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(offer.Key);
        return Results.Json(wire, ServerJson.Options);
    }
}

internal sealed class PostAppAnalyticsKeyEndpoint(
    PeerAuth peerAuth,
    TimeProvider timeProvider,
    AppAnalyticsKeyStore? keyStore = null) : Endpoint<AppAnalyticsKeyWire, IResult>
{
    public override void Configure()
    {
        Post("/" + AppAnalyticsPeerClient.KeyPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppAnalyticsKeyWire>(StatusCodes.Status200OK);
        Produces(StatusCodes.Status204NoContent);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(AppAnalyticsKeyWire request, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return ValueTask.FromResult<IResult>(peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Accept(request),
        });
    }

    private IResult Accept(AppAnalyticsKeyWire request)
    {
        if (keyStore is null
            || request is null
            || !keyStore.IsDayActive(request.Day, timeProvider.GetUtcNow())
            || !CryptoService.TryBase64UrlDecode(request.KeyBase64, out var keyBytes)
            || keyBytes.Length != AppAnalyticsKeyStore.KeySize
            || string.IsNullOrWhiteSpace(request.CreatorNode))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Valid active day and 32-byte key offer are required.");
        }

        var offer = new AppAnalyticsKeyOffer(request.Day, keyBytes, request.CreatedAtMs, request.CreatorNode, request.IsOwner);
        var adopted = keyStore.AdoptOffer(offer);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(keyBytes);
        var active = adopted.Active;
        var wire = new AppAnalyticsKeyWire(
            active.Day,
            CryptoService.Base64UrlEncode(active.Key),
            active.CreatedAtMs,
            active.CreatorNode,
            active.IsOwner);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(active.Key);
        return Results.Json(wire, ServerJson.Options);
    }
}
