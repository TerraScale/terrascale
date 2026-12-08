using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class DisableMfaEndpoint(RequestAuth auth, SystemStore systemStore, MfaStore mfaStore, AuthLedger ledger, TimeProvider timeProvider)
    : Endpoint<MfaDisableRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/mfa/disable");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Disable two-factor authentication");
        Description("Disables two-factor authentication after verifying the account password (accounts without a password skip it) and a current TOTP or single-use recovery code. Pending sign-in challenges are revoked. A wrong password counts toward the sign-in limit of the account (429 account_locked) and too many invalid codes lock two-factor sign-in (429 mfa_locked), on every node. Requires a user session. Rate limited.");
        Produces<MfaDisabledResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(MfaDisableRequest request, CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => CheckPasswordAsync(user, request, cancellationToken), cancellationToken);

    private async ValueTask<IResult> CheckPasswordAsync(AuthenticatedUser user, MfaDisableRequest request, CancellationToken cancellationToken)
    {
        var checkedPassword = await systemStore.CheckPasswordAsync(user.UserId, request.Password, cancellationToken);
        return checkedPassword switch
        {
            PasswordAccepted => await VerifyCodeAsync(user, request, cancellationToken),
            PasswordNotSet => await VerifyCodeAsync(user, request, cancellationToken),
            WrongPassword wrong => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_credentials", wrong.Message),
            AccountLocked locked => AuthHttp.AccountLocked(HttpContext, locked.RetryAt - timeProvider.GetUtcNow()),
            AuthThrottled throttled => AuthHttp.Throttled(HttpContext, throttled.RetryAfter),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> VerifyCodeAsync(AuthenticatedUser user, MfaDisableRequest request, CancellationToken cancellationToken)
    {
        var verified = await mfaStore.VerifyCodeAsync(user.UserId, request.Code, cancellationToken);
        return verified switch
        {
            MfaVerified factor => await ConsumeFactorAsync(user, factor, cancellationToken),
            MfaNotEnabled => await DisableAsync(user, cancellationToken),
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
            SingleRedemption => await DisableAsync(user, cancellationToken),
            ReuseDetected => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_mfa_code", "The code was already used; every sign-in made with it was revoked."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> DisableAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var disabled = await mfaStore.DisableAsync(user.UserId, cancellationToken);
        return disabled switch
        {
            MfaDisabledResponse response => Results.Json(response, ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
