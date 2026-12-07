using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Pages.Team.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Team.Endpoints;

public abstract class TeamActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    protected abstract string ActionPath { get; }

    public override void Configure()
    {
        Post($"/app/_/team/{ActionPath}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            TeamRoutes.Key,
            scope => ConsoleActions.WithProject(scope, projectId => RunAsync(scope, projectId, cancellationToken)),
            cancellationToken);

    protected abstract ValueTask<TeamCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken);

    private DatastarResponse Fragment(DashboardTabScope scope) =>
        TeamRenderer.Fragment(viewModel, scope, TeamRequest.ActionOf(HttpContext));

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var outcome = await ExecuteAsync(scope, projectId, form, cancellationToken);
        return outcome switch
        {
            TeamInviteRevealed revealed => ConsoleActions.Then(
                DashboardResponses.ThenReset(Fragment(scope).Then(revealed.Reveal.PatchAsync), revealed.ResetFormId),
                revealed.Tone,
                revealed.Message,
                revealed.Title),
            TeamMutated mutated => ConsoleActions.Then(Fragment(scope), mutated.Tone, mutated.Message, mutated.Title),
            TeamRedirected redirected => DatastarResults.Redirect(redirected.Url),
            TeamValidationFailed invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            TeamApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
        };
    }
}

public sealed class InviteMemberActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "members/invite";

    protected override ValueTask<TeamCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        TeamViewModel.InviteMemberAsync(scope.Client, projectId, new InviteMemberInput(form["email"], form["role"]), cancellationToken);
}

public sealed class UpdateMemberRoleActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "members/role";

    protected override ValueTask<TeamCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        TeamViewModel.UpdateMemberRoleAsync(scope.Client, projectId, new UpdateMemberRoleInput(form["userId"], form["role"]), cancellationToken);
}

public sealed class RemoveMemberActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "members/remove";

    protected override ValueTask<TeamCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var revokeCreated = string.Equals(form["revokeCreated"], "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(form["revokeCreated"], "on", StringComparison.OrdinalIgnoreCase);
        return TeamViewModel.RemoveMemberAsync(
            scope.Client,
            projectId,
            scope.User.Id,
            new RemoveMemberInput(form["userId"], revokeCreated),
            cancellationToken);
    }
}

public sealed class RevokeInviteActionEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : TeamActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "invites/revoke";

    protected override ValueTask<TeamCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        TeamViewModel.RevokeInviteAsync(scope.Client, projectId, form["inviteId"], cancellationToken);
}
