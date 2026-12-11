using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class RenamePasskeyEndpoint(RequestAuth auth, PasskeyStore passkeys)
    : Endpoint<RenamePasskeyRequest, IResult>
{
    public override void Configure()
    {
        Patch("/auth/passkeys/{id}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Rename passkey");
        Description("Updates the display label of a passkey owned by the signed-in account. Requires a user session.");
        Produces<PasskeyInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(RenamePasskeyRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var id = HttpContext.Request.RouteValues["id"]?.ToString() ?? string.Empty;
        return AccountAccess.WithUserAsync(auth, HttpContext, user => RenameAsync(user, id, request.Name, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> RenameAsync(AuthenticatedUser user, string id, string name, CancellationToken cancellationToken)
    {
        var outcome = await passkeys.RenameAsync(user.UserId, id, name, cancellationToken);
        return outcome switch
        {
            PasskeyInfo info => Results.Json(info, ServerJson.Options),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            PasskeyNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "passkey_not_found", "Passkey not found."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
