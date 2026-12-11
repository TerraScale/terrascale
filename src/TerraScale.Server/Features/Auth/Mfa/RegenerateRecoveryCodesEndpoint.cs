using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class RegenerateRecoveryCodesEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    MfaStore mfaStore,
    AuthLedger ledger,
    TimeProvider timeProvider) : Endpoint<MfaDisableRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/mfa/recovery-codes");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Regenerate MFA recovery codes");
        Description("Replaces all existing two-factor recovery codes with 8 fresh single-use codes after verifying the account password (skipped when no password is set) and a current 6-digit authenticator code. Requires a user session. Rate limited.");
        Produces<MfaRecoveryCodesResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(MfaDisableRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return AccountAccess.WithUserAsync(auth, HttpContext, user => CheckPasswordAsync(user, request, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> CheckPasswordAsync(AuthenticatedUser user, MfaDisableRequest request, CancellationToken cancellationToken)
    {
        var checkedPassword = await systemStore.CheckPasswordAsync(user.UserId, request.Password, cancellationToken);
        return checkedPassword switch
        {
            PasswordAccepted => await VerifyTotpAsync(user, request, cancellationToken),
            PasswordNotSet => await VerifyTotpAsync(user, request, cancellationToken),
            WrongPassword wrong => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_credentials", wrong.Message),
            AccountLocked locked => AuthHttp.AccountLocked(HttpContext, locked.RetryAt - timeProvider.GetUtcNow()),
            AuthThrottled throttled => AuthHttp.Throttled(HttpContext, throttled.RetryAfter),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> VerifyTotpAsync(AuthenticatedUser user, MfaDisableRequest request, CancellationToken cancellationToken)
    {
        var verified = await mfaStore.VerifyTotpOnlyAsync(user.UserId, request.Code, cancellationToken);
        return verified switch
        {
            MfaVerified factor => await ConsumeFactorAsync(user, factor, cancellationToken),
            MfaNotEnabled => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "mfa_not_enabled", "Two-factor authentication is not enabled."),
            MfaCodeRejected rejected => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_mfa_code", rejected.Reason),
            MfaLocked locked => AuthHttp.MfaLocked(HttpContext, locked.RetryAt - timeProvider.GetUtcNow()),
            MfaBusy busy => AuthHttp.Throttled(HttpContext, busy.RetryAfter),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> ConsumeFactorAsync(AuthenticatedUser user, MfaVerified factor, CancellationToken cancellationToken)
    {
        var reuse = await ledger.RecordAndCheckAsync([mfaStore.FactorRedemption(factor, string.Empty)], cancellationToken);
        return reuse switch
        {
            SingleRedemption => await RegenerateAsync(user, cancellationToken),
            ReuseDetected => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_mfa_code", "The code was already used; try the next code from your authenticator app."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RegenerateAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var regenerated = await mfaStore.RegenerateRecoveryCodesAsync(user.UserId, cancellationToken);
        return regenerated switch
        {
            MfaRecoveryCodesResponse response => Results.Json(response, ServerJson.Options),
            MfaNotEnabled => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "mfa_not_enabled", "Two-factor authentication is not enabled."),
            MfaConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "mfa_conflict", conflict.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
