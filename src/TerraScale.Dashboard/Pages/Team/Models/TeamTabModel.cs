using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record TeamTabModel(
    string ProjectId,
    string ProjectName,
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

    public static string ProjectsUrl => DashboardTabs.PageUrl(DashboardTabs.ProjectsKey, null);

    public string BillingUrl => DashboardTabs.PageUrl("billing", ProjectId);

    public string InviteUrl => ActionUrl("members/invite");

    public string UpdateRoleUrl => ActionUrl("members/role");

    public string PreviewRemoveUrl => ActionUrl(TeamRoutes.PreviewRemoveAction);

    public string RevokeInviteUrl => ActionUrl("invites/revoke");

    public bool IsFirstAuditPage => AuditCursor.Length == 0;

    public bool AuditLinkExpired => !IsFirstAuditPage && Audit.Count == 0 && AuditError is null or { StatusCode: StatusCodes.Status400BadRequest };

    public string ClearAuditPageUrl => DashboardTabs.PageUrl(TeamRoutes.Key, ProjectId) + "#team-audit";

    public string ClearAuditFragmentUrl => DashboardTabs.FragmentUrl(TeamRoutes.Key, ProjectId);

    public string AuditPageUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(TeamRoutes.Key, ProjectId), (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, cursor)) + "#team-audit";

    public string AuditFragmentUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(ClearAuditFragmentUrl, (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, cursor));

    private string ActionUrl(string action) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.ActionUrl(TeamRoutes.Key, action, ProjectId), (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, AuditCursor));

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([TeamRoutes.Key, ProjectId, action, .. keys]);

    public bool IsSelf(ProjectMemberInfo member) =>
        string.Equals(member?.UserId, CurrentUserId, StringComparison.Ordinal);

    public string ResolveMemberLabel(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return "—";
        }

        foreach (var member in Members)
        {
            if (string.Equals(member.UserId, userId, StringComparison.Ordinal))
            {
                return string.IsNullOrWhiteSpace(member.Name) ? member.Email : member.Name;
            }
        }

        return userId;
    }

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

public sealed record AcceptInviteModel(DashboardUser? User, string Token, ProjectInvitePreview? Preview, DashboardError? Error);
