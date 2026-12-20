using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class PasskeyRegisterOptionsEndpoint(
    RequestAuth auth,
    AccountStepUp stepUp,
    TimeProvider timeProvider,
    AuthStore authStore,
    PasskeyStore passkeys)
    : Endpoint<AccountStepUpRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/passkeys/register/options");
        Accepts<AccountStepUpRequest>("application/json", "*/*");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Start passkey registration");
        Description("Creates a single-use WebAuthn registration challenge valid for 5 minutes so the signed-in account can enroll a new passkey. The optional JSON body is {\"password\": string?, \"code\": string?}. " + AccountStepUpHttp.Summary);
        Produces<PasskeyRegisterOptionsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override ValueTask<IResult> HandleAsync(AccountStepUpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthHttp.NoStore(HttpContext);
        return AccountStepUpHttp.WithStepUpAsync(
            auth,
            stepUp,
            timeProvider,
            HttpContext,
            request,
            user => CreateAsync(user, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> CreateAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var loaded = await authStore.GetUserByIdAsync(user.UserId, cancellationToken);
        return loaded switch
        {
            UserInfo info => await OptionsAsync(info, user.SessionId, cancellationToken),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> OptionsAsync(UserInfo info, string? sessionId, CancellationToken cancellationToken)
    {
        var outcome = await passkeys.CreateRegisterOptionsAsync(info, sessionId, cancellationToken);
        return outcome switch
        {
            PasskeyRegisterOptionsResponse response => Results.Json(response, ServerJson.Options),
            SystemConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
