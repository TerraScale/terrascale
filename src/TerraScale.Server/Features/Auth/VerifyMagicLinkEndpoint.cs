using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed class VerifyMagicLinkEndpoint(
    AuthPageStore pages,
    AuthStore authStore,
    SystemStore systemStore,
    MfaStore mfaStore,
    AccountTakeoverRecovery recovery,
    PlatformBootstrap platformBootstrap) : Endpoint<VerifyMagicLinkRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/login/magic/verify");
        AllowAnonymous();
        Tags("Auth");
        Summary("Verify magic sign-in link");
        Description("Consumes the single-use token from a magic sign-in email, marks the account's email as verified, and returns a session token (also set as the ts_session cookie). When two-factor authentication is enabled, returns { mfaRequired: true, challengeToken } instead. When this is the first time the address is verified, the API keys, OAuth clients and webhooks created while it was unverified are revoked as well. Tokens expire after 10 minutes. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(VerifyMagicLinkRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.MagicLinkKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var outcome = await authStore.ConsumeMagicLinkAsync(request.Token, cancellationToken);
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
            MailTokenInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_token", invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
