using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Pages.Account.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.Endpoints;

public sealed class AccountMfaSetupEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.MfaSetupAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountMfaViewModel.SetupAsync(scope.Client, scope.User.Id, scope.ProjectId, cancellationToken);
}

public sealed class AccountMfaConfirmEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.MfaConfirmAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountMfaViewModel.ConfirmAsync(scope.Client, form["code"], cancellationToken);
}

public sealed class AccountMfaDisableEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.MfaDisableAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountMfaViewModel.DisableAsync(scope.Client, new DisableMfaInput(form.Raw("password"), form["code"]), cancellationToken);
}

public sealed class AccountMfaRegenerateEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.MfaRegenerateAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountMfaViewModel.RegenerateRecoveryCodesAsync(scope.Client, new DisableMfaInput(form.Raw("password"), form["code"]), cancellationToken);
}
