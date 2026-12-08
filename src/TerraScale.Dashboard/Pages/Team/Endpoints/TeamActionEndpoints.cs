using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Pages.Team.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Team.Endpoints;

public abstract class TeamActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => TeamRoutes.Key;

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        TeamRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
}

public sealed class InviteMemberActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "members/invite";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        TeamViewModel.InviteMemberAsync(scope.Client, projectId, new InviteMemberInput(form["email"], form["role"]), cancellationToken);
}

public sealed class UpdateMemberRoleActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "members/role";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        TeamViewModel.UpdateMemberRoleAsync(scope.Client, projectId, new UpdateMemberRoleInput(form["userId"], form["role"]), cancellationToken);
}

public sealed class RemoveMemberActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "members/remove";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        TeamViewModel.RemoveMemberAsync(scope.Client, projectId, scope.User.Id, new RemoveMemberInput(form["userId"]), cancellationToken);
}

public sealed class RevokeInviteActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "invites/revoke";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        TeamViewModel.RevokeInviteAsync(scope.Client, projectId, form["inviteId"], cancellationToken);
}
