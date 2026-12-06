using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Team;

public sealed class TeamTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/team");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            TeamView.Key,
            scope => ValueTask.FromResult(TeamView.Fragment(scope, WorkspaceView.FromRequest(HttpContext, TeamView.Key), timeProvider.GetUtcNow())),
            cancellationToken);
}

public sealed class TeamStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/team");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, TeamView.Key, scope =>
        {
            var view = WorkspaceView.FromRequest(HttpContext, TeamView.Key);
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => TeamView.RenderAsync(writer, scope, view, trigger, timeProvider.GetUtcNow(), ct),
                TeamView.Relevant));
        }, cancellationToken);
}

public abstract class TeamActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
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
            TeamView.Key,
            scope => ConsoleActions.WithProject(scope, projectId => RunAsync(scope, projectId, cancellationToken)),
            cancellationToken);

    protected abstract ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken);

    protected DatastarResponse Fragment(DashboardTabScope scope) =>
        TeamView.Fragment(scope, WorkspaceView.FromRequest(HttpContext, TeamView.Key), timeProvider.GetUtcNow());

    protected DatastarResponse Done(DashboardTabScope scope, string message, string title) =>
        ConsoleActions.Then(Fragment(scope), DashboardTones.Ok, message, title);

    protected static DatastarResponse Invalid(string message, string title) => DashboardResponses.Toast(DashboardTones.Warn, message, title);

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await ExecuteAsync(scope, projectId, form, cancellationToken);
    }
}

public sealed class InviteMemberActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : TeamActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "members/invite";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var email = form["email"];
        var role = form["role"];
        if (email.Length is 0 or > TeamView.MaxEmailLength)
        {
            return Invalid("Enter the email address of the person to invite.", "Email required");
        }

        if (!TeamView.OwnerAssignableRoles.Contains(role, StringComparer.Ordinal))
        {
            return Invalid("Choose admin, member or viewer.", "Role required");
        }

        return await scope.Client.Projects.InviteMemberAsync(projectId, email, role, cancellationToken) switch
        {
            CreatedProjectInviteResponse created => ConsoleActions.Then(
                DashboardResponses.ThenReset(Fragment(scope).Then(TeamView.InviteReveal(created).PatchAsync), TeamView.InviteFormId),
                DashboardTones.Ok,
                $"Share the invite link with {created.Invite.Email}.",
                "Invite created"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class UpdateMemberRoleActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : TeamActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "members/role";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var userId = form["userId"];
        var role = form["role"];
        if (userId.Length == 0 || !TeamView.OwnerAssignableRoles.Contains(role, StringComparer.Ordinal))
        {
            return Invalid("Choose a member and a role of admin, member or viewer.", "Role required");
        }

        return await scope.Client.Projects.UpdateMemberRoleAsync(projectId, userId, role, cancellationToken) switch
        {
            ProjectMemberRoleResponse updated => Done(scope, $"The member is now {updated.Role}.", "Role updated"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class RemoveMemberActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : TeamActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "members/remove";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var userId = form["userId"];
        if (userId.Length == 0)
        {
            return Invalid("Choose the member to remove.", "Member required");
        }

        var revokeCreated = string.Equals(form["revokeCreated"], "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(form["revokeCreated"], "on", StringComparison.OrdinalIgnoreCase);
        return await scope.Client.Projects.RemoveMemberAsync(projectId, userId, revokeCreated, cancellationToken) switch
        {
            RemovedMemberResponse when string.Equals(userId, scope.User.Id, StringComparison.Ordinal) =>
                DatastarResults.Redirect(DashboardTabs.PageUrl(DashboardTabs.DefaultKey, null)),
            RemovedMemberResponse removed => Done(scope, RemovedMessage(removed), "Member removed"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private static string RemovedMessage(RemovedMemberResponse removed)
    {
        var revoked = removed.RevokedCredentials;
        var created = removed.CreatedCredentials;
        if (revoked.ApiKeys > 0 || revoked.Webhooks > 0)
        {
            return $"The member no longer has access to this project. Revoked {DashboardFormat.Count(revoked.ApiKeys)} API key(s) and disabled {DashboardFormat.Count(revoked.Webhooks)} webhook(s) they created.";
        }

        var remaining = created.ApiKeys + created.Webhooks + created.OAuthClients;
        return remaining > 0
            ? $"The member no longer has access to this project. They created {DashboardFormat.Count(created.ApiKeys)} API key(s), {DashboardFormat.Count(created.Webhooks)} webhook(s) and {DashboardFormat.Count(created.OAuthClients)} OAuth client(s) that are still active."
            : "The member no longer has access to this project.";
    }
}

public sealed class RevokeInviteActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : TeamActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "invites/revoke";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var inviteId = form["inviteId"];
        if (inviteId.Length == 0)
        {
            return Invalid("Choose the invite to revoke.", "Invite required");
        }

        return await scope.Client.Projects.RevokeInviteAsync(projectId, inviteId, cancellationToken) switch
        {
            DeletedResponse => Done(scope, "The invite link no longer works.", "Invite revoked"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}
