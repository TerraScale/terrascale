using TerraScale.Dashboard.Pages.Account.Models;

namespace TerraScale.Dashboard.Pages.Account.ViewModels;

public static class AccountSocialViewModel
{
    public static async ValueTask<AccountCommandOutcome> UnlinkAsync(
        TerraScaleClient sdk,
        string rawProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(rawProvider);
        var provider = rawProvider.Trim();
        if (provider is not (SocialProviders.Google or SocialProviders.GitHub))
        {
            return new AccountValidationFailed("Choose a connected account to unlink.");
        }

        return await sdk.Auth.UnlinkSocialIdentityAsync(provider, cancellationToken) switch
        {
            SocialIdentityUnlinked => new AccountMutated(
                "Account unlinked",
                "Signing in again with a matching verified email can reconnect this provider."),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }
}
