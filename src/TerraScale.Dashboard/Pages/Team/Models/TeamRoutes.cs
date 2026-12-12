using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public static class TeamRoutes
{
    public const string Key = DashboardTabs.Team;
    public const string InviteFormId = "team-invite-form";
    public const string ActionQuery = "action";
    public const string AuditCursorQuery = "auditCursor";
    public const int AuditPageSize = 50;
    public const int MaxEmailLength = 254;
    public const string AcceptInviteRoute = "/invites/accept";
    public const string RemoveAction = "members/remove";
    public const string PreviewRemoveAction = "members/remove-preview";
    public const string TokenField = "token";
    public const int MaxTokenLength = 128;

    public static readonly string FilterAction = DashboardTabs.PageUrl(Key, null);

    public static readonly string FilterFragmentRoute = DashboardTabs.FragmentUrl(Key, null);

    public static readonly IReadOnlyList<(string Role, string Description)> RoleDescriptions =
    [
        (ProjectRoles.Owner, "Everything an admin can do, plus renaming or deleting the project and managing admins."),
        (ProjectRoles.Admin, "Manages members and invites, API keys, OAuth applications, webhooks and backups, deletes databases and reads the audit log."),
        (ProjectRoles.Member, "Creates databases; creates and drops collections, indexes and buckets; reads and writes documents and files. No keys, webhooks, backups or audit log."),
        (ProjectRoles.Viewer, "Reads databases, documents, files, analytics and the member list, and can leave the project. Cannot change anything else."),
    ];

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
        "feature.set",
        "feature.deleted",
        "database.created",
        "database.deleted",
        "database.evicted",
        "database.hydrated",
        "backup.created",
        "backup.downloaded",
        "backup.restored",
        "backup.deleted",
        "webhook.created",
        "webhook.deleted",
        "webhook.secret_rotated",
        "webhook.updated",
        "webhook.disabled_on_member_removal",
        "webhook.disabled_on_verification",
        "oauth_client.created",
        "oauth_client.updated",
        "oauth_client.secret_rotated",
        "oauth_client.deleted",
        "bucket.created",
        "bucket.deleted",
        "collection.created",
        "collection.deleted",
        "field.added",
        "field.dropped",
        "relation.added",
        "relation.dropped",
        "index.created",
        "index.dropped",
        "app.deployed",
        "app.invoked",
        "app.rolled_back",
        "app.deleted",
    ];

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "project_invites", "audit_logs", "projects" };

    private static readonly Dictionary<string, string> CredentialKinds = new(StringComparer.Ordinal)
    {
        ["api_key"] = "API key",
        ["webhook"] = "Webhook",
        ["oauth_client"] = "OAuth application",
        ["invite"] = "Pending invite",
    };

    private static readonly Dictionary<string, string> RoleTones = new(StringComparer.Ordinal)
    {
        [ProjectRoles.Owner] = DashboardTones.Accent,
        [ProjectRoles.Admin] = DashboardTones.Info,
        [ProjectRoles.Member] = DashboardTones.Ok,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string RoleDescription(string role)
    {
        foreach (var (name, description) in RoleDescriptions)
        {
            if (string.Equals(name, role, StringComparison.Ordinal))
            {
                return description;
            }
        }

        return string.Empty;
    }

    public static string RoleTone(string role) => RoleTones.TryGetValue(role, out var tone) ? tone : DashboardTones.Muted;

    public static string ActionOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var requested = view[ActionQuery];
        return AuditActionOptions.Contains(requested, StringComparer.Ordinal) ? requested : string.Empty;
    }

    public static string CursorOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[AuditCursorQuery];
    }

    public static string MetadataText(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata is { Count: > 0 } metadata
            ? string.Join(" · ", metadata.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => $"{pair.Key}={pair.Value}"))
            : string.Empty;
    }

    public static string RemoveActionUrl(string projectId, WorkspaceView view) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.ActionUrl(Key, RemoveAction, projectId),
            (ActionQuery, ActionOf(view)),
            (AuditCursorQuery, CursorOf(view)));

    public static string CredentialKindLabel(string kind) => CredentialKinds.TryGetValue(kind, out var label) ? label : kind;

    public static string AcceptInviteReturnPath(string token) => $"{AcceptInviteRoute}?{TokenField}={Uri.EscapeDataString(token)}";

    public static string TokenOf(string raw) => raw.Length is > 0 and <= MaxTokenLength ? raw : string.Empty;

    public static DashboardError MissingTokenError() =>
        new("Invite link incomplete", "This invite link is missing its token. Open the full link from your invite.", StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError, null);

    public static SecretReveal InviteReveal(CreatedProjectInviteResponse created)
    {
        ArgumentNullException.ThrowIfNull(created);
        return new SecretReveal(
            $"Invite for {created.Invite.Email} created",
            created.EmailQueued
                ? "The invitation email is queued. You can also copy this link as a backup. The invitee must sign in with the invited email address."
                : "No email was queued. Copy this link now and send it to the invitee. They must sign in with the invited email address.",
            "Invite link",
            created.AcceptUrl,
            [
                new SecretDetail("Email", created.Invite.Email),
                new SecretDetail("Role", created.Invite.Role),
                new SecretDetail("Invite token", created.Token),
                new SecretDetail("Expires", DashboardFormat.Date(created.Invite.ExpiresAt)),
            ]);
    }
}
