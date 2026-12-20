using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class PasskeyRegisterVerifyEndpoint(
    RequestAuth auth,
    AccountStepUp stepUp,
    TimeProvider timeProvider,
    PasskeyStore passkeys)
    : Endpoint<PasskeyRegisterVerifyRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/passkeys/register/verify");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Complete passkey registration");
        Description("Verifies a WebAuthn attestation payload (ES256 or RS256) and saves the passkey on the signed-in account. Requires a step-up verified registration challenge or step-up fields in the request body. " + AccountStepUpHttp.Summary);
        Produces<PasskeyInfo>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override ValueTask<IResult> HandleAsync(PasskeyRegisterVerifyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthHttp.NoStore(HttpContext);
        return AccountAccess.WithUserAsync(auth, HttpContext, user => VerifyStepUpThenRegisterAsync(user, request, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> VerifyStepUpThenRegisterAsync(AuthenticatedUser user, PasskeyRegisterVerifyRequest request, CancellationToken cancellationToken)
    {
        var verified = await passkeys.HasStepUpRegistrationChallengeAsync(user.UserId, user.SessionId, request.ChallengeId, cancellationToken);
        return verified switch
        {
            bool preVerified when preVerified => await RegisterAsync(user, request, allowLegacyRegister: false, cancellationToken),
            bool => await AccountStepUpHttp.WithStepUpAsync(
                auth,
                stepUp,
                timeProvider,
                HttpContext,
                new AccountStepUpRequest(request.Password, request.Code),
                steppedUp => RegisterAsync(steppedUp, request, allowLegacyRegister: true, cancellationToken),
                cancellationToken),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RegisterAsync(
        AuthenticatedUser user,
        PasskeyRegisterVerifyRequest request,
        bool allowLegacyRegister,
        CancellationToken cancellationToken)
    {
        var outcome = await passkeys.CompleteRegisterAsync(user.UserId, user.SessionId, request, allowLegacyRegister, cancellationToken);
        return outcome switch
        {
            PasskeyInfo info => Results.Json(info, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            PasskeyInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_passkey", invalid.Reason),
            SystemConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
