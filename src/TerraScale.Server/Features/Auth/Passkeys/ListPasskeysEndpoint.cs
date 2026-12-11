using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class ListPasskeysEndpoint(RequestAuth auth, PasskeyStore passkeys) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/passkeys");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("List passkeys");
        Description("Lists the WebAuthn passkeys registered on the signed-in account, newest first. Requires a user session.");
        Produces<PasskeyListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return AccountAccess.WithUserAsync(auth, HttpContext, user => ListAsync(user, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> ListAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var outcome = await passkeys.ListAsync(user.UserId, cancellationToken);
        return outcome switch
        {
            IReadOnlyList<PasskeyInfo> items => Results.Json(new PasskeyListResponse(items), ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
