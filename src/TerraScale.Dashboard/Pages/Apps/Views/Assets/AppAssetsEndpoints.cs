using TerraScale.Dashboard.Pages.Apps.Endpoints;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Assets;

public sealed class RollbackAssetBundleActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppAssetsRoutes.RollbackBundleAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppAssetsViewModel.RollbackBundleAsync(scope.Client, projectId, form, cancellationToken);
}
