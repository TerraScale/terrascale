using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Pages.Account.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.Endpoints;

public sealed class AccountSocialUnlinkEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.SocialUnlinkAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountSocialViewModel.UnlinkAsync(scope.Client, form["provider"], cancellationToken);
}
