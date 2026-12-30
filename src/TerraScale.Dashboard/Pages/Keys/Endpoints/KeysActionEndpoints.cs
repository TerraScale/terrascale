using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys.Endpoints;

public abstract class KeysActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => KeysRoutes.Key;

    protected KeysViewModel ViewModel => viewModel;

    protected KeyTenantInput TenantsOf(DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return new KeyTenantInput(
            form["tenantMode"],
            form["tenantIds"],
            form["tenantTypes"],
            form["tenantPrefixes"],
            ConsoleActions.FormValues(HttpContext, "projectDatabases") is not [.., var last] || string.Equals(last, "true", StringComparison.OrdinalIgnoreCase));
    }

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

    protected override async ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var outcome = await ViewModel.CreateApiKeyAsync(
            scope.Client,
            projectId,
            new CreateApiKeyInput(form["name"], ConsoleActions.FormValues(HttpContext, "scopes"), form["expiresInDays"], scope.User.Info.EmailVerified) { Tenants = TenantsOf(form) },
            cancellationToken);
        if (outcome is ConsoleRevealed)
        {
            EndedKeys.Close(HttpContext, scope.User);
        }

        return outcome;
    }

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        await base.RenderTabAsync(writer, scope, view, cancellationToken);
        await writer.ExecuteScriptAsync(KeysRoutes.RemoveEndedNoticeScript, autoRemove: true, cancellationToken);
    }
}

public sealed class CloseEndedKeysActionEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => KeysRoutes.Key;

    protected override string ActionPath => KeysRoutes.CloseEndedAction;

    protected override ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        EndedKeys.Close(HttpContext, scope.User);
        return ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            await writer.ExecuteScriptAsync(KeysRoutes.RemoveEndedNoticeScript, autoRemove: true, ct)));
    }
}

public sealed class RotateApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/rotate";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.RotateApiKeyAsync(scope.Client, projectId, form["keyId"], scope.User.Info.EmailVerified, cancellationToken);
}

public sealed class RevokeApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/revoke";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.RevokeApiKeyAsync(scope.Client, projectId, form["keyId"], cancellationToken);
}

public sealed class UpdateApiKeyTenantsActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/tenants";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.UpdateKeyTenantsAsync(scope.Client, projectId, new UpdateKeyTenantsInput(form["keyId"], TenantsOf(form)), cancellationToken);
}
