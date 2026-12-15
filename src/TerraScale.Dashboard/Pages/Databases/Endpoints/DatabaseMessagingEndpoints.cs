using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

public sealed class DatabaseQueueConfigureEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "queues/configure";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.ConfigureQueueAsync(
            scope.Client,
            projectId,
            new ConfigureQueueInput(form[DatabasesRoutes.DatabaseField], form["queue"], form["maxAttempts"], form["visibilitySeconds"]),
            cancellationToken);
}

public sealed class DatabaseQueueSendEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "queues/send";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.SendQueueMessageAsync(
            scope.Client,
            projectId,
            new SendQueueMessageInput(
                form[DatabasesRoutes.DatabaseField],
                form["queue"],
                form["body"],
                form["delaySeconds"],
                form["group"],
                form["deduplicationId"]),
            cancellationToken);
}

public sealed class DatabaseQueueReplayEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "queues/replay";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.ReplayDeadAsync(
            scope.Client,
            projectId,
            new ReplayDeadInput(form[DatabasesRoutes.DatabaseField], form["queue"], form["messageId"]),
            cancellationToken);
}

public sealed class DatabaseQueueReplayAllEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "queues/replay-all";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.ReplayAllDeadAsync(
            scope.Client,
            projectId,
            new ReplayAllDeadInput(form[DatabasesRoutes.DatabaseField], form["queue"], form["messageIds"]),
            cancellationToken);
}

public sealed class DatabaseChannelBroadcastEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "channels/broadcast";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.BroadcastAsync(
            scope.Client,
            projectId,
            new BroadcastInput(form[DatabasesRoutes.DatabaseField], form["channel"], form["event"], form["data"]),
            cancellationToken);
}
