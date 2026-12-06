using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ListSessionsEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/sessions");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("List sessions");
        Description("Lists the signed-in user's active sessions. Requires a user session.");
        Produces<SessionListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ListAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ListAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListSessionsAsync(user.UserId, RequestAuth.ExtractToken(HttpContext), cancellationToken);
        return listed switch
        {
            IReadOnlyList<SessionInfo> items => Results.Json(new SessionListResponse(items), ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
