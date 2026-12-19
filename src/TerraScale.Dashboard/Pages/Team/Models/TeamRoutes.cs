using TerraScale.Dashboard.Pages.Audit.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record RoleCapabilityRow(
    string Capability,
    string Detail,
    string Owner,
    string Admin,
    string Member,
    string Viewer);

public static class TeamRoutes
{
    public const string Key = DashboardTabs.Team;
    public const string InviteFormId = "team-invite-form";
    public const string ActionQuery = AuditRoutes.ActionQuery;
    public const string AuditCursorQuery = AuditRoutes.AuditCursorQuery;
    public const int AuditPageSize = AuditRoutes.AuditPageSize;
    public const int MaxEmailLength = 254;
    public const string AcceptInviteRoute = "/invites/accept";
    public const string RemoveAction = "members/remove";
    public const string PreviewRemoveAction = "members/remove-preview";
    public const string TokenField = "token";
    public const int MaxTokenLength = 128;

    public const string AccessFull = "full";
    public const string AccessRead = "read";
    public const string AccessNone = "none";

    public static readonly string FilterAction = DashboardTabs.PageUrl(Key, null);

    public static readonly string FilterFragmentRoute = DashboardTabs.FragmentUrl(Key, null);

    public static readonly IReadOnlyList<string> AllRoles =
    [
        ProjectRoles.Owner,
        ProjectRoles.Admin,
        ProjectRoles.Member,
        ProjectRoles.Viewer,
    ];

    public static readonly IReadOnlyList<(string Role, string Description)> RoleDescriptions =
    [
        (ProjectRoles.Owner, "Everything an admin can do, plus renaming or deleting the project and managing admins."),
        (ProjectRoles.Admin, "Manages members and invites, API keys, OAuth applications, webhooks and backups, deletes databases and reads the audit log."),
        (ProjectRoles.Member, "Creates databases; creates and drops collections, indexes and buckets; reads and writes documents and files. No keys, webhooks, backups or audit log."),
        (ProjectRoles.Viewer, "Reads databases, documents, files, analytics and the member list, and can leave the project. Cannot change anything else."),
    ];

    public static readonly IReadOnlyList<RoleCapabilityRow> RoleMatrix =
    [
        new("Databases & Documents", "Create databases, schemas, indexes and read or write documents", AccessFull, AccessFull, AccessFull, AccessRead),
        new("Files & Buckets", "Create buckets and upload, download or delete stored files", AccessFull, AccessFull, AccessFull, AccessRead),
        new("API Keys & OAuth", "Create, rotate and revoke scoped API keys and OAuth applications", AccessFull, AccessFull, AccessNone, AccessNone),
        new("Webhooks & Backups", "Configure event webhooks, create snapshots and restore backups", AccessFull, AccessFull, AccessNone, AccessNone),
        new("Team & Invites", "Invite teammates, assign roles and revoke pending invitations", AccessFull, AccessFull, AccessRead, AccessRead),
        new("Audit Log", "Inspect chronological project security events and export logs", AccessRead, AccessRead, AccessNone, AccessNone),
        new("Project Settings", "Rename or delete the project, promote admins and manage billing", AccessFull, AccessRead, AccessNone, AccessNone),
    ];

    public static readonly IReadOnlyList<string> OwnerAssignableRoles = [ProjectRoles.Admin, ProjectRoles.Member, ProjectRoles.Viewer];

    public static readonly IReadOnlyList<string> AdminAssignableRoles = [ProjectRoles.Member, ProjectRoles.Viewer];

    public static IReadOnlyList<(string Group, IReadOnlyList<string> Actions)> AuditActionGroups => AuditRoutes.AuditActionGroups;

    public static IReadOnlyList<string> AuditActionOptions => AuditRoutes.AuditActionOptions;

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "project_invites", "projects" };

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

    private static readonly Dictionary<string, string> RoleScopes = new(StringComparer.Ordinal)
    {
        [ProjectRoles.Owner] = "Full project",
        [ProjectRoles.Admin] = "Keys & members",
        [ProjectRoles.Member] = "Databases & files",
        [ProjectRoles.Viewer] = "Read-only",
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

    public static string RoleScopeSummary(string role) => RoleScopes.TryGetValue(role, out var summary) ? summary : "Custom";

    public static string AccessFor(RoleCapabilityRow row, string role)
    {
        ArgumentNullException.ThrowIfNull(row);
        return role switch
        {
            ProjectRoles.Owner => row.Owner,
            ProjectRoles.Admin => row.Admin,
            ProjectRoles.Member => row.Member,
            ProjectRoles.Viewer => row.Viewer,
            _ => AccessNone,
        };
    }

    public static string ActionOf(WorkspaceView view) => AuditRoutes.ActionOf(view);

    public static string CursorOf(WorkspaceView view) => AuditRoutes.CursorOf(view);

    public static string RemoveActionUrl(string projectId) =>
        DashboardTabs.ActionUrl(Key, RemoveAction, projectId);

    public static string CredentialKindLabel(string kind) => CredentialKinds.TryGetValue(kind, out var label) ? label : kind;

    public static string AcceptInviteReturnPath(string token) => $"{AcceptInviteRoute}?{TokenField}={Uri.EscapeDataString(token)}";

    public static string TokenOf(string raw) => raw.Length is > 0 and <= MaxTokenLength ? raw : string.Empty;

    public static DashboardError MissingTokenError() =>
        new("Invite link incomplete", "This invite link is missing its token. Open the full link from your invite.", StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError);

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
                new SecretDetail("Expires", DashboardFormat.Date(created.Invite.ExpiresAt)),
            ]);
    }
}
