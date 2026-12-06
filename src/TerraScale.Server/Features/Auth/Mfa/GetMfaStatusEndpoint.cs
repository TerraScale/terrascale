using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class GetMfaStatusEndpoint(RequestAuth auth, MfaStore mfaStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/mfa");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Get two-factor status");
        Description("Returns whether TOTP two-factor authentication is enabled and how many recovery codes remain. Requires a user session.");
        Produces<MfaStatusResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => LoadAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> LoadAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var status = await mfaStore.GetStatusAsync(user.UserId, cancellationToken);
        return status switch
        {
            MfaStatusResponse response => Results.Json(response, ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
