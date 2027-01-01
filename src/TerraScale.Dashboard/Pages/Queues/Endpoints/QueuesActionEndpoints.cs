using TerraScale.Dashboard.Pages.Queues.Models;
using TerraScale.Dashboard.Pages.Queues.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Queues.Endpoints;

public abstract class QueueActionEndpoint : WorkspaceActionEndpoint
{
    private readonly DashboardTabScopes _scopes;
    private readonly QueuesViewModel _viewModel;

    protected QueueActionEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : base(scopes)
    {
        _scopes = scopes;
        _viewModel = viewModel;
    }

    protected override string TabKey => QueuesRoutes.Key;

    protected virtual bool CloseDialogs => false;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(view);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return WorkspaceResponses.Invalid("Select a project first.");
        }

        var role = await scope.Client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo p => p.Role,
            ApiFailure => ProjectRoles.Viewer,
        };
        if (role is not (null or ProjectRoles.Owner or ProjectRoles.Admin))
        {
            return WorkspaceResponses.Invalid("Admin access required to manage queues.");
        }

        return await RunAsync(scope, projectId, form, view, cancellationToken) switch
        {
            QueueActionSuccess ok => Finish(ok, scope, projectId, view),
            QueueActionInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
            QueueActionApiError api => DashboardErrorMapper.Toast(api.Failure),
        };
    }

    private DatastarResponse Finish(QueueActionSuccess ok, DashboardTabScope scope, string projectId, WorkspaceView view)
    {
        var query = QueuesQuery.From(view);
        if (ok.Deleted)
        {
            query = new QueuesQuery(string.Empty, string.Empty, QueuesRoutes.DefaultTab, QueueText.ReadyState, string.Empty, query.Range, string.Empty, "problems", string.Empty);
        }

        return DatastarResults.Stream(async (writer, ct) =>
        {
            await QueuesRenderer.RenderAsync(_scopes, _viewModel, writer, scope, query, pushUrl: ok.Deleted, ct);
            if (CloseDialogs)
            {
                await writer.ExecuteScriptAsync("document.querySelectorAll('dialog[open]').forEach(d => d.close());", autoRemove: true, ct);
            }

            if (ok.ResetFormId is { Length: > 0 } formId)
            {
                await writer.ExecuteScriptAsync($"document.getElementById({DashboardJson.JsString(formId)})?.reset();", autoRemove: true, ct);
            }

            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, ok.Message, ok.Title, ct);
        });
    }

    protected abstract ValueTask<QueueActionOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken);
}

public sealed class QueueConfigureEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "configure";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.ConfigureAsync(scope.Client, projectId, form["db"], form["queue"], form["maxAttempts"], form["visibilitySeconds"], cancellationToken, resetNewForm: view[QueuesRoutes.TabField] != QueuesRoutes.SettingsTab,
            limits: form["extended"] == "true"
                ? new QueueLimitFields(form["deduplicationSeconds"], form["contentDeduplication"] == "true", form["dropExpired"] == "true", form["maxInFlight"], form["rateMessages"], form["rateSeconds"])
                : null);
}

public sealed class QueueSendEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "send";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.SendAsync(scope.Client, projectId, form["db"], form["queue"], form["body"], form["delaySeconds"], form["group"], form["deduplicationId"], form["priority"], form["expirySeconds"], cancellationToken);
}

public sealed class QueueReplayEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "replay";

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.ReplayOneAsync(scope.Client, projectId, form["db"], form["queue"], form["messageId"], cancellationToken);
}

public sealed class QueueReplaySelectedEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "replay-selected";

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.ReplaySelectedAsync(scope.Client, projectId, form["db"], form["queue"], form["messageIds"], cancellationToken);
}

public sealed class QueueReplayGroupEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "replay-group";

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.ReplayGroupAsync(scope.Client, projectId, form["db"], form["queue"], form["signature"], cancellationToken);
}

public sealed class QueueReplayAllEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "replay-all";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.ReplayAllAsync(scope.Client, projectId, form["db"], form["queue"], cancellationToken);
}

public sealed class QueuePurgeEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "purge";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.PurgeAsync(scope.Client, projectId, form["db"], form["queue"], form["state"], form["olderThanDays"], form["limit"], form[DashboardConfirm.NameField], cancellationToken);
}

public sealed class QueueDeleteEndpoint(DashboardTabScopes scopes, QueuesViewModel viewModel) : QueueActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "delete";
    protected override bool CloseDialogs => true;

    protected override ValueTask<QueueActionOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesViewModel.DeleteAsync(scope.Client, projectId, form["db"], form["queue"], form["force"] == "true", form[DashboardConfirm.NameField], cancellationToken);
}
