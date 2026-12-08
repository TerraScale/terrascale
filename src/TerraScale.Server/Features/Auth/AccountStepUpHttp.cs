using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public static class AccountStepUpHttp
{
    public const string Summary =
        "Requires a user session (API keys and OAuth access tokens are refused) and a step-up: the current password when the account has one, " +
        "an authenticator or recovery code when two-factor is enabled (a recovery code is used up), and for an account without a password a sign-in made in the last 10 minutes. " +
        "Missing parts answer 403 password_required, mfa_code_required or reauthentication_required; wrong ones 403 invalid_password or invalid_mfa_code. " +
        "Wrong passwords and codes count toward the same per-account limits as sign-in on every node (429 account_locked or mfa_locked).";

    public static ValueTask<IResult> WithStepUpAsync(
        RequestAuth auth,
        AccountStepUp stepUp,
        TimeProvider timeProvider,
        HttpContext context,
        AccountStepUpRequest request,
        Func<AuthenticatedUser, ValueTask<IResult>> next,
        CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(
            auth,
            context,
            async user => await stepUp.VerifyAsync(user.UserId, RequestAuth.ExtractToken(context), request, cancellationToken) switch
            {
                StepUpPassed => await next(user),
                StepUpPasswordRequired => Refused("password_required", "Enter your current password to continue."),
                StepUpPasswordWrong wrong => Refused("invalid_password", wrong.Message),
                StepUpCodeRequired => Refused("mfa_code_required", "Enter an authenticator code or a recovery code to continue."),
                StepUpCodeWrong wrong => Refused("invalid_mfa_code", wrong.Reason),
                StepUpSignInRequired => Refused(
                    "reauthentication_required",
                    $"Sign in again, then retry within {(int)AccountStepUp.RecentSignIn.TotalMinutes} minutes of signing in."),
                AccountLocked locked => AuthHttp.AccountLocked(context, locked.RetryAt - timeProvider.GetUtcNow()),
                MfaLocked locked => AuthHttp.MfaLocked(context, locked.RetryAt - timeProvider.GetUtcNow()),
                AuthThrottled throttled => AuthHttp.Throttled(context, throttled.RetryAfter),
                AuthBusy busy => AuthHttp.Busy(context, busy.RetryAfter),
                UserNotFound => AccountAccess.UserGone(),
                SystemStorageError s => AccountAccess.StorageFailure(s),
            },
            cancellationToken);

    private static IResult Refused(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, code, message);
}
