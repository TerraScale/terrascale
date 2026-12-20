using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class ListAppUserSessionsEndpoint(RequestAuth auth, AppService? apps = null, AppIdentity? identity = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/users/{userId}/sessions");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app user sessions");
        Description("Lists the user's live hosted sessions. Each sid matches the sid claim in tokens issued from that session." + " Requires auth:users:read, auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserSessionList>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, identity, async (key, service) =>
            await service.ListSessionsAsync(key, DatabaseAccess.RouteValue(HttpContext, "userId"), cancellationToken) switch
            {
                AppUserSessionList list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class GetAppUserSessionEndpoint(RequestAuth auth, AppService? apps = null, AppIdentity? identity = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/users/{userId}/sessions/{sid}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app user session status");
        Description("Reports whether the hosted session with this sid is still live. Ended, expired or unknown sessions return active: false." + " Requires auth:users:read, auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserSession>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, identity, async (key, service) =>
            await service.GetSessionAsync(key, DatabaseAccess.RouteValue(HttpContext, "userId"), DatabaseAccess.RouteValue(HttpContext, "sid"), cancellationToken) switch
            {
                AppUserSession session => Results.Json(session, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}
