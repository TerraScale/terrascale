using System.Globalization;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class GetAppLogsEndpoint(RequestAuth auth, AppService? apps = null)
    : EndpointWithoutRequest<IResult>
{
    private const int DefaultLimit = 50;

    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/logs");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List recent app executions");
        Description($"Returns the newest execution records for an app, newest first: start time, duration, HTTP method, trigger, status, release version and a fixed error code. Records never include paths, query strings, bodies, headers, messages or user identifiers. Only the serving instance keeps them in memory, up to {AppLogs.MaxPerApp} per app, and they are lost on restart or app deletion. Requires the admin scope for API keys.");
        QueryParameter("limit", $"Optional number of records to return (1-{AppLogs.MaxPerApp}, default {DefaultLimit}).", JsonSchemaType.Integer);
        Produces<AppLogPage>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (apps is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await ListAsync(apps, granted.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(AppService service, string projectId, CancellationToken cancellationToken)
    {
        var raw = HttpContext.Request.Query["limit"];
        var limit = DefaultLimit;
        if (raw.Count > 1 || (raw.Count == 1
            && !int.TryParse(raw[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)))
        {
            limit = 0;
        }

        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.LogsAsync(key, limit, cancellationToken) switch
        {
            AppLogPage page => Results.Json(page, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
