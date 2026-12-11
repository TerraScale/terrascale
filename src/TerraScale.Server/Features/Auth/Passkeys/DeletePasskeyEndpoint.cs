using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class DeletePasskeyEndpoint(RequestAuth auth, PasskeyStore passkeys)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/auth/passkeys/{id}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Delete passkey");
        Description("Removes a registered passkey from the signed-in account. Requires a user session.");
        Produces<PasskeyDeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var id = HttpContext.Request.RouteValues["id"]?.ToString() ?? string.Empty;
        return AccountAccess.WithUserAsync(auth, HttpContext, user => DeleteAsync(user, id, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> DeleteAsync(AuthenticatedUser user, string id, CancellationToken cancellationToken)
    {
        var outcome = await passkeys.DeleteAsync(user.UserId, id, cancellationToken);
        return outcome switch
        {
            bool => Results.Json(new PasskeyDeletedResponse(true), ServerJson.Options),
            PasskeyNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "passkey_not_found", "Passkey not found."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
