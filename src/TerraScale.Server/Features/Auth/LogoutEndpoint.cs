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
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var failed = false;
        var bearer = AuthHttp.BearerToken(HttpContext);
        if (bearer is { } bearerToken && bearerToken.StartsWith("ts_sess_", StringComparison.Ordinal))
        {
            failed = RevocationFailed(await systemStore.RevokeSessionAsync(bearerToken, cancellationToken));
        }

        if (AuthHttp.SessionCookie(HttpContext) is { } cookieToken && !string.Equals(cookieToken, bearer, StringComparison.Ordinal))
        {
            failed |= RevocationFailed(await systemStore.RevokeSessionAsync(cookieToken, cancellationToken));
        }

        AuthHttp.DeleteSessionCookie(HttpContext);
        return failed
            ? RequestAuth.StorageErrorResult("Could not confirm session revocation.")
            : Results.Json(new LogoutResponse(true), ServerJson.Options);
    }

    private static bool RevocationFailed(SessionRevokeOutcome outcome) => outcome switch
    {
        bool revoked => !revoked,
        SystemNotFound => false,
        SystemStorageError => true,
    };
}
