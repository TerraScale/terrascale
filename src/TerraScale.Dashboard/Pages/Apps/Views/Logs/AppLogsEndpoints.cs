using System.Text.Json;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Apps.Views.Logs;

public sealed class AppLogsStreamEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<IResult>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public override void Configure()
    {
        Get(AppLogsRoutes.StreamPath);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var projectId = DashboardUrls.Query(HttpContext, DashboardTabScopes.ProjectQuery);
        var app = DashboardUrls.Query(HttpContext, AppsRoutes.AppQuery);
        if (projectId is not { Length: > 0 } || app is not { Length: > 0 } || !AppsRoutes.IsValidName(app))
        {
            return Results.BadRequest();
        }

        return await scopes.ResolveAsync(HttpContext, AppsRoutes.Tab, cancellationToken) switch
        {
            DashboardTabScope scope => await StreamResultAsync(scope, projectId, app, cancellationToken),
            DashboardProjectUnavailable => Results.NotFound(),
            DashboardAnonymous => Results.Unauthorized(),
            DashboardUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            DashboardUnknownTab => Results.NotFound(),
        };
    }

    private async ValueTask<IResult> StreamResultAsync(
        DashboardTabScope scope,
        string projectId,
        string app,
        CancellationToken cancellationToken)
    {
        await StreamAsync(scope, projectId, app, cancellationToken);
        return Results.Empty;
    }

    private async ValueTask StreamAsync(
        DashboardTabScope scope,
        string projectId,
        string app,
        CancellationToken cancellationToken)
    {
        var level = AppLogsRoutes.ParseLevel(DashboardUrls.Query(HttpContext, AppLogsRoutes.LevelQuery));
        var kind = AppLogsRoutes.ParseKind(DashboardUrls.Query(HttpContext, AppLogsRoutes.KindQuery));
        var filter = new AppLogFilter
        {
            TenantId = DashboardUrls.Query(HttpContext, "tenantId"),
            Level = level,
            Kind = kind,
        };

        HttpContext.Response.StatusCode = StatusCodes.Status200OK;
        HttpContext.Response.ContentType = "text/event-stream; charset=utf-8";
        HttpContext.Response.Headers["X-Accel-Buffering"] = "no";

        await foreach (var evt in scope.Client.Apps.StreamLogsAsync(projectId, app, filter, cancellationToken))
        {
            var (eventName, payload) = evt switch
            {
                AppLogServersEvent servers => ("servers", JsonSerializer.Serialize(new
                {
                    servers = servers.Servers,
                    unavailableServers = servers.UnavailableServers,
                }, JsonOptions)),
                AppLogItem item => ("log", JsonSerializer.Serialize(AppLogRow.FromItem(item), JsonOptions)),
                AppLogGapEvent gap => ("gap", JsonSerializer.Serialize(new
                {
                    node = gap.Node,
                    missed = gap.Missed,
                }, JsonOptions)),
                ApiFailure failure => ("error", JsonSerializer.Serialize(new
                {
                    message = DashboardErrorMapper.Map(failure).Message,
                }, JsonOptions)),
            };

            await HttpContext.Response.WriteAsync($"event: {eventName}\ndata: {payload}\n\n", cancellationToken);
            await HttpContext.Response.Body.FlushAsync(cancellationToken);

            if (evt is ApiFailure)
            {
                break;
            }
        }
    }
}
