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

    public string RemoveUrl => ActionUrl("members/remove");

    public string RevokeInviteUrl => ActionUrl("invites/revoke");

    public bool IsFirstAuditPage => AuditCursor.Length == 0;

    public bool AuditLinkExpired => !IsFirstAuditPage && Audit.Count == 0 && AuditError is null or { StatusCode: StatusCodes.Status400BadRequest };

    public string AuditPageUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(TeamRoutes.Key, ProjectId), (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, cursor));

    public string AuditFragmentUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(TeamRoutes.Key, ProjectId), (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, cursor));

    public static string RemoveQuestion(ProjectMemberInfo member, bool self)
    {
        ArgumentNullException.ThrowIfNull(member);
        var who = self ? "You lose" : $"{member.Email} loses";
        var whose = self ? "you" : "they";
        return $"{who} access to this project immediately. Everything {whose} created here is revoked: API keys stop working, OAuth applications are deleted with every token they issued, webhooks are deleted, and pending invites {whose} sent stop working. Databases, documents and files stay.";
    }

    private string ActionUrl(string action) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.ActionUrl(TeamRoutes.Key, action, ProjectId), (TeamRoutes.ActionQuery, ActionFilter), (TeamRoutes.AuditCursorQuery, AuditCursor));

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
