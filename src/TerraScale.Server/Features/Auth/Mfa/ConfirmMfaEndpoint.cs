using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class ConfirmMfaEndpoint(RequestAuth auth, MfaStore mfaStore) : Endpoint<MfaCodeRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/mfa/confirm");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Confirm two-factor setup");
        Description("Verifies a TOTP code against the pending secret and enables two-factor authentication. Requires a user session. Rate limited.");
        Produces<MfaConfirmResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(MfaCodeRequest request, CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ConfirmAsync(user, request, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ConfirmAsync(AuthenticatedUser user, MfaCodeRequest request, CancellationToken cancellationToken)
    {
        var confirmed = await mfaStore.ConfirmAsync(user.UserId, request.Code, cancellationToken);
        return confirmed switch
        {
            MfaConfirmResponse response => Results.Json(response, ServerJson.Options),
            MfaCodeRejected rejected => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_mfa_code", rejected.Reason),
            MfaNotPending => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "mfa_not_pending",
                "Start two-factor setup before confirming a code."),
            MfaAlreadyEnabled => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", "Two-factor authentication is already enabled."),
            MfaBusy busy => AuthHttp.Throttled(HttpContext, busy.RetryAfter),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
