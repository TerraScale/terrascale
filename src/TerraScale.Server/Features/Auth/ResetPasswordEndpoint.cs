using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ResetPasswordEndpoint(AuthStore authStore, SystemStore systemStore, MfaStore mfaStore) : Endpoint<ResetPasswordRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/reset-password");
        AllowAnonymous();
        Tags("Auth");
        Summary("Reset password");
        Description("Consumes the single-use token from a password reset email, sets a new password, marks the email address as verified, and signs out every session and OAuth refresh token of the account. Rate limited.");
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
            PasswordResetConsumed reset => await RevokeSessionsAsync(reset.UserId, cancellationToken),
            MailTokenInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_token", invalid.Reason),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RevokeSessionsAsync(string userId, CancellationToken cancellationToken)
    {
        var sessions = await systemStore.RevokeAllSessionsAsync(userId, keepToken: null, cancellationToken);
        if (sessions is SystemStorageError sessionFailure)
        {
            return AccountAccess.StorageFailure(sessionFailure);
        }

        var refresh = await authStore.RevokeUserRefreshTokensAsync(userId, cancellationToken);
        if (refresh is SystemStorageError refreshFailure)
        {
            return AccountAccess.StorageFailure(refreshFailure);
        }

        var challenges = await mfaStore.RevokeChallengesForUserAsync(userId, cancellationToken);
        if (challenges is SystemStorageError challengeFailure)
        {
            return AccountAccess.StorageFailure(challengeFailure);
        }

        if (AuthHttp.SessionCookie(HttpContext) is not null)
        {
            AuthHttp.DeleteSessionCookie(HttpContext);
        }

        return Results.Json(new PasswordResetResponse(true, sessions is int revoked ? revoked : 0), ServerJson.Options);
    }
}
