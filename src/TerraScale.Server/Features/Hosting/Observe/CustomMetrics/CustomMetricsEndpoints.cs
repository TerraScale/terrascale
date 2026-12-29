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

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal sealed class GetAppCustomMetricsEndpoint(
    RequestAuth auth,
    AppReleaseStore? releases = null,
    CustomMetricsCluster? cluster = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/custom-metrics");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app custom metrics");
        Description("Returns custom count, gauge, and distribution metrics recorded via ts_telemetry, merged across servers into minute or hourly time series.");
        QueryParameter("range", "Time window: 1h (default), 6h, 24h, 7d, 30d, or 90d.", JsonSchemaType.String);
        QueryParameter("name", "Optional metric name filter.", JsonSchemaType.String);
        QueryParameter("tag", "Optional repeatable key=value tag filter.", JsonSchemaType.String);
        Produces<AppCustomMetricsResponse>(StatusCodes.Status200OK);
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
        CustomMetricsCluster metricsCluster,
        CancellationToken cancellationToken)
    {
        var appName = DatabaseAccess.RouteValue(HttpContext, "app");
        if (!AppOrigins.IsValidName(appName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Invalid application name.");
        }

        var query = HttpContext.Request.Query;
        var rangeRaw = query["range"];
        var range = rangeRaw.Count == 1 ? rangeRaw[0] : rangeRaw.Count > 1 ? string.Empty : null;

        string? nameFilter = null;
        var nameRaw = query["name"];
        if (nameRaw.Count > 1)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_filter", "Specify at most one metric name filter.");
        }

        if (nameRaw.Count == 1 && !string.IsNullOrWhiteSpace(nameRaw[0]))
        {
            if (!CustomMetricValidation.TryNormalizeName(nameRaw[0], out var normalized))
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_filter", "Invalid metric name filter.");
            }

            nameFilter = normalized;
        }

        var tagFilters = new List<KeyValuePair<string, string>>();
        var tagRaw = query["tag"];
        if (tagRaw.Count > CustomMetricsConfig.DefaultMaxTagsPerMetric)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_filter", "Too many tag filters.");
        }

        for (var i = 0; i < tagRaw.Count; i++)
        {
            var entry = tagRaw[i];
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var eq = entry.IndexOf('=');
            if (eq <= 0)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_filter", "Each tag filter must have the form key=value.");
            }

            var k = entry[..eq].Trim();
            var v = entry[(eq + 1)..];
            if (!CustomMetricValidation.IsValidTagKey(k))
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_filter", "Invalid tag filter key.");
            }

            tagFilters.Add(new KeyValuePair<string, string>(k, v));
        }

        var key = new AppKey(projectId, appName);
        var lookup = await releaseStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (lookup is HostingError error)
        {
            return AppEndpointSupport.Error(error);
        }

        return await metricsCluster.QueryAsync(key, range, nameFilter, tagFilters, cancellationToken).ConfigureAwait(false) switch
        {
            AppCustomMetricsResponse response => Results.Json(response, ServerJson.Options),
            CustomMetricsInvalidRange invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_range", invalid.Message),
            CustomMetricsStorageFailure failure => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }
}

internal sealed class GetAppCustomMetricsPartialEndpoint(
    PeerAuth peerAuth,
    CustomMetricsConfig? config = null,
    CustomMetricsStore? store = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + CustomMetricsPeerClient.PartialPath);
        AuthenticateInHandler();
        Tags("Apps");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<CustomMetricsPartialResponse>(StatusCodes.Status200OK);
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
        if (query.ContainsKey(CustomMetricsPeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = query["project"].ToString();
        var app = query["app"].ToString();
        string? nameFilter = null;
        if (query["name"].ToString() is { Length: > 0 } rawName)
        {
            if (!CustomMetricValidation.TryNormalizeName(rawName, out var normalized))
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid metric name.");
            }

            nameFilter = normalized;
        }

        var table = query["table"].ToString() switch
        {
            "m" => CustomMetricsWindow.MinuteTable,
            "h" => CustomMetricsWindow.HourTable,
            _ => null,
        };
        var to = long.MaxValue;
        if (!Identifiers.IsValidDocumentId(project)
            || !AppOrigins.IsValidName(app)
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

        var window = new CustomMetricsWindow(string.Empty, table, from, to, step);
        var outcome = await store.ReadLocalAsync(new AppKey(project, app), window, nameFilter, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            CustomMetricsLocalData data => Results.Json(data.ToPartial(config.Node, config.Region), ServerJson.Options),
            CustomMetricsStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }

    private static bool TryLong(string raw, out long value) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
