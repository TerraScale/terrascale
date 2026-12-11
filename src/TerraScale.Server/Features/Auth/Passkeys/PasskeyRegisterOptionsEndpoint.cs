using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class PasskeyRegisterOptionsEndpoint(RequestAuth auth, AuthStore authStore, PasskeyStore passkeys)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/auth/passkeys/register/options");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Start passkey registration");
        Description("Creates a single-use WebAuthn registration challenge valid for 5 minutes so the signed-in account can enroll a new passkey. Requires a user session. Rate limited.");
        Produces<PasskeyRegisterOptionsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return AccountAccess.WithUserAsync(auth, HttpContext, user => CreateAsync(user, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> CreateAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var loaded = await authStore.GetUserByIdAsync(user.UserId, cancellationToken);
        return loaded switch
        {
            UserInfo info => await OptionsAsync(info, cancellationToken),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> OptionsAsync(UserInfo info, CancellationToken cancellationToken)
    {
        var outcome = await passkeys.CreateRegisterOptionsAsync(info, cancellationToken);
        return outcome switch
        {
            PasskeyRegisterOptionsResponse response => Results.Json(response, ServerJson.Options),
            SystemConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
