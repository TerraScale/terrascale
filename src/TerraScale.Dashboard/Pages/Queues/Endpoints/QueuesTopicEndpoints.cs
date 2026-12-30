using TerraScale.Dashboard.Pages.Queues.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.Endpoints;

public sealed class QueuePauseEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "pause";

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.PauseAsync(scope.Client, projectId, form["db"], form["queue"], form["paused"] == "true", cancellationToken);
}

public sealed class QueueCancelEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "cancel";

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.CancelAsync(scope.Client, projectId, form["db"], form["queue"], form["messageId"], cancellationToken);
}

public sealed class QueueFollowEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "follow";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.FollowAsync(scope.Client, projectId, form["db"], form["queue"], form["topic"], form["filter"], cancellationToken);
}

public sealed class QueueUnfollowEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "unfollow";

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.UnfollowAsync(scope.Client, projectId, form["db"], form["queue"], form["topic"], cancellationToken);
}

public sealed class QueuePublishEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "publish";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.PublishAsync(scope.Client, projectId, form["db"], form["queue"], form["topic"], form["body"], cancellationToken);
}
