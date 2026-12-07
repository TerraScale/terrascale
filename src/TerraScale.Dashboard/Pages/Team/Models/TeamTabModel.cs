using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record TeamTabModel(
    string ProjectId,
    string CurrentUserId,
    string CallerRole,
    IReadOnlyList<ProjectMemberInfo> Members,
    IReadOnlyList<ProjectInviteInfo> Invites,
    DashboardError? MembersError,
    IReadOnlyList<AuditLogEntry> Audit,
    DashboardError? AuditError,
    string ActionFilter,
    string LiveLabel)
{
    public bool IsOwner => string.Equals(CallerRole, ProjectRoles.Owner, StringComparison.Ordinal);

    public bool CanManage => IsOwner || string.Equals(CallerRole, ProjectRoles.Admin, StringComparison.Ordinal);

    public int AdminCount => Members.Count(static member => member.Role == ProjectRoles.Admin);

    public IReadOnlyList<string> AssignableRoles => IsOwner ? TeamRoutes.OwnerAssignableRoles : TeamRoutes.AdminAssignableRoles;

    public string InviteUrl => ConsoleActions.Url(TeamRoutes.Key, "members/invite", ProjectId);

    public string UpdateRoleUrl => ConsoleActions.Url(TeamRoutes.Key, "members/role", ProjectId);

    public string RemoveUrl => ConsoleActions.Url(TeamRoutes.Key, "members/remove", ProjectId);

    public string RevokeInviteUrl => ConsoleActions.Url(TeamRoutes.Key, "invites/revoke", ProjectId);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([TeamRoutes.Key, ProjectId, action, .. keys]);

    public bool IsSelf(ProjectMemberInfo member) =>
        string.Equals(member?.UserId, CurrentUserId, StringComparison.Ordinal);

    public bool CanEdit(ProjectMemberInfo member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (string.Equals(member.Role, ProjectRoles.Owner, StringComparison.Ordinal) || IsSelf(member))
        {
            return false;
        }

        return IsOwner || (CanManage && !string.Equals(member.Role, ProjectRoles.Admin, StringComparison.Ordinal));
    }

    public bool CanRemove(ProjectMemberInfo member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return !string.Equals(member.Role, ProjectRoles.Owner, StringComparison.Ordinal) && (IsSelf(member) || CanEdit(member));
    }

    public bool CanRevoke(ProjectInviteInfo invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        return IsOwner || (CanManage && !string.Equals(invite.Role, ProjectRoles.Admin, StringComparison.Ordinal));
    }
}

public sealed record AcceptInviteModel(DashboardUser? User, string Token, DashboardError? Error);
