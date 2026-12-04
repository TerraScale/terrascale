using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class DeleteMeEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Produces<AccountDeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => DeleteAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> DeleteAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var deleted = await systemStore.DeleteAccountAsync(user.UserId, cancellationToken);
        return deleted switch
        {
            AccountDeletedResponse response => Deleted(response),
            UserNotFound => AccountAccess.UserGone(),
            SystemBusy busy => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private IResult Deleted(AccountDeletedResponse response)
    {
        AuthHttp.DeleteSessionCookie(HttpContext);
        return Results.Json(response, ServerJson.Options);
    }
}
