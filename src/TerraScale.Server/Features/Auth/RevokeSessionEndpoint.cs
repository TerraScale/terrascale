using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class RevokeSessionEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/auth/sessions/{sessionId}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Revoke session");
        Description("Revokes one of the signed-in user's sessions by id. Requires a user session.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => RevokeAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> RevokeAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var sessionId = AuthHttp.RouteValue(HttpContext, "sessionId");
        if (sessionId.Length is 0 or > 64)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "session_not_found", "Session not found.");
        }

        var revoked = await systemStore.RevokeUserSessionAsync(user.UserId, sessionId, cancellationToken);
        return revoked switch
        {
            bool => Results.Json(new DeletedResponse(sessionId), ServerJson.Options),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "session_not_found", nf.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
