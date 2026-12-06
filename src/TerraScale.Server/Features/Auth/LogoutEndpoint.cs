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
        Summary("Log out");
        Description("Revokes the current session token or cookie and clears the session cookie.");
        Produces<LogoutResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var bearer = AuthHttp.BearerToken(HttpContext);
        if (bearer is { } bearerToken && bearerToken.StartsWith("ts_sess_", StringComparison.Ordinal))
        {
            await systemStore.RevokeSessionAsync(bearerToken, cancellationToken);
        }

        if (AuthHttp.SessionCookie(HttpContext) is { } cookieToken && !string.Equals(cookieToken, bearer, StringComparison.Ordinal))
        {
            await systemStore.RevokeSessionAsync(cookieToken, cancellationToken);
        }

        AuthHttp.DeleteSessionCookie(HttpContext);
        return Results.Json(new LogoutResponse(true), ServerJson.Options);
    }
}
