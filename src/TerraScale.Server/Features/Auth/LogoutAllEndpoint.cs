using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class LogoutAllEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/auth/logout-all");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Log out everywhere");
        Description("Revokes every session of the signed-in user and clears the session cookie. Requires a user session.");
        Produces<SessionsRevokedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => RevokeAllAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> RevokeAllAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var revoked = await systemStore.RevokeAllSessionsAsync(user.UserId, keepToken: null, cancellationToken);
        return revoked switch
        {
            int count => SignedOut(count),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private IResult SignedOut(int count)
    {
        AuthHttp.DeleteSessionCookie(HttpContext);
        return Results.Json(new SessionsRevokedResponse(count), ServerJson.Options);
    }
}
