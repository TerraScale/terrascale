using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.ViewModels;

public sealed class TeamViewModel(TimeProvider timeProvider)
{
    public async ValueTask<TeamTabModel> LoadAsync(
        DashboardTabScope scope,
        string projectId,
        string action,
        string auditCursor,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var sdk = scope.Client;
        var currentUserId = scope.User.Id;
        ArgumentNullException.ThrowIfNull(auditCursor);
        var initialProject = trigger is null && scope.InitialProject is { } active && active.Id == projectId ? active : null;
        var projectTask = initialProject is null ? sdk.Projects.GetProjectAsync(projectId, cancellationToken) : null;
        var membersTask = sdk.Projects.ListMembersAsync(projectId, cancellationToken);
        var auditTask = sdk.Projects.ListAuditLogsAsync(
            projectId,
            new PageOptions(TeamRoutes.AuditPageSize, auditCursor.Length > 0 ? auditCursor : null),
            action.Length > 0 ? action : null,
            cancellationToken);
        await Task.WhenAll(new Task?[] { membersTask, auditTask, projectTask }.OfType<Task>());
        var (projectName, personal) = initialProject is not null
            ? (initialProject.Name, initialProject.IsPersonal)
            : await projectTask! switch
            {
                ProjectInfo project => (project.Name, project.IsPersonal),
                ApiFailure => (string.Empty, false),
                null => (string.Empty, false),
            };
        var (members, invites, membersError) = MembersOf(await membersTask);
        var (audit, nextCursor, auditError) = AuditOf(await auditTask);
        var callerRole = members.FirstOrDefault(member => string.Equals(member.UserId, currentUserId, StringComparison.Ordinal))?.Role ?? string.Empty;
        return new TeamTabModel(
            projectId,
            projectName,
            currentUserId,
            callerRole,
            personal,
            members,
            invites,
            membersError,
            audit,
            auditError,
            action,
            auditCursor,
            nextCursor,
            ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    public static async ValueTask<ConsoleCommandOutcome> InviteMemberAsync(
        TerraScaleClient sdk,
        string projectId,
        InviteMemberInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Email.Length is 0 or > TeamRoutes.MaxEmailLength)
        {
            return new ConsoleInvalid("Email required", "Enter the email address of the person to invite.");
        }

        var assignable = AssignableRoles(await CallerRoleAsync(sdk, projectId, cancellationToken));
        if (!assignable.Contains(input.Role, StringComparer.Ordinal))
        {
            return new ConsoleInvalid("Role required", assignable.Contains(ProjectRoles.Admin, StringComparer.Ordinal) ? "Choose admin, member or viewer." : "Choose member or viewer.");
        }

        return await sdk.Projects.InviteMemberAsync(projectId, input.Email, input.Role, cancellationToken) switch
        {
            CreatedProjectInviteResponse created => new ConsoleRevealed(
                TeamRoutes.InviteReveal(created),
                TeamRoutes.InviteFormId,
                created.EmailQueued ? DashboardTones.Ok : DashboardTones.Warn,
                created.EmailQueued
                    ? $"Invitation email queued for {created.Invite.Email}."
                    : $"No email was queued. Share the invite link with {created.Invite.Email}.",
                "Invite created"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> UpdateMemberRoleAsync(
        TerraScaleClient sdk,
        string projectId,
        UpdateMemberRoleInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var assignable = AssignableRoles(await CallerRoleAsync(sdk, projectId, cancellationToken));
        if (input.UserId.Length == 0 || !assignable.Contains(input.Role, StringComparer.Ordinal))
        {
            return new ConsoleInvalid("Role required", assignable.Contains(ProjectRoles.Admin, StringComparer.Ordinal) ? "Choose a member and a role of admin, member or viewer." : "Choose a member and a role of member or viewer.");
        }

        return await sdk.Projects.UpdateMemberRoleAsync(projectId, input.UserId, input.Role, cancellationToken) switch
        {
            ProjectMemberRoleResponse updated => new ConsoleApplied(null, DashboardTones.Ok, $"The member is now {updated.Role}.", "Role updated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> RemoveMemberAsync(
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
            return new ConsoleInvalid("Member required", "Choose the member to remove.");
        }

        return await sdk.Projects.RemoveMemberAsync(projectId, input.UserId, cancellationToken: cancellationToken) switch
        {
            RemovedMemberResponse when string.Equals(input.UserId, currentUserId, StringComparison.Ordinal) =>
                new ConsoleRedirected(DashboardTabs.PageUrl(DashboardTabs.ProjectsKey, null)),
            RemovedMemberResponse removed => new ConsoleApplied(null, DashboardTones.Ok, RemovedMessage(removed), "Member removed"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<RemovePreviewOutcome> PreviewRemovalAsync(
        TerraScaleClient sdk,
        string projectId,
        string currentUserId,
        RemoveMemberPreviewInput input,
        string removeUrl,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.UserId.Length == 0)
        {
            return new ConsoleInvalid("Member required", "Choose the member to remove.");
        }

        return await sdk.Projects.PreviewRemoveMemberAsync(projectId, input.UserId, cancellationToken) switch
        {
            RemovedMemberResponse preview => new RemoveMemberPreview(
                projectId,
                input.UserId,
                input.Email,
                string.Equals(input.UserId, currentUserId, StringComparison.Ordinal),
                preview.Revoked,
                preview.Kept,
                removeUrl),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> RevokeInviteAsync(
        TerraScaleClient sdk,
        string projectId,
        string inviteId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (inviteId.Length == 0)
        {
            return new ConsoleInvalid("Invite required", "Choose the invite to revoke.");
        }

        return await sdk.Projects.RevokeInviteAsync(projectId, inviteId, cancellationToken) switch
        {
            DeletedResponse => new ConsoleApplied(null, DashboardTones.Ok, "The invite link no longer works.", "Invite revoked"),
            ApiFailure failure => new ConsoleApiFailed(failure),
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

    private static async ValueTask<string> CallerRoleAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => project.Role is { Length: > 0 } role ? role : string.Empty,
            ApiFailure => string.Empty,
            null => string.Empty,
        };

    private static IReadOnlyList<string> AssignableRoles(string callerRole) =>
        string.Equals(callerRole, ProjectRoles.Owner, StringComparison.Ordinal) ? TeamRoutes.OwnerAssignableRoles : TeamRoutes.AdminAssignableRoles;

    private static (IReadOnlyList<ProjectMemberInfo> Members, IReadOnlyList<ProjectInviteInfo> Invites, DashboardError? Error) MembersOf(ListMembersOutcome outcome) => outcome switch
    {
        ProjectMembersResponse response => (response.Members, response.Invites, null),
        ApiFailure failure => ([], [], DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<AuditLogEntry> Items, string? NextCursor, DashboardError? Error) AuditOf(ListPageOutcome<AuditLogEntry> outcome) => outcome switch
    {
        ItemPage<AuditLogEntry> page => (page.Items, page.NextCursor, null),
        ApiFailure failure => ([], null, DashboardErrorMapper.Map(failure)),
    };

    private static string RemovedMessage(RemovedMemberResponse removed)
    {
        var revoked = removed.RevokedCredentials;
        return $"The member no longer has access to this project. Revoked {DashboardFormat.Count(revoked.ApiKeys)} API key(s) and deleted {DashboardFormat.Count(revoked.OAuthClients)} OAuth application(s) and {DashboardFormat.Count(revoked.Webhooks)} webhook(s) they created; pending invites they sent no longer work.";
    }

    private static InviteAcceptFailed FailedAccept(DashboardError error) =>
        new(error, error.StatusCode is >= 400 and < 600 ? error.StatusCode : StatusCodes.Status400BadRequest);
}
