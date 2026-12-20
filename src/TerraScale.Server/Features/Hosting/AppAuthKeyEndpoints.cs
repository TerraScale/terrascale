using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class ListAppAuthKeysEndpoint(RequestAuth auth, AppService? apps = null, AppAuthKeys? keys = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/auth/keys");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app sign-in signing keys");
        Description("Lists the ES256 keys the app's issuer publishes: the current signing key, the next key and, for a day after a rotation, the previous key." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthSigningKeys>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, keys, async (key, service) =>
            await service.ListAsync(key, cancellationToken) switch
            {
                AppAuthSigningKeys list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class RotateAppAuthKeyEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuthKeys? keys = null)
    : Endpoint<RotateAppAuthKeyRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/auth/keys/rotate");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Rotate the app sign-in signing key");
        Description("Starts signing with the published next key, publishes a new next key and keeps the previous key in JWKS for a day. Rotations are at least 10 minutes apart. Send retirePrevious: true after a suspected key leak to rotate at once and drop the previous key immediately, which also invalidates every token it signed." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthSigningKeys>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(RotateAppAuthKeyRequest request, CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, keys, async (key, service) =>
            await service.RotateAsync(key, request, cancellationToken) switch
            {
                AppAuthSigningKeys rotated => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppAuthKeyRotated, AuditTargets.AppAuthKey, rotated.Items[0].Kid, rotated),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}
