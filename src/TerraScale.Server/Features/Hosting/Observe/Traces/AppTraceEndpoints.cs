using System.Globalization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed class ListAppTracesEndpoint(
    RequestAuth auth,
    FirstPaintReads reads,
    TimeProvider timeProvider,
    AppReleaseStore? releases = null,
    AppTraceCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/traces");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app traces");
        Description("Lists sampled traces for an app across servers, filtered by route, status, and duration. Contains only normalized routes and span timings, never request arguments or personal data.");
        QueryParameter("range", "Time window: 1h, 6h, 24h (default), or 7d.", JsonSchemaType.String);
        QueryParameter("from", "Optional inclusive UTC start (ISO-8601 or unix seconds).", JsonSchemaType.String);
        QueryParameter("to", "Optional inclusive UTC end (ISO-8601 or unix seconds).", JsonSchemaType.String);
        QueryParameter("tenantId", "Filter by tenant ID.", JsonSchemaType.String);
        QueryParameter("route", "Optional normalized route filter (exact or prefix ending in *).", JsonSchemaType.String);
        QueryParameter("status", "Optional status filter: ok, error, 2xx, 4xx, 5xx, or HTTP code.", JsonSchemaType.String);
        QueryParameter("minDurationMs", "Optional minimum duration in milliseconds.", JsonSchemaType.Integer);
        QueryParameter("maxDurationMs", "Optional maximum duration in milliseconds.", JsonSchemaType.Integer);
        QueryParameter("sort", "Order: recent (default) or slowest.", JsonSchemaType.String);
        QueryParameter("limit", "Maximum rows (1..200, default 50).", JsonSchemaType.Integer);
        Produces<AppTraceListResponse>(StatusCodes.Status200OK);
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
        AppTraceCluster traceCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var parsed = AppTraceQueryParser.ParsePublic(HttpContext.Request.Query, timeProvider.GetUtcNow());
        var query = parsed switch
        {
            AppTraceListQuery valid => (Query: (AppTraceListQuery?)valid, Error: (AppTraceInvalidQuery?)null),
            AppTraceInvalidQuery invalid => (null, invalid),
        };
        if (query.Query is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, query.Error!.Code, query.Error.Message);
        }

        var key = new AppKey(projectId, appName);
        var lookup = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (lookup is HostingError error)
        {
            return AppEndpointSupport.Error(error);
        }

        return await reads.ReadAsync(
            HttpContext,
            (askPeers, token) => traceCluster.ListAsync(key, query.Query, askPeers, token),
            static outcome => outcome is AppTraceListResponse,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppTraceListResponse response => Results.Json(response, ServerJson.Options),
            AppTraceInvalidQuery invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppTraceStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppTraceWaterfallEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    AppTraceCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/traces/{traceId}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app trace waterfall");
        Description("Returns one trace merged across servers, nested app calls, and background work as a waterfall.");
        Produces<AppTraceWaterfallResponse>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess granted => await ReadAsync(granted.Project.Id, releases, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ReadAsync(
        string projectId,
        AppReleaseStore releaseStore,
        AppTraceCluster traceCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var traceId = DatabaseAccess.RouteValue(HttpContext, "traceId");
        if (!W3cTraceContext.IsValidTraceId(traceId))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_trace_id", "traceId must be 32 lowercase hexadecimal characters.");
        }

        var key = new AppKey(projectId, appName);
        var lookup = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (lookup is HostingError error)
        {
            return AppEndpointSupport.Error(error);
        }

        return await traceCluster.GetWaterfallAsync(key, traceId, cancellationToken).ConfigureAwait(false) switch
        {
            AppTraceWaterfallResponse response => Results.Json(response, ServerJson.Options),
            AppTraceNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "trace_not_found", missing.Message),
            AppTraceInvalidQuery invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message),
            AppTraceStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppTraceListPartialEndpoint(
    PeerAuth peerAuth,
    AppTraceConfig? config = null,
    AppTraceStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppTracePeerClient.ListPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppTracePartialListResponse>(StatusCodes.Status200OK);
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
        if (q.ContainsKey(AppTracePeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = q["project"].ToString();
        var app = q["app"].ToString();
        if (!Identifiers.IsValidDocumentId(project) || !AppOrigins.IsValidName(app))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Valid project and app are required.");
        }

        var parsed = AppTraceQueryParser.ParseInternal(q);
        var query = parsed switch
        {
            AppTraceListQuery valid => (Query: (AppTraceListQuery?)valid, Error: (AppTraceInvalidQuery?)null),
            AppTraceInvalidQuery invalid => (null, invalid),
        };
        if (query.Query is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, query.Error!.Code, query.Error.Message);
        }

        return await store.ListLocalAsync(new AppKey(project, app), query.Query, cancellationToken).ConfigureAwait(false) switch
        {
            AppTraceLocalList data => Results.Json(new AppTracePartialListResponse(config.Node, config.Region, data.Items), ServerJson.Options),
            AppTraceStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppTraceDetailPartialEndpoint(
    PeerAuth peerAuth,
    AppTraceConfig? config = null,
    AppTraceStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppTracePeerClient.GetPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppTracePartialGetResponse>(StatusCodes.Status200OK);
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
        if (q.ContainsKey(AppTracePeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = q["project"].ToString();
        var traceId = q["traceId"].ToString();
        if (!Identifiers.IsValidDocumentId(project) || !W3cTraceContext.IsValidTraceId(traceId))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Valid project and traceId are required.");
        }

        return await store.GetLocalAsync(project, traceId, cancellationToken).ConfigureAwait(false) switch
        {
            AppTraceLocalGet data => Results.Json(new AppTracePartialGetResponse(config.Node, config.Region, data.Segments), ServerJson.Options),
            AppTraceStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal readonly union AppTraceQueryParseOutcome(AppTraceListQuery, AppTraceInvalidQuery);

internal static class AppTraceQueryParser
{
    private static readonly long MaxRangeMs = (long)TimeSpan.FromDays(AppTraceConfig.DefaultRetentionDays).TotalMilliseconds;

    public static AppTraceQueryParseOutcome ParsePublic(IQueryCollection q, DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        var rangeRaw = SingleOrNull(q, "range", out var multiRange);
        if (multiRange)
        {
            return new AppTraceInvalidQuery("invalid_filter", "Specify at most one range value.");
        }

        var fromRaw = SingleOrNull(q, "from", out var multiFrom);
        var toRaw = SingleOrNull(q, "to", out var multiTo);
        if (multiFrom || multiTo)
        {
            return new AppTraceInvalidQuery("invalid_filter", "Specify at most one from/to value.");
        }

        string rangeName;
        long fromMs;
        long toMs;
        if (fromRaw is not null || toRaw is not null)
        {
            toMs = nowMs;
            if (toRaw is not null && !TryParseTimestampMs(toRaw, out toMs))
            {
                return new AppTraceInvalidQuery("invalid_filter", "Invalid to timestamp.");
            }

            if (fromRaw is not null)
            {
                if (!TryParseTimestampMs(fromRaw, out fromMs))
                {
                    return new AppTraceInvalidQuery("invalid_filter", "Invalid from timestamp.");
                }
            }
            else
            {
                fromMs = toMs - (long)TimeSpan.FromHours(24).TotalMilliseconds;
            }

            if (fromMs > toMs || toMs - fromMs > MaxRangeMs)
            {
                return new AppTraceInvalidQuery("invalid_filter", "Time range must be positive and at most 7 days.");
            }

            rangeName = "custom";
        }
        else
        {
            rangeName = string.IsNullOrWhiteSpace(rangeRaw) ? "24h" : rangeRaw.Trim().ToLowerInvariant();
            var span = rangeName switch
            {
                "1h" => TimeSpan.FromHours(1),
                "6h" => TimeSpan.FromHours(6),
                "24h" => TimeSpan.FromHours(24),
                "7d" => TimeSpan.FromDays(7),
                _ => TimeSpan.Zero,
            };
            if (span == TimeSpan.Zero)
            {
                return new AppTraceInvalidQuery("invalid_filter", "range must be one of 1h, 6h, 24h, 7d.");
            }

            toMs = nowMs;
            fromMs = nowMs - (long)span.TotalMilliseconds;
        }

        return ParseCommonFilters(q, rangeName, fromMs, toMs, durationInMicroseconds: false);
    }

    public static AppTraceQueryParseOutcome ParseInternal(IQueryCollection q)
    {
        if (!long.TryParse(q["fromMs"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fromMs)
            || !long.TryParse(q["toMs"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var toMs)
            || fromMs > toMs)
        {
            return new AppTraceInvalidQuery("invalid_request", "Valid fromMs and toMs are required.");
        }

        return ParseCommonFilters(q, "internal", fromMs, toMs, durationInMicroseconds: true);
    }

    private static AppTraceQueryParseOutcome ParseCommonFilters(
        IQueryCollection q,
        string rangeName,
        long fromMs,
        long toMs,
        bool durationInMicroseconds)
    {
        var routeRaw = SingleOrNull(q, "route", out var multiRoute);
        if (multiRoute)
        {
            return new AppTraceInvalidQuery("invalid_filter", "Specify at most one route filter.");
        }

        string? route = null;
        var routePrefix = false;
        if (!string.IsNullOrWhiteSpace(routeRaw))
        {
            var trimmed = routeRaw.Trim();
            if (trimmed.EndsWith('*'))
            {
                routePrefix = true;
                trimmed = trimmed[..^1];
            }

            route = TraceSanitizer.NormalizeRoute(trimmed);
        }

        var statusRaw = SingleOrNull(q, "status", out var multiStatus);
        if (multiStatus || !AppTraceStatusFilter.TryParse(statusRaw, out var statusFilter))
        {
            return new AppTraceInvalidQuery("invalid_filter", "status must be ok, error, 2xx, 4xx, 5xx, or a status code 100..599.");
        }

        long? minUs = null;
        long? maxUs = null;
        var minKey = durationInMicroseconds ? "minDurationUs" : "minDurationMs";
        var maxKey = durationInMicroseconds ? "maxDurationUs" : "maxDurationMs";
        var minRaw = SingleOrNull(q, minKey, out var multiMin);
        var maxRaw = SingleOrNull(q, maxKey, out var multiMax);
        if (multiMin || multiMax)
        {
            return new AppTraceInvalidQuery("invalid_filter", "Specify at most one duration bound.");
        }

        if (!string.IsNullOrWhiteSpace(minRaw))
        {
            if (!long.TryParse(minRaw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMin))
            {
                return new AppTraceInvalidQuery("invalid_filter", $"{minKey} must be a non-negative integer.");
            }

            minUs = durationInMicroseconds ? parsedMin : parsedMin > long.MaxValue / 1000 ? long.MaxValue : parsedMin * 1000;
        }

        if (!string.IsNullOrWhiteSpace(maxRaw))
        {
            if (!long.TryParse(maxRaw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMax))
            {
                return new AppTraceInvalidQuery("invalid_filter", $"{maxKey} must be a non-negative integer.");
            }

            maxUs = durationInMicroseconds ? parsedMax : parsedMax > long.MaxValue / 1000 ? long.MaxValue : parsedMax * 1000;
        }

        if (minUs.HasValue && maxUs.HasValue && minUs.Value > maxUs.Value)
        {
            return new AppTraceInvalidQuery("invalid_filter", "minDuration cannot exceed maxDuration.");
        }

        var sortRaw = SingleOrNull(q, "sort", out var multiSort);
        if (multiSort)
        {
            return new AppTraceInvalidQuery("invalid_filter", "Specify at most one sort option.");
        }

        var sort = string.IsNullOrWhiteSpace(sortRaw) ? AppTraceSort.Recent : sortRaw.Trim().ToLowerInvariant() switch
        {
            "recent" => AppTraceSort.Recent,
            "slowest" => AppTraceSort.Slowest,
            _ => (AppTraceSort)255,
        };
        if ((byte)sort == 255)
        {
            return new AppTraceInvalidQuery("invalid_filter", "sort must be recent or slowest.");
        }

        var limitRaw = SingleOrNull(q, "limit", out var multiLimit);
        if (multiLimit)
        {
            return new AppTraceInvalidQuery("invalid_filter", "Specify at most one limit.");
        }

        var limit = AppTraceListQuery.DefaultLimit;
        if (!string.IsNullOrWhiteSpace(limitRaw))
        {
            if (!int.TryParse(limitRaw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit < 1
                || limit > AppTraceListQuery.MaxLimit)
            {
                return new AppTraceInvalidQuery("invalid_filter", $"limit must be between 1 and {AppTraceListQuery.MaxLimit}.");
            }
        }

        var tenantId = q["tenantId"].ToString();
        if (q.ContainsKey("tenantId") && (q["tenantId"].Count != 1 || string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128))
        {
            return new AppTraceInvalidQuery("invalid_filter", "Provide one tenant ID.");
        }

        return new AppTraceListQuery(rangeName, fromMs, toMs, route, routePrefix, statusFilter, minUs, maxUs, sort, limit, tenantId.Length == 0 ? null : tenantId);
    }

    private static string? SingleOrNull(IQueryCollection q, string key, out bool multiple)
    {
        multiple = false;
        if (!q.TryGetValue(key, out var values) || values.Count == 0)
        {
            return null;
        }

        if (values.Count > 1)
        {
            multiple = true;
            return null;
        }

        return values[0];
    }

    private static bool TryParseTimestampMs(string raw, out long ms)
    {
        ms = 0;
        var trimmed = raw.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            ms = num > 100_000_000_000L ? num : num * 1000L;
            return true;
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            ms = dto.ToUnixTimeMilliseconds();
            return true;
        }

        return false;
    }
}
