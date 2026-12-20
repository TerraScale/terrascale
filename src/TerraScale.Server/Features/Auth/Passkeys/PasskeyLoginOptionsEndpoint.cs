using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class PasskeyLoginOptionsEndpoint(AuthPageStore pages, PasskeyStore passkeys) : Endpoint<PasskeyLoginOptionsRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/passkeys/login/options");
        AllowAnonymous();
        Tags("Auth");
        Summary("Start passkey sign-in");
        Description("Creates a single-use WebAuthn authentication challenge valid for 5 minutes using discoverable credentials without revealing whether an account or passkey exists. Rate limited.");
        Produces<PasskeyLoginOptionsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(PasskeyLoginOptionsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.PasskeyKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var outcome = await passkeys.CreateLoginOptionsAsync(cancellationToken);
        return outcome switch
        {
            PasskeyLoginOptionsResponse response => Results.Json(response, ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
