using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys.Endpoints;

public abstract class KeysActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => KeysRoutes.Key;

    protected KeysViewModel ViewModel => viewModel;

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        await KeysRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
        await writer.ExecuteScriptAsync(KeysRoutes.CloseSlideOversScript, autoRemove: true, cancellationToken);
    }
}

public sealed class CreateApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/create";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        ViewModel.CreateApiKeyAsync(
            scope.Client,
            projectId,
            new CreateApiKeyInput(form["name"], ConsoleActions.FormValues(HttpContext, "scopes"), form["expiresInDays"]),
            cancellationToken);
}

public sealed class RotateApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/rotate";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.RotateApiKeyAsync(scope.Client, projectId, form["keyId"], cancellationToken);
}

public sealed class RevokeApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/revoke";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.RevokeApiKeyAsync(scope.Client, projectId, form["keyId"], cancellationToken);
}

public sealed class CreateOAuthClientActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/create";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.CreateOAuthClientAsync(
            scope.Client,
            projectId,
            new CreateOAuthClientInput(form["name"], form.Raw("redirectUris"), ConsoleActions.FormValues(HttpContext, "scopes"), form["clientType"]),
            cancellationToken);
}

public sealed class UpdateOAuthClientActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/update";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.UpdateOAuthClientAsync(
            scope.Client,
            projectId,
            new UpdateOAuthClientInput(form["clientId"], form["name"], form.Raw("redirectUris")),
            cancellationToken);
}

public sealed class RotateOAuthSecretActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/rotate-secret";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.RotateOAuthSecretAsync(scope.Client, projectId, form["clientId"], cancellationToken);
}

public sealed class DeleteOAuthClientActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/delete";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.DeleteOAuthClientAsync(scope.Client, projectId, form["clientId"], cancellationToken);
}
