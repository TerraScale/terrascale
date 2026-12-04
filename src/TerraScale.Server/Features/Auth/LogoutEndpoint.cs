using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class LogoutEndpoint(SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/auth/logout");
        AuthenticateInHandler();
        Tags("Auth");
        Produces<LogoutResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (RequestAuth.ExtractToken(HttpContext) is { } token)
        {
            await systemStore.RevokeSessionAsync(token, cancellationToken);
        }

        AuthHttp.DeleteSessionCookie(HttpContext);
        return Results.Json(new LogoutResponse(true), AuthJsonContext.Default.LogoutResponse);
    }
}
