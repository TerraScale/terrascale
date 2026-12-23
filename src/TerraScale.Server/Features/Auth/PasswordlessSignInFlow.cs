using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

internal static class PasswordlessSignInFlow
{
    public static async ValueTask<IResult> CompleteAsync(
        HttpContext context,
        SystemStore systemStore,
        MfaStore mfaStore,
        AccountTakeoverRecovery recovery,
        PlatformBootstrap platformBootstrap,
        PasswordlessSignInConsumed consumed,
        CancellationToken cancellationToken)
    {
        if (consumed.FirstVerification)
        {
            var recovered = await recovery.RecoverAsync(context, consumed.User.Id, null, cancellationToken);
            if (recovered is SystemStorageError failure)
            {
                return AccountAccess.StorageFailure(failure);
            }
        }

        var enabled = await mfaStore.IsEnabledAsync(consumed.User.Id, cancellationToken);
        return enabled switch
        {
            bool required when required => await ChallengeAsync(context, mfaStore, consumed.User, cancellationToken),
            bool => await SignInAsync(context, systemStore, platformBootstrap, consumed.User, cancellationToken),
            SystemStorageError => AuthHttp.Busy(context, AuthFailures.UnrecordedRetryAfter),
        };
    }

    private static async ValueTask<IResult> ChallengeAsync(
        HttpContext context,
        MfaStore mfaStore,
        UserInfo user,
        CancellationToken cancellationToken)
    {
        var challenge = await mfaStore.CreateChallengeAsync(user.Id, cancellationToken);
        return challenge switch
        {
            IssuedMfaChallenge issued => Results.Json(new MfaRequiredResponse(true, issued.ChallengeToken), ServerJson.Options),
            SystemStorageError => AuthHttp.Busy(context, AuthFailures.UnrecordedRetryAfter),
        };
    }

    private static async ValueTask<IResult> SignInAsync(
        HttpContext context,
        SystemStore systemStore,
        PlatformBootstrap platformBootstrap,
        UserInfo user,
        CancellationToken cancellationToken)
    {
        await platformBootstrap.EnsureForUserIfOwnerAsync(user, cancellationToken);
        var issued = await systemStore.IssueSessionAsync(user, AuthHttp.SignInClientOf(context), cancellationToken);
        return issued switch
        {
            AuthResponse auth => await AuthHttp.SignedInAsync(context, systemStore, auth, cancellationToken),
            SystemStorageError => AuthHttp.Busy(context, AuthFailures.UnrecordedRetryAfter),
        };
    }
}
