using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

public sealed class DatabaseChannelBroadcastEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel, DashboardOptions options) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "channels/broadcast";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        options.ChannelsEnabled
            ? DatabasesViewModel.BroadcastAsync(
                scope.Client,
                projectId,
                new BroadcastInput(form[DatabasesRoutes.DatabaseField], form["channel"], form["event"], form["data"]),
                cancellationToken)
            : ValueTask.FromResult<DatabaseCommandOutcome>(new DatabaseValidationFailed("Realtime channels are disabled."));
}
