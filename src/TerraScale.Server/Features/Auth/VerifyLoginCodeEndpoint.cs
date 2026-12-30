using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed class VerifyLoginCodeEndpoint(
    AuthPageStore pages,
    AuthStore authStore,
    SystemStore systemStore,
    MfaStore mfaStore,
    AccountTakeoverRecovery recovery,
    PlatformBootstrap platformBootstrap,
    LocalRateLimiter limiter) : Endpoint<VerifyLoginCodeRequest, IResult>
{
    public const int VerifyLimitPerMinute = 10;

    public override void Configure()
    {
        Post("/auth/login/code/verify");
        AllowAnonymous();
        Tags("Auth");
        Summary("Verify email sign-in code");
        Description("Verifies a 6-digit email sign-in code, marks the account's email as verified, and returns a session token (also set as the ts_session cookie). When two-factor authentication is enabled, returns { mfaRequired: true, challengeToken } instead. When this is the first time the address is verified, the API keys, OAuth clients and webhooks created while it was unverified are revoked as well. Each code allows at most 5 wrong guesses before expiring. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(VerifyLoginCodeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.EmailCodeKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        if (AccountRules.NormalizeEmail(request.Email) is { } email
            && limiter.Acquire($"login-code-verify:{email}", VerifyLimitPerMinute) is RateLimitExceeded denied)
        {
            return AuthHttp.Throttled(HttpContext, denied.RetryAfter);
        }

        var outcome = await authStore.ConsumeLoginCodeAsync(request.Email, request.Code, cancellationToken);
        return outcome switch
        {
            PasswordlessSignInConsumed consumed => await PasswordlessSignInFlow.CompleteAsync(
                HttpContext,
                systemStore,
                mfaStore,
                recovery,
                platformBootstrap,
                consumed,
                cancellationToken),
            MailTokenInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_code", invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
