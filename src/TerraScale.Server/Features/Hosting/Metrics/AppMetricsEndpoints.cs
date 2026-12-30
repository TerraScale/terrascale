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
using TerraScale.Server.Features.Hosting.Observe;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed class GetAppMetricsEndpoint(
    RequestAuth auth,
    FirstPaintReads reads,
    AppReleaseStore? releases = null,
    AppMetricsCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/metrics");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app metrics");
        Description("Returns request counts, errors by kind, duration percentiles, processor time, bytes transferred, active streams and sockets, background runs and failures, and dead-letter counts with ready-to-draw time series and totals grouped by release. Never includes user identifiers, paths with IDs, IP addresses, or charges.");
        QueryParameter("range", "Time window: 1h (default), 6h, 24h, 7d, 30d, or 90d.", JsonSchemaType.String);
        QueryParameter("release", "Optional release version filter.", JsonSchemaType.String);
        Produces<AppMetricsResponse>(StatusCodes.Status200OK);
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
        AppMetricsCluster metricsCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var releaseRaw = HttpContext.Request.Query["release"];
        string? release = null;
        if (releaseRaw.Count > 1)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_release", "Specify at most one release filter.");
        }

        if (releaseRaw.Count == 1 && !string.IsNullOrWhiteSpace(releaseRaw[0]))
        {
            release = releaseRaw[0]!.Trim();
            if (!IsValidReleaseVersion(release))
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_release", "Invalid release version.");
            }
        }

        var rangeRaw = HttpContext.Request.Query["range"];
        var range = rangeRaw.Count == 1 ? rangeRaw[0] : rangeRaw.Count > 1 ? string.Empty : null;
        var key = new AppKey(projectId, appName);

        var lookup = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (lookup is HostingError error)
        {
            return AppEndpointSupport.Error(error);
        }

        return await reads.ReadAsync(
            HttpContext,
            (askPeers, token) => metricsCluster.QueryAsync(key, range, release, askPeers, token),
            static outcome => outcome is AppMetricsResponse,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppMetricsResponse response => Results.Json(response, ServerJson.Options),
            AppMetricsInvalidRange invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_range", invalid.Message),
            AppMetricsStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }

    internal static bool IsValidReleaseVersion(string value)
    {
        if (value.Length is 0 or > 128)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class GetAppMetricsPartialEndpoint(
    PeerAuth peerAuth,
    AppMetricsConfig? config = null,
    AppMetricsStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppMetricsPeerClient.PartialPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AppMetricsPartialResponse>(StatusCodes.Status200OK);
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
        if (query.ContainsKey(AppMetricsPeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = query["project"].ToString();
        var app = query["app"].ToString();
        var release = query["release"].ToString() is { Length: > 0 } rel ? rel : null;
        var table = query["table"].ToString() switch
        {
            "m" => AppMetricsWindow.MinuteTable,
            "h" => AppMetricsWindow.HourTable,
            _ => null,
        };
        var to = long.MaxValue;
        if (!Identifiers.IsValidDocumentId(project)
            || !AppOrigins.IsValidName(app)
            || (release is not null && !GetAppMetricsEndpoint.IsValidReleaseVersion(release))
            || table is null
            || !TryLong(query["from"].ToString(), out var from)
            || (query.TryGetValue("to", out var end) && !TryLong(end.ToString(), out to))
            || !TryLong(query["step"].ToString(), out var step)
            || step is not (60 or 300 or 3600 or 86400))
        {
            return PeerAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_request",
                "project, app, table (m|h), from and step (60|300|3600|86400) are required.");
        }

        var window = new AppMetricsWindow(string.Empty, table, from, to, step);
        var outcome = await store.ReadLocalAsync(new AppKey(project, app), window, release, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppMetricsLocalData data => Results.Json(data.ToPartial(config.Node, config.Region), ServerJson.Options),
            AppMetricsStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }

    private static bool TryLong(string raw, out long value) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
