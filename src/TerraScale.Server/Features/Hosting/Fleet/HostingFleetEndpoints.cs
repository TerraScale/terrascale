using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Metrics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed class GetInternalHostingFleetEndpoint(
    ServerConfig config,
    TimeProvider timeProvider,
    PeerAuth? peerAuth = null,
    AppFleetService? fleet = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/hosting/fleet");
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<HostingFleetResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (config.InternalPort is { } internalPort && HttpContext.Connection.LocalPort != internalPort)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The resource was not found.");
        }

        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (peerAuth is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Peer credentials are required.");
        }

        switch (peerAuth.Verify(HttpContext))
        {
            case PeerUnauthorized denied:
                return PeerAuth.UnauthorizedResult(denied);
            case PeerRefused refused:
                return PeerAuth.RefusedResult(refused);
            case PeerAuthorized:
                break;
        }

        var query = HttpContext.Request.Query;
        var sinceRaw = query["since"];
        if (sinceRaw.Count > 1)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Specify at most one since parameter.");
        }

        var since = sinceRaw.Count == 1 && !string.IsNullOrWhiteSpace(sinceRaw[0]) ? sinceRaw[0]!.Trim() : null;

        var cursorRaw = query["cursor"];
        if (cursorRaw.Count > 1)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Specify at most one cursor parameter.");
        }

        var cursor = cursorRaw.Count == 1 && !string.IsNullOrWhiteSpace(cursorRaw[0]) ? cursorRaw[0]!.Trim() : null;

        var limit = AppFleetCatalog.MaxPageSize;
        var limitRaw = query["limit"];
        if (limitRaw.Count > 1)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_limit", "Specify at most one limit parameter.");
        }

        if (limitRaw.Count == 1 && !string.IsNullOrWhiteSpace(limitRaw[0]))
        {
            if (!int.TryParse(limitRaw[0]!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out limit)
                || limit < 1
                || limit > AppFleetCatalog.MaxPageSize)
            {
                return PeerAuth.ErrorResult(
                    StatusCodes.Status400BadRequest,
                    "invalid_limit",
                    $"limit must be between 1 and {AppFleetCatalog.MaxPageSize}.");
            }
        }

        var response = fleet is null
            ? AppFleetService.Disabled(config, timeProvider, since, cursor)
            : await fleet.BuildAsync(since, cursor, limit, cancellationToken).ConfigureAwait(false);

        return HostingFleetCompression.AcceptsGzip(HttpContext.Request.Headers.AcceptEncoding)
            ? new GzipJsonResult<HostingFleetResponse>(response)
            : Results.Json(response, ServerJson.Options);
    }
}

internal sealed class GetProjectAppsMetricsEndpoint(
    RequestAuth auth,
    DashboardOptions console,
    ProjectAppsMetricsCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/metrics");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get project app metrics");
        Description("Returns merged traffic, error, latency, processor time, transfer, active stream/socket, and background failure summaries for every app in a project together with project totals and sparklines.");
        QueryParameter("range", "Time window: 1h (default), 24h, 7d, or 30d.", JsonSchemaType.String);
        Produces<ProjectAppsMetricsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (cluster is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await QueryAsync(granted.Project.Id, cluster, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> QueryAsync(
        string projectId,
        ProjectAppsMetricsCluster metricsCluster,
        CancellationToken cancellationToken)
    {
        var rangeRaw = HttpContext.Request.Query["range"];
        var range = rangeRaw.Count == 1 ? rangeRaw[0] : rangeRaw.Count > 1 ? string.Empty : null;

        var (outcome, refresh) = await metricsCluster.ReadAsync(projectId, range, console.IsFirstPaint(HttpContext), cancellationToken).ConfigureAwait(false);
        FirstPaint.Report(HttpContext, refresh);
        return outcome switch
        {
            ProjectAppsMetricsResponse response => Results.Json(response, ServerJson.Options),
            AppMetricsInvalidRange invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_range", invalid.Message),
            AppMetricsStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetProjectAppsMetricsPartialEndpoint(
    ServerConfig serverConfig,
    PeerAuth? peerAuth = null,
    AppMetricsConfig? config = null,
    AppMetricsStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AppMetricsPeerClient.ProjectPartialPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ProjectAppsPartialResponse>(StatusCodes.Status200OK);
        Produces(StatusCodes.Status204NoContent);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (serverConfig.InternalPort is { } internalPort && HttpContext.Connection.LocalPort != internalPort)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The resource was not found.");
        }

        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (peerAuth is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Peer credentials are required.");
        }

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
        var project = query["project"].ToString();
        var table = query["table"].ToString() switch
        {
            "m" => AppMetricsWindow.MinuteTable,
            "h" => AppMetricsWindow.HourTable,
            _ => null,
        };
        var to = long.MaxValue;
        if (!Identifiers.IsValidDocumentId(project)
            || table is null
            || !TryLong(query["from"].ToString(), out var from)
            || (query.TryGetValue("to", out var end) && !TryLong(end.ToString(), out to))
            || !TryLong(query["step"].ToString(), out var step)
            || step is not (300 or 3600 or 21600 or 86400))
        {
            return PeerAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_request",
                "project, table (m|h), from and step (300|3600|21600|86400) are required.");
        }

        var window = new AppMetricsWindow(string.Empty, table, from, to, step);
        var outcome = await store.ReadProjectLocalAsync(project, window, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            ProjectLocalMetricsData data => Results.Json(data.ToPartial(config.Node, config.Region), ServerJson.Options),
            AppMetricsStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }

    private static bool TryLong(string raw, out long value) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}

internal static class HostingFleetCompression
{
    public static bool AcceptsGzip(StringValues header)
    {
        if (header.Count == 0)
        {
            return false;
        }

        double? gzipQ = null;
        double? starQ = null;
        for (var i = 0; i < header.Count; i++)
        {
            var raw = header[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.AsSpan().Split(','))
            {
                var segment = raw.AsSpan(part).Trim();
                if (segment.IsEmpty)
                {
                    continue;
                }

                var semi = segment.IndexOf(';');
                var encoding = (semi >= 0 ? segment[..semi] : segment).Trim();
                var q = 1.0;
                if (semi >= 0)
                {
                    var param = segment[(semi + 1)..].Trim();
                    if (param.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                        && double.TryParse(param[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedQ))
                    {
                        q = parsedQ;
                    }
                }

                if (encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase)
                    || encoding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase))
                {
                    gzipQ = gzipQ is { } prev ? Math.Max(prev, q) : q;
                }
                else if (encoding.Equals("*", StringComparison.Ordinal))
                {
                    starQ = starQ is { } prev ? Math.Max(prev, q) : q;
                }
            }
        }

        var effective = gzipQ ?? starQ ?? 0.0;
        return effective > 0.0;
    }
}

internal sealed class GzipJsonResult<T>(T value) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers[HeaderNames.ContentEncoding] = "gzip";
        response.Headers[HeaderNames.Vary] = HeaderNames.AcceptEncoding;
        response.Headers[HeaderNames.CacheControl] = "no-store";

        await using var gzip = new GZipStream(response.Body, CompressionLevel.Fastest, leaveOpen: true);
        await JsonSerializer.SerializeAsync(gzip, value, ServerJson.Options, httpContext.RequestAborted).ConfigureAwait(false);
        await gzip.FlushAsync(httpContext.RequestAborted).ConfigureAwait(false);
    }
}
