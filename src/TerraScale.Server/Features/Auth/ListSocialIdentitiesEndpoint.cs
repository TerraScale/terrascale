using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ListSocialIdentitiesEndpoint(RequestAuth auth, AuthStore authStore, SocialAuthAdapter social) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/social");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("List connected social accounts");
        Description("Returns the Google and GitHub accounts linked to the signed-in user, plus the social providers this node can link. Requires a user session.");
        Produces<SocialIdentityListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => LoadAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> LoadAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var listed = await authStore.ListSocialIdentitiesAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<SocialIdentityInfo> items => Results.Json(new SocialIdentityListResponse(items, AvailableProviders(social)), ServerJson.Options),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    public static IReadOnlyList<string> AvailableProviders(SocialAuthAdapter social)
    {
        ArgumentNullException.ThrowIfNull(social);
        var providers = new List<string>(2);
        foreach (var provider in (ReadOnlySpan<string>)[SocialAuthAdapter.Google, SocialAuthAdapter.GitHub])
        {
            if (social.ResolveProvider(provider) is SocialProviderReady)
            {
                providers.Add(provider);
            }
        }

        return providers;
    }
}
