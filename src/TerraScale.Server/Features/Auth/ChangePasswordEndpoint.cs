using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Features.Auth.OAuth;

namespace TerraScale.Server.Features.Auth;

public sealed class ChangePasswordEndpoint(RequestAuth auth, SystemStore systemStore, OAuthGrantStore grants, MfaStore mfaStore, TimeProvider timeProvider)
    : Endpoint<ChangePasswordRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/password");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Change password");
        Description("Changes the signed-in user’s password and revokes OAuth refresh tokens. Repeated incorrect attempts may temporarily lock sign-in.");
        Produces<PasswordChangedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(ChangePasswordRequest request, CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ChangeAsync(user, request, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ChangeAsync(AuthenticatedUser user, ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var changed = await systemStore.ChangePasswordAsync(user.UserId, RequestAuth.ExtractToken(HttpContext), request, cancellationToken);
        return changed switch
        {
            PasswordChangedResponse response => await RevokeRefreshTokensAsync(user.UserId, response, cancellationToken),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            WrongPassword wrong => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_credentials", wrong.Message),
            AccountLocked locked => AuthHttp.AccountLocked(HttpContext, locked.RetryAt - timeProvider.GetUtcNow()),
            AuthThrottled throttled => AuthHttp.Throttled(HttpContext, throttled.RetryAfter),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RevokeRefreshTokensAsync(string userId, PasswordChangedResponse response, CancellationToken cancellationToken)
    {
        var revoked = await grants.RevokeSubjectAsync(userId, cancellationToken);
        if (revoked is SystemStorageError s)
        {
            return AccountAccess.StorageFailure(s);
        }

        var challenges = await mfaStore.RevokeChallengesForUserAsync(userId, cancellationToken);
        return challenges switch
        {
            int => Results.Json(response, ServerJson.Options),
            SystemStorageError challengeFailure => AccountAccess.StorageFailure(challengeFailure),
        };
    }
}
