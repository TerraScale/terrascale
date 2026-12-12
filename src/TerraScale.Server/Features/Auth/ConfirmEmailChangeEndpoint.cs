using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ConfirmEmailChangeEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    SystemStore systemStore,
    StripeCustomerSync customerSync,
    AuthFailures authFailures,
    LocalRateLimiter limiter) : Endpoint<ConfirmEmailChangeRequest, IResult>
{
    public const int ConfirmLimitPerMinute = 10;

    public override void Configure()
    {
        Post("/auth/email-change/confirm");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Confirm email address change");
        Description("Verifies the 6-digit code sent to the new address, updates the account's sign-in email, marks it as verified, and revokes all other active sessions. Requires a user session. Rate limited.");
        Produces<EmailChangedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override ValueTask<IResult> HandleAsync(ConfirmEmailChangeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return AccountAccess.WithUserAsync(auth, HttpContext, user => ConfirmAsync(user, request.Code, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> ConfirmAsync(AuthenticatedUser user, string code, CancellationToken cancellationToken)
    {
        if (limiter.Acquire($"email-change-confirm:{user.UserId}", ConfirmLimitPerMinute) is RateLimitExceeded denied)
        {
            return AuthHttp.Throttled(HttpContext, denied.RetryAfter);
        }

        var outcome = await authStore.ConfirmEmailChangeAsync(user, code, cancellationToken);
        return outcome switch
        {
            EmailChangeConfirmed confirmed => await FinishAsync(user, confirmed, cancellationToken),
            MailTokenInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_code", invalid.Reason),
            SystemConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "email_in_use", conflict.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> FinishAsync(AuthenticatedUser user, EmailChangeConfirmed confirmed, CancellationToken cancellationToken)
    {
        authFailures.ForgetGuesses(confirmed.OldEmail);
        var revoked = await systemStore.DeleteRevokedSessionsAsync(user.UserId, user.SessionId, cancellationToken);
        await customerSync.SyncAsync(user.UserId, includeName: false, cancellationToken);
        return revoked switch
        {
            int count => Results.Json(new EmailChangedResponse(confirmed.NewEmail, count), ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
