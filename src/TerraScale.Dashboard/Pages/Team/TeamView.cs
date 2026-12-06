using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Team;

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

    public IReadOnlyList<string> AssignableRoles => IsOwner ? TeamView.OwnerAssignableRoles : TeamView.AdminAssignableRoles;

    public string InviteUrl => ConsoleActions.Url(TeamView.Key, "members/invite", ProjectId);

    public string UpdateRoleUrl => ConsoleActions.Url(TeamView.Key, "members/role", ProjectId);

    public string RemoveUrl => ConsoleActions.Url(TeamView.Key, "members/remove", ProjectId);

    public string RevokeInviteUrl => ConsoleActions.Url(TeamView.Key, "invites/revoke", ProjectId);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([TeamView.Key, ProjectId, action, .. keys]);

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

public static class TeamView
{
    public const string Key = DashboardTabs.Team;
    public const string InviteFormId = "team-invite-form";
    public const string ActionQuery = "action";
    public const int AuditPageSize = 50;
    public const int MaxEmailLength = 254;

    public static readonly string FilterAction = DashboardTabs.PageUrl(Key, null);

    public static readonly IReadOnlyList<string> OwnerAssignableRoles = [ProjectRoles.Admin, ProjectRoles.Member, ProjectRoles.Viewer];

    public static readonly IReadOnlyList<string> AdminAssignableRoles = [ProjectRoles.Member, ProjectRoles.Viewer];

    public static readonly IReadOnlyList<string> AuditActionOptions =
    [
        "member.invited",
        "member.joined",
        "member.role_updated",
        "member.removed",
        "invite.revoked",
        "api_key.created",
        "api_key.rotated",
        "api_key.revoked",
        "project.updated",
        "database.created",
        "database.deleted",
        "backup.created",
        "backup.restored",
        "backup.deleted",
        "webhook.created",
        "webhook.deleted",
        "webhook.secret_rotated",
        "webhook.updated",
        "webhook.disabled_on_member_removal",
        "oauth_client.created",
        "oauth_client.updated",
        "oauth_client.secret_rotated",
        "oauth_client.deleted",
        "bucket.deleted",
        "collection.deleted",
        "field.dropped",
        "index.dropped",
    ];

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "project_invites", "audit_logs", "projects" };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string RoleTone(string role) => role switch
    {
        ProjectRoles.Owner => DashboardTones.Accent,
        ProjectRoles.Admin => DashboardTones.Info,
        ProjectRoles.Member => DashboardTones.Ok,
        _ => DashboardTones.Muted,
    };

    public static string ActionOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var requested = view[ActionQuery];
        return AuditActionOptions.Contains(requested, StringComparer.Ordinal) ? requested : string.Empty;
    }

    public static string MetadataText(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata is { Count: > 0 } metadata
            ? string.Join(" · ", metadata.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => $"{pair.Key}={pair.Value}"))
            : string.Empty;
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, WorkspaceView view, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, view, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var action = ActionOf(view);
        var membersTask = scope.Client.Projects.ListMembersAsync(projectId, cancellationToken);
        var auditTask = scope.Client.Projects.ListAuditLogsAsync(
            projectId,
            new PageOptions(AuditPageSize),
            action.Length > 0 ? action : null,
            cancellationToken);
        await Task.WhenAll(membersTask, auditTask);
        var (members, invites, membersError) = MembersOf(await membersTask);
        var (audit, auditError) = AuditOf(await auditTask);
        var callerRole = members.FirstOrDefault(member => string.Equals(member.UserId, scope.User.Id, StringComparison.Ordinal))?.Role ?? string.Empty;
        var model = new TeamTabModel(
            projectId,
            scope.User.Id,
            callerRole,
            members,
            invites,
            membersError,
            audit,
            auditError,
            action,
            ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<TeamTab>(writer, DashboardResponses.Parameters((nameof(TeamTab.Model), model)), cancellationToken);
    }

    public static SecretReveal InviteReveal(CreatedProjectInviteResponse created)
    {
        ArgumentNullException.ThrowIfNull(created);
        return new SecretReveal(
            $"Invite for {created.Invite.Email} created",
            "Send this link to the invitee. They must sign in with the invited email address to join. The link expires in 7 days.",
            "Invite link",
            created.AcceptUrl,
            [
                new SecretDetail("Email", created.Invite.Email),
                new SecretDetail("Role", created.Invite.Role),
                new SecretDetail("Invite token", created.Token),
                new SecretDetail("Expires", DashboardFormat.Date(created.Invite.ExpiresAt)),
            ]);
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
}
