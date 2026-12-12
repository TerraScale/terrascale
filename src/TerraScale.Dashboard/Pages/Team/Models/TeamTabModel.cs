using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record TeamTabModel(
    string ProjectId,
    string CurrentUserId,
    string CallerRole,
    bool IsPersonal,
    IReadOnlyList<ProjectMemberInfo> Members,
    IReadOnlyList<ProjectInviteInfo> Invites,
    DashboardError? MembersError,
    IReadOnlyList<AuditLogEntry> Audit,
    DashboardError? AuditError,
    string ActionFilter,
    string AuditCursor,
    string? AuditNextCursor,
    string LiveLabel)
{
    public bool IsOwner => string.Equals(CallerRole, ProjectRoles.Owner, StringComparison.Ordinal);

    public bool CanManage => IsOwner || string.Equals(CallerRole, ProjectRoles.Admin, StringComparison.Ordinal);

    public int AdminCount => Members.Count(static member => member.Role == ProjectRoles.Admin);

    public IReadOnlyList<string> AssignableRoles => IsOwner ? TeamRoutes.OwnerAssignableRoles : TeamRoutes.AdminAssignableRoles;

    public string InviteUrl => ActionUrl("members/invite");

    public string UpdateRoleUrl => ActionUrl("members/role");

    public string PreviewRemoveUrl => ActionUrl(TeamRoutes.PreviewRemoveAction);

    public string RevokeInviteUrl => ActionUrl("invites/revoke");

    public bool IsFirstAuditPage => AuditCursor.Length == 0;

    public bool AuditLinkExpired => !IsFirstAuditPage && Audit.Count == 0 && AuditError is null or { StatusCode: StatusCodes.Status400BadRequest };

    public string ClearAuditPageUrl => DashboardUrls.Append(DashboardTabs.PageUrl(TeamRoutes.Key, ProjectId), "section", "audit");

    public string ClearAuditFragmentUrl => DashboardUrls.Append(DashboardTabs.FragmentUrl(TeamRoutes.Key, ProjectId), "section", "audit");

    public string AuditPageUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(TeamRoutes.Key, ProjectId), (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, cursor)) + "#team-audit";

    public string AuditFragmentUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(ClearAuditFragmentUrl, (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, cursor));

    private string ActionUrl(string action) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.ActionUrl(TeamRoutes.Key, action, ProjectId), ("section", action is "members/invite" or "invites/revoke" ? "invites" : null));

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
