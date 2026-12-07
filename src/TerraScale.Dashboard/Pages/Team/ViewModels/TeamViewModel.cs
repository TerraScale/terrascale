using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.ViewModels;

public sealed class TeamViewModel(TimeProvider timeProvider)
{
    public async ValueTask<TeamTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        string currentUserId,
        string action,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var membersTask = sdk.Projects.ListMembersAsync(projectId, cancellationToken);
        var auditTask = sdk.Projects.ListAuditLogsAsync(
            projectId,
            new PageOptions(TeamRoutes.AuditPageSize),
            action.Length > 0 ? action : null,
            cancellationToken);
        await Task.WhenAll(membersTask, auditTask);
        var (members, invites, membersError) = MembersOf(await membersTask);
        var (audit, auditError) = AuditOf(await auditTask);
        var callerRole = members.FirstOrDefault(member => string.Equals(member.UserId, currentUserId, StringComparison.Ordinal))?.Role ?? string.Empty;
        return new TeamTabModel(
            projectId,
            currentUserId,
            callerRole,
            members,
            invites,
            membersError,
            audit,
            auditError,
            action,
            ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    public static async ValueTask<TeamCommandOutcome> InviteMemberAsync(
        TerraScaleClient sdk,
        string projectId,
        InviteMemberInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Email.Length is 0 or > TeamRoutes.MaxEmailLength)
        {
            return new TeamValidationFailed("Email required", "Enter the email address of the person to invite.");
        }

        if (!TeamRoutes.OwnerAssignableRoles.Contains(input.Role, StringComparer.Ordinal))
        {
            return new TeamValidationFailed("Role required", "Choose admin, member or viewer.");
        }

        return await sdk.Projects.InviteMemberAsync(projectId, input.Email, input.Role, cancellationToken) switch
        {
            CreatedProjectInviteResponse created => new TeamInviteRevealed(
                TeamRoutes.InviteReveal(created),
                TeamRoutes.InviteFormId,
                DashboardTones.Ok,
                $"Share the invite link with {created.Invite.Email}.",
                "Invite created"),
            ApiFailure failure => new TeamApiFailed(failure),
        };
    }

    public static async ValueTask<TeamCommandOutcome> UpdateMemberRoleAsync(
        TerraScaleClient sdk,
        string projectId,
        UpdateMemberRoleInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.UserId.Length == 0 || !TeamRoutes.OwnerAssignableRoles.Contains(input.Role, StringComparer.Ordinal))
        {
            return new TeamValidationFailed("Role required", "Choose a member and a role of admin, member or viewer.");
        }

        return await sdk.Projects.UpdateMemberRoleAsync(projectId, input.UserId, input.Role, cancellationToken) switch
        {
            ProjectMemberRoleResponse updated => new TeamMutated(DashboardTones.Ok, $"The member is now {updated.Role}.", "Role updated"),
            ApiFailure failure => new TeamApiFailed(failure),
        };
    }

    public static async ValueTask<TeamCommandOutcome> RemoveMemberAsync(
        TerraScaleClient sdk,
        string projectId,
        string currentUserId,
        RemoveMemberInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.UserId.Length == 0)
        {
            return new TeamValidationFailed("Member required", "Choose the member to remove.");
        }

        return await sdk.Projects.RemoveMemberAsync(projectId, input.UserId, input.RevokeCreated, cancellationToken) switch
        {
            RemovedMemberResponse when string.Equals(input.UserId, currentUserId, StringComparison.Ordinal) =>
                new TeamRedirected(DashboardTabs.PageUrl(DashboardTabs.DefaultKey, null)),
            RemovedMemberResponse removed => new TeamMutated(DashboardTones.Ok, RemovedMessage(removed), "Member removed"),
            ApiFailure failure => new TeamApiFailed(failure),
        };
    }

    public static async ValueTask<TeamCommandOutcome> RevokeInviteAsync(
        TerraScaleClient sdk,
        string projectId,
        string inviteId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (inviteId.Length == 0)
        {
            return new TeamValidationFailed("Invite required", "Choose the invite to revoke.");
        }

        return await sdk.Projects.RevokeInviteAsync(projectId, inviteId, cancellationToken) switch
        {
            DeletedResponse => new TeamMutated(DashboardTones.Ok, "The invite link no longer works.", "Invite revoked"),
            ApiFailure failure => new TeamApiFailed(failure),
        };
    }

    public static async ValueTask<AcceptInviteFlowOutcome> AcceptInviteAsync(
        TerraScaleClient sdk,
        string token,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return await sdk.Projects.AcceptInviteAsync(token, cancellationToken) switch
        {
            AcceptedProjectInviteResponse joined => new InviteAccepted(joined.ProjectId, DashboardTabs.PageUrl(TeamRoutes.Key, joined.ProjectId)),
            ApiFailure failure => FailedAccept(DashboardErrorMapper.Map(failure)),
        };
    }

    private static (IReadOnlyList<ProjectMemberInfo> Members, IReadOnlyList<ProjectInviteInfo> Invites, DashboardError? Error) MembersOf(ListMembersOutcome outcome) => outcome switch
    {
        ProjectMembersResponse response => (response.Members, response.Invites, null),
        ApiFailure failure => ([], [], DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<AuditLogEntry> Items, DashboardError? Error) AuditOf(ListPageOutcome<AuditLogEntry> outcome) => outcome switch
    {
        ItemPage<AuditLogEntry> page => (page.Items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static string RemovedMessage(RemovedMemberResponse removed)
    {
        var revoked = removed.RevokedCredentials;
        var created = removed.CreatedCredentials;
        if (revoked.ApiKeys > 0 || revoked.Webhooks > 0 || revoked.OAuthClients > 0)
        {
            return $"The member no longer has access to this project. Revoked {DashboardFormat.Count(revoked.ApiKeys)} API key(s), disabled {DashboardFormat.Count(revoked.Webhooks)} webhook(s) and deleted {DashboardFormat.Count(revoked.OAuthClients)} OAuth client(s) they created.";
        }

        var remaining = created.ApiKeys + created.Webhooks + created.OAuthClients;
        return remaining > 0
            ? $"The member no longer has access to this project. They created {DashboardFormat.Count(created.ApiKeys)} API key(s), {DashboardFormat.Count(created.Webhooks)} webhook(s) and {DashboardFormat.Count(created.OAuthClients)} OAuth client(s) that are still active."
            : "The member no longer has access to this project.";
    }

    private static InviteAcceptFailed FailedAccept(DashboardError error) =>
        new(error, error.StatusCode is >= 400 and < 600 ? error.StatusCode : StatusCodes.Status400BadRequest);
}
