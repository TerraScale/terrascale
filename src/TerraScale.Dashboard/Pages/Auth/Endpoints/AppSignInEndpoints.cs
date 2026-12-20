using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class CreateAppSignInClientEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => AppSignInModel.CreateAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppSignInViewModel.CreateAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class UpdateAppSignInClientEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => AppSignInModel.UpdateAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppSignInViewModel.UpdateAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class RotateAppSignInSecretEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => AppSignInModel.RotateAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppSignInViewModel.RotateAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class RotateAppSignInKeyEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => AppSignInModel.RotateKeyAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppSignInViewModel.RotateKeyAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeleteAppSignInClientEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => AppSignInModel.DeleteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppSignInViewModel.DeleteAsync(scope.Client, projectId, form, cancellationToken);
}
