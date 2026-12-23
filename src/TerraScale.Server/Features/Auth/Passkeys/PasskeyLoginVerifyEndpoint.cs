using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class PasskeyLoginVerifyEndpoint(
    AuthPageStore pages,
    PasskeyStore passkeys,
    SystemStore systemStore,
    MfaStore mfaStore,
    PlatformBootstrap platformBootstrap) : Endpoint<PasskeyLoginVerifyRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/passkeys/login/verify");
        AllowAnonymous();
        Tags("Auth");
        Summary("Complete passkey sign-in");
        Description("Verifies a WebAuthn assertion (ES256 or RS256), updates the passkey signature counter, and issues a session token (also set as the ts_session cookie). If user verification was not performed by the authenticator and two-factor authentication is enabled, returns { mfaRequired: true, challengeToken }. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(PasskeyLoginVerifyRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.PasskeyKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var outcome = await passkeys.CompleteLoginAsync(request, cancellationToken);
        return outcome switch
        {
            PasskeyLoginVerified verified => await FinishAsync(verified, cancellationToken),
            PasskeyInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_passkey", invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> FinishAsync(PasskeyLoginVerified verified, CancellationToken cancellationToken)
    {
        if (!verified.UserVerified)
        {
            var mfa = await mfaStore.IsEnabledAsync(verified.User.Id, cancellationToken);
            if (mfa is SystemStorageError)
            {
                return AuthHttp.Busy(HttpContext, AuthFailures.UnrecordedRetryAfter);
            }

            if (mfa is bool enabled && enabled)
            {
                var challenge = await mfaStore.CreateChallengeAsync(verified.User.Id, cancellationToken);
                return challenge switch
                {
                    IssuedMfaChallenge mfaChallenge => Results.Json(new MfaRequiredResponse(true, mfaChallenge.ChallengeToken), ServerJson.Options),
                    SystemStorageError => AuthHttp.Busy(HttpContext, AuthFailures.UnrecordedRetryAfter),
                };
            }
        }

        await platformBootstrap.EnsureForUserIfOwnerAsync(verified.User, cancellationToken);
        var issued = await systemStore.IssueSessionAsync(verified.User, AuthHttp.SignInClientOf(HttpContext), cancellationToken);
        return issued switch
        {
            AuthResponse auth => await AuthHttp.SignedInAsync(HttpContext, systemStore, auth, cancellationToken),
            SystemStorageError => AuthHttp.Busy(HttpContext, AuthFailures.UnrecordedRetryAfter),
        };
    }
}
