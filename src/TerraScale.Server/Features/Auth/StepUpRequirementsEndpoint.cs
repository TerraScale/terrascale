using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class StepUpRequirementsEndpoint(RequestAuth auth, AccountStepUp stepUp) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/me/step-up");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Account step-up requirements");
        Description("Says what DELETE /auth/me and POST /auth/me/export need from this session: passwordRequired, codeRequired (two-factor is on), and for an account without a password signInRequired with recentSignInUntil, the end of the 10 minutes after this session signed in. Requires a user session.");
        Produces<AccountStepUpRequirements>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ReadAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ReadAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var required = await stepUp.RequirementsAsync(user.UserId, RequestAuth.ExtractToken(HttpContext), cancellationToken);
        return required switch
        {
            AccountStepUpRequirements requirements => Results.Json(requirements, ServerJson.Options),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
