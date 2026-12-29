using TerraScale.Dashboard.Pages.Apps.Endpoints;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traffic;

public sealed class SaveAppAlertsActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppTrafficRoutes.AlertsAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppTrafficViewModel.SaveAlertsAsync(scope.Client, projectId, form, cancellationToken);
}
