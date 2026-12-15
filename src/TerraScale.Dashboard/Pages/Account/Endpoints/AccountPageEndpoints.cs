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
        AccountStepUpRefused? stepUpRefused,
        CancellationToken cancellationToken,
        bool emailChangePending = false)
    {
        var model = await viewModel.LoadAsync(scope, actionError, stepUpRefused, cancellationToken, emailChangePending);
        await DashboardResponses.PatchTabAsync<AccountTab>(writer, DashboardResponses.Parameters((nameof(AccountTab.Model), model)), cancellationToken);
    }

    public static WorkspaceRender For(AccountViewModel viewModel, DashboardTabScope scope) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, error, null, cancellationToken);

    public static WorkspaceRender ForStepUp(AccountViewModel viewModel, DashboardTabScope scope, AccountStepUpRefused refused) =>
        (writer, _, cancellationToken) => RenderAsync(viewModel, writer, scope, null, refused, cancellationToken);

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

    public static ValueTask PatchMfaRecoveryAsync(DatastarWriter writer, MfaRecoveryModalModel model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(model);
        return writer.PatchComponentAsync<MfaRecoveryModal>(
            DashboardResponses.Parameters((nameof(MfaRecoveryModal.Model), model)),
            DashboardTabs.ModalSelector,
            DatastarPatchMode.Inner,
            cancellationToken);
    }

    public static async ValueTask CloseMfaSetupAsync(DatastarWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        await writer.PatchSignalsAsync(DialogClosedSignals, cancellationToken: cancellationToken);
        await writer.ExecuteScriptAsync(DashboardDialog.DismissScript(AccountRoutes.MfaSetupModalId), autoRemove: true, cancellationToken);
    }

    private static readonly string DialogClosedSignals = $"{{\"{DashboardTabs.DialogSignal}\":false}}";
}

public sealed class AccountTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, AccountViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AccountRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AccountRenderer.RenderAsync(viewModel, writer, scope, null, null, cancellationToken);
}
