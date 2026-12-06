using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class SetupMfaEndpoint(RequestAuth auth, MfaStore mfaStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/auth/mfa/setup");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Start two-factor setup");
        Description("Creates or replaces a pending TOTP secret and 8 single-use recovery codes. Shown once; confirm with POST /auth/mfa/confirm. Requires a user session. Rate limited.");
        Produces<MfaSetupResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => SetupAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> SetupAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var setup = await mfaStore.BeginSetupAsync(user.UserId, user.Email, cancellationToken);
        return setup switch
        {
            MfaSetupResponse response => Results.Json(response, ServerJson.Options),
            MfaAlreadyEnabled => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "conflict",
                "Two-factor authentication is already enabled. Disable it before setting it up again."),
            MfaConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
