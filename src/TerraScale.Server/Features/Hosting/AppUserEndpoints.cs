using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class ListAppUsersEndpoint(RequestAuth auth, AppService? apps = null, AppIdentity? identity = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/users");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app users");
        Description("Lists accounts in the app's user directory, ordered by user ID. Pass limit (1-100, default 50) and the previous page's nextCursor." + " Requires auth:users:read, auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserList>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, identity, async (key, service) =>
        {
            var query = HttpContext.Request.Query;
            var limit = 50;
            if (query["limit"].Count > 1 || query["limit"].Count == 1
                && !int.TryParse(query["limit"][0], NumberStyles.None, CultureInfo.InvariantCulture, out limit))
            {
                limit = 0;
            }

            var cursor = query["cursor"].Count == 1 ? query["cursor"][0] : null;
            return await service.ListUsersAsync(key, limit, cursor, cancellationToken) switch
            {
                AppUserList list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
}

public sealed class GetAppUserEndpoint(RequestAuth auth, AppService? apps = null, AppIdentity? identity = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/users/{userId}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app user");
        Description("Returns one app user by the stable user ID used as the sign-in subject." + " Requires auth:users:read, auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserInfo>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, identity, async (key, service) =>
            await service.GetUserAsync(key, DatabaseAccess.RouteValue(HttpContext, "userId"), cancellationToken) switch
            {
                AppUserInfo user => Results.Json(user, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class DisableAppUserEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuth? appAuth = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/users/{userId}/disable");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Disable app user");
        Description("Blocks sign-in, ends every session and revokes every code and token issued for the user." + " Requires auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, appAuth, async (key, service) =>
            await service.DisableUserAsync(key, DatabaseAccess.RouteValue(HttpContext, "userId"), cancellationToken) switch
            {
                AppUserInfo user => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppUserDisabled, AuditTargets.AppUser, user.Id, user),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class EnableAppUserEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuth? appAuth = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/users/{userId}/enable");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Enable app user");
        Description("Lets a disabled user sign in again. Earlier sessions and tokens stay revoked." + " Requires auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, appAuth, async (key, service) =>
            await service.EnableUserAsync(key, DatabaseAccess.RouteValue(HttpContext, "userId"), cancellationToken) switch
            {
                AppUserInfo user => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppUserEnabled, AuditTargets.AppUser, user.Id, user),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class RevokeAppUserSessionsEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuth? appAuth = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/users/{userId}/revoke-sessions");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Revoke app user sessions");
        Description("Ends every session of the user and revokes every code and token issued to sign-in clients." + " Requires auth:users:write, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppUserInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, appAuth, async (key, service) =>
            await service.SignOutUserAsync(key, DatabaseAccess.RouteValue(HttpContext, "userId"), cancellationToken) switch
            {
                AppUserInfo user => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppUserSignedOut, AuditTargets.AppUser, user.Id, user),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}
