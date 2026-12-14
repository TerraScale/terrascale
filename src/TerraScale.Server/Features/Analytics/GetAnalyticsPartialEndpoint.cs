using System.Globalization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed class GetAnalyticsPartialEndpoint(
    PeerAuth peerAuth,
    AnalyticsConfig config,
    AnalyticsStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + AnalyticsPeerClient.PartialPath);
        AuthenticateInHandler();
        Tags("Analytics");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<AnalyticsPartialResponse>(StatusCodes.Status200OK);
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
            PeerAuthorized => await ServeAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ServeAsync(CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        if (query.ContainsKey(AnalyticsPeerClient.ProbeQuery))
        {
            return Results.NoContent();
        }

        var project = query["project"].ToString();
        var database = query["database"].ToString() is { Length: > 0 } named ? named : null;
        var table = query["table"].ToString() switch
        {
            "m" => AnalyticsWindow.MinuteTable,
            "h" => AnalyticsWindow.HourTable,
            _ => null,
        };
        var to = long.MaxValue;
        if (!Identifiers.IsValidDocumentId(project)
            || (database is not null && !Identifiers.IsValidName(database))
            || table is null
            || !TryLong(query["from"].ToString(), out var from)
            || (query.TryGetValue("to", out var end) && !TryLong(end.ToString(), out to))
            || !TryLong(query["step"].ToString(), out var step)
            || step is not (60 or 3600 or 86400))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "project, table (m|h), from and step (60|3600|86400) are required.");
        }

        var window = new AnalyticsWindow(string.Empty, table, from, to, step);
        var local = await store.LocalRollupAsync(project, window, database, cancellationToken);
        return local switch
        {
            MetricsRollup rollup => Results.Json(AnalyticsCluster.ToPartial(config.Node, config.Region, rollup), ServerJson.Options),
            AnalyticsStorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_error", failure.Message),
        };
    }

    private static bool TryLong(string raw, out long value) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
