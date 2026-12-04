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
        var token = RequestAuth.ExtractToken(HttpContext);
        if (token is not null)
        {
            await systemStore.RevokeSessionAsync(token, cancellationToken);
        }
        HttpContext.Response.Cookies.Delete(RequestAuth.SessionCookieName, new CookieOptions { Path = "/" });
        return Results.Json(new LogoutResponse(true), ServerJsonContext.Default.LogoutResponse);
    }
}
