using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class UnlinkSocialIdentityEndpoint(RequestAuth auth, AuthStore authStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/auth/social/{provider}");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Unlink a social account");
        Description("Removes the linked Google or GitHub account from the signed-in user. Rejected with 409 last_auth_method when it is the only way left to sign in, because the account has no password and no other linked provider. Requires a user session.");
        Produces<SocialIdentityUnlinkedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => UnlinkAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> UnlinkAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var provider = AuthHttp.RouteValue(HttpContext, "provider");
        if (provider is not (SocialAuthAdapter.Google or SocialAuthAdapter.GitHub))
        {
            return NotLinked(provider);
        }

        var unlinked = await authStore.UnlinkSocialIdentityAsync(user.UserId, provider, cancellationToken);
        return unlinked switch
        {
            SocialIdentityUnlinkedResponse response => Results.Json(response, ServerJson.Options),
            SocialIdentityNotLinked missing => NotLinked(missing.Provider),
            SocialLastAuthMethod last => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "last_auth_method",
                $"{last.Provider} is the only way to sign in to this account. Set a password or link another provider before unlinking it."),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private static IResult NotLinked(string provider) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "social_identity_not_found", $"No '{provider}' account is linked to this user.");
}
