using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Pages.Account.ViewModels;
using TerraScale.Dashboard.Pages.Account.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Account.Endpoints;

internal static class AccountRenderer
{
    public static async ValueTask RenderAsync(
        AccountViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope, actionError, cancellationToken);
        await DashboardResponses.PatchTabAsync<AccountTab>(writer, DashboardResponses.Parameters((nameof(AccountTab.Model), model)), cancellationToken);
    }

    public static WorkspaceRender For(AccountViewModel viewModel, DashboardTabScope scope) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, error, cancellationToken);

    public static ValueTask PatchMfaSetupAsync(DatastarWriter writer, MfaSetupModalModel model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(model);
        return writer.PatchComponentAsync<MfaSetupModal>(
            DashboardResponses.Parameters((nameof(MfaSetupModal.Model), model)),
            DashboardTabs.ModalSelector,
            DatastarPatchMode.Inner,
            cancellationToken);
    }

    public static ValueTask CloseMfaSetupAsync(DatastarWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.ExecuteScriptAsync($"document.getElementById({DashboardJson.JsString(AccountRoutes.MfaSetupModalId)})?.remove();", autoRemove: true, cancellationToken);
    }
}

public sealed class AccountTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, AccountViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AccountRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AccountRenderer.RenderAsync(viewModel, writer, scope, null, cancellationToken);
}

public sealed class AccountStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, AccountViewModel viewModel)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => AccountRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => AccountRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        AccountRenderer.RenderAsync(viewModel, writer, scope, null, cancellationToken);
}
