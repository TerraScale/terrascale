using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Account;

public static class AccountSocialView
{
    public const string UnlinkAction = "social/unlink";
}

public sealed class AccountSocialUnlinkEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => AccountSocialView.UnlinkAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var provider = form["provider"].Trim();
        if (provider is not (SocialProviders.Google or SocialProviders.GitHub))
        {
            return WorkspaceResponses.Invalid("Choose a connected account to unlink.");
        }

        var unlinked = await scope.Client.Auth.UnlinkSocialIdentityAsync(provider, cancellationToken);
        return unlinked switch
        {
            SocialIdentityUnlinked => WorkspaceResponses.Success(
                "Account unlinked",
                "That provider can no longer sign in to your TerraScale account.",
                AccountView.For(scope, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }
}
