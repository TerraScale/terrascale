using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ResetPasswordEndpoint(AuthStore authStore, AccountTakeoverRecovery recovery, AuthFailures authFailures)
    : Endpoint<ResetPasswordRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/reset-password");
        AllowAnonymous();
        Tags("Auth");
        Summary("Reset password");
        Description("Consumes the single-use token from a password reset email, sets a new password, marks the email address as verified, clears the account's failed-sign-in lockout and signs out every session and OAuth refresh token of the account. When this is the first time the address is verified, the API keys, OAuth clients and webhooks created while it was unverified are revoked as well. Rate limited.");
        Produces<PasswordResetResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var outcome = await authStore.ResetPasswordAsync(request.Token, request.NewPassword, cancellationToken);
        return outcome switch
        {
            PasswordResetConsumed reset => await RecoverAsync(reset, cancellationToken),
            MailTokenInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_token", invalid.Reason),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RecoverAsync(PasswordResetConsumed reset, CancellationToken cancellationToken)
    {
        authFailures.ForgetGuesses(reset.Email);
        var recovered = reset.FirstVerification
            ? await recovery.RecoverAsync(HttpContext, reset.UserId, keepSessionId: null, cancellationToken)
            : await recovery.AfterCutoffAsync(reset.UserId, keepSessionId: null, cancellationToken);
        if (recovered is SystemStorageError failure)
        {
            return AccountAccess.StorageFailure(failure);
        }

        if (AuthHttp.SessionCookie(HttpContext) is not null)
        {
            AuthHttp.DeleteSessionCookie(HttpContext);
        }

        return Results.Json(
            new PasswordResetResponse(true, recovered is AccountRecovered done ? done.RevokedSessions : 0),
            ServerJson.Options);
    }
}
