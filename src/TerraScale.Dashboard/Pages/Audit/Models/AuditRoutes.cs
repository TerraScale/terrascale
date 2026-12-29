using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Audit.Models;

public static class AuditRoutes
{
    public const string Key = DashboardTabs.Audit;
    public const string ActionQuery = "action";
    public const string CategoryQuery = "category";
    public const string AuditCursorQuery = "auditCursor";
    public const int AuditPageSize = 50;

    public const string CategoryAll = "all";
    public const string CategoryDestructive = "destructive";
    public const string CategoryAccess = "access";
    public const string CategoryKeys = "keys";
    public const string CategoryData = "data";

    public static readonly string FilterAction = DashboardTabs.PageUrl(Key, null);

    public static readonly string FilterFragmentRoute = DashboardTabs.FragmentUrl(Key, null);

    public static readonly IReadOnlyList<(string Key, string Label)> Categories =
    [
        (CategoryAll, "All"),
        (CategoryDestructive, "Destructive"),
        (CategoryAccess, "Access"),
        (CategoryKeys, "Keys"),
        (CategoryData, "Data"),
    ];

    public static readonly IReadOnlyList<(string Group, IReadOnlyList<string> Actions)> AuditActionGroups =
    [
        ("Members & invites", ["member.invited", "member.joined", "member.role_updated", "member.removed", "invite.revoked"]),
        ("Keys & auth", ["api_key.created", "api_key.rotated", "api_key.revoked", "oauth_client.created", "oauth_client.updated", "oauth_client.secret_rotated", "oauth_client.deleted", "auth_page.updated", "auth_page.reset"]),
        ("Project & features", ["project.updated", "feature.set", "feature.deleted"]),
        ("Databases & schema", ["database.created", "database.deleted", "database.evicted", "database.hydrated", "collection.created", "collection.deleted", "field.added", "field.dropped", "relation.added", "relation.dropped", "index.created", "index.dropped", "schema.published", "schema.rollout"]),
        ("Tenancy", ["tenancy.updated", "tenant.created", "tenant.renamed", "tenant.deleted", "tenant_database.reserved"]),
        ("Storage & backups", ["bucket.created", "bucket.deleted", "backup.created", "backup.downloaded", "backup.restored", "backup.deleted"]),
        ("Webhooks", ["webhook.created", "webhook.deleted", "webhook.secret_rotated", "webhook.updated", "webhook.disabled_on_verification"]),
        ("Apps", ["app.deployed", "app.invoked", "app.rolled_back", "app.deleted"]),
        ("App domains", ["app_domain.created", "app_domain.verified", "app_domain.deleted"]),
        ("App sign-in", ["app_auth_client.created", "app_auth_client.updated", "app_auth_client.rotated", "app_auth_client.deleted", "app_auth_key.rotated", "app_user.disabled", "app_user.enabled", "app_user.signed_out"]),
        ("Containers", ["container.deploy_requested", "container.rollback_requested"]),
    ];

    public static readonly IReadOnlyList<string> AuditActionOptions =
        [.. AuditActionGroups.SelectMany(static group => group.Actions)];

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal)
    {
        "audit_logs",
        "project_members",
        "project_invites",
        "api_keys",
        "projects",
    };

    private static readonly HashSet<string> ValidCategories = new(StringComparer.Ordinal)
    {
        CategoryAll,
        CategoryDestructive,
        CategoryAccess,
        CategoryKeys,
        CategoryData,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string ActionOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var requested = view[ActionQuery];
        return AuditActionOptions.Contains(requested, StringComparer.Ordinal) ? requested : string.Empty;
    }

    public static string CategoryOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var requested = view[CategoryQuery];
        return ValidCategories.Contains(requested) ? requested : CategoryAll;
    }

    public static string CursorOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[AuditCursorQuery];
    }

    public static bool IsDestructive(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || action.Contains("revoke", StringComparison.OrdinalIgnoreCase)
            || action.Contains("remove", StringComparison.OrdinalIgnoreCase)
            || action.Contains("drop", StringComparison.OrdinalIgnoreCase)
            || action.Contains("disabled", StringComparison.OrdinalIgnoreCase)
            || action.Contains("evicted", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsKeys(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.StartsWith("api_key.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("oauth_client.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("app_auth_client.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("app_auth_key.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("app_user.", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAccess(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.StartsWith("member.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("invite.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("auth_page.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("auth.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("session.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("mfa.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("passkey.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("project.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("feature.", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsData(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.StartsWith("database.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("schema.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("tenancy.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("tenant.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("tenant_database.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("collection.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("field.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("relation.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("index.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("bucket.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("backup.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("file.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("webhook.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("app.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("app_domain.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("container.", StringComparison.OrdinalIgnoreCase);
    }

    public static string CategoriesFor(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var tags = new List<string>(3);
        if (IsDestructive(action))
        {
            tags.Add(CategoryDestructive);
        }

        if (IsKeys(action))
        {
            tags.Add(CategoryKeys);
        }

        if (IsAccess(action))
        {
            tags.Add(CategoryAccess);
        }

        if (IsData(action) || tags.Count == 0)
        {
            tags.Add(CategoryData);
        }

        return string.Join(' ', tags);
    }

    public static (string Icon, string NodeTone, string BadgeTone) VisualFor(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsDestructive(action))
        {
            return ("Trash2", "danger", DashboardTones.Danger);
        }

        if (IsKeys(action))
        {
            return ("KeyRound", "cobalt", DashboardTones.Accent);
        }

        if (string.Equals(action, "member.invited", StringComparison.OrdinalIgnoreCase))
        {
            return ("UserPlus", "info", DashboardTones.Info);
        }

        if (string.Equals(action, "member.joined", StringComparison.OrdinalIgnoreCase))
        {
            return ("CheckCircle2", "emerald", DashboardTones.Ok);
        }

        if (IsAccess(action))
        {
            return ("Shield", "info", DashboardTones.Info);
        }

        if (action.StartsWith("bucket.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("backup.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("file.", StringComparison.OrdinalIgnoreCase))
        {
            return ("FolderOpen", "teal", DashboardTones.Info);
        }

        if (action.StartsWith("database.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("schema.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("tenancy.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("tenant.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("tenant_database.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("collection.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("field.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("relation.", StringComparison.OrdinalIgnoreCase)
            || action.StartsWith("index.", StringComparison.OrdinalIgnoreCase))
        {
            return ("Database", "teal", DashboardTones.Info);
        }

        if (action.Contains("create", StringComparison.OrdinalIgnoreCase)
            || action.Contains("accept", StringComparison.OrdinalIgnoreCase)
            || action.Contains("verified", StringComparison.OrdinalIgnoreCase)
            || action.Contains("deployed", StringComparison.OrdinalIgnoreCase)
            || action.Contains("added", StringComparison.OrdinalIgnoreCase)
            || action.Contains("set", StringComparison.OrdinalIgnoreCase))
        {
            return ("CheckCircle2", "emerald", DashboardTones.Ok);
        }

        return ("Activity", "info", DashboardTones.Info);
    }

    public static string VerbFor(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action switch
        {
            "member.invited" => "invited",
            "member.joined" => "joined as",
            "member.role_updated" => "updated role for",
            "member.removed" => "removed",
            "invite.revoked" => "revoked",
            "api_key.created" => "created",
            "api_key.rotated" => "rotated",
            "api_key.revoked" => "revoked",
            "oauth_client.created" => "registered",
            "oauth_client.updated" => "updated",
            "oauth_client.secret_rotated" => "rotated secret for",
            "oauth_client.deleted" => "deleted",
            "auth_page.updated" => "updated",
            "auth_page.reset" => "reset",
            "schema.published" => "published",
            "schema.rollout" => "rolled out",
            "tenancy.updated" => "updated",
            "tenant.created" => "created",
            "tenant.renamed" => "renamed",
            "tenant.deleted" => "deleted",
            "tenant_database.reserved" => "reserved",
            "project.updated" => "updated",
            "feature.set" => "enabled",
            "feature.deleted" => "removed",
            "database.created" => "created",
            "database.deleted" => "deleted",
            "database.evicted" => "evicted",
            "database.hydrated" => "hydrated",
            "collection.created" => "created",
            "collection.deleted" => "dropped",
            "field.added" => "added",
            "field.dropped" => "dropped",
            "relation.added" => "added",
            "relation.dropped" => "dropped",
            "index.created" => "created",
            "index.dropped" => "dropped",
            "bucket.created" => "created",
            "bucket.deleted" => "deleted",
            "backup.created" => "created",
            "backup.downloaded" => "downloaded",
            "backup.restored" => "restored",
            "backup.deleted" => "deleted",
            "webhook.created" => "created",
            "webhook.updated" => "updated",
            "webhook.deleted" => "deleted",
            "webhook.secret_rotated" => "rotated secret for",
            "webhook.disabled_on_verification" => "disabled",
            "app.deployed" => "deployed",
            "app.invoked" => "invoked",
            "app.rolled_back" => "rolled back",
            "app.deleted" => "deleted",
            "app_domain.created" => "added",
            "app_domain.verified" => "verified",
            "app_domain.deleted" => "removed",
            "app_auth_client.created" => "registered",
            "app_auth_client.updated" => "updated",
            "app_auth_client.rotated" => "rotated secret for",
            "app_auth_client.deleted" => "deleted",
            "app_auth_key.rotated" => "rotated",
            "app_user.disabled" => "disabled",
            "app_user.enabled" => "enabled",
            "app_user.signed_out" => "signed out",
            "container.deploy_requested" => "requested deploy for",
            "container.rollback_requested" => "requested rollback for",
            _ => FallbackVerb(action),
        };
    }

    public static string TargetTypeLabel(string targetType)
    {
        ArgumentNullException.ThrowIfNull(targetType);
        return targetType switch
        {
            "api_key" => "API key",
            "oauth_client" => "OAuth app",
            "app_auth_client" => "app sign-in client",
            "app_auth_key" => "app sign-in signing key",
            "app_user" => "app user",
            "project_member" or "member" => "member",
            "project_invite" or "invite" => "invite",
            "database" => "database",
            "collection" => "collection",
            "field" => "field",
            "relation" => "relation",
            "index" => "index",
            "bucket" => "bucket",
            "backup" => "backup",
            "webhook" => "webhook",
            "feature" => "feature flag",
            "app" => "app",
            "app_domain" => "app domain",
            "container" => "container",
            "project" => "project",
            "" => "resource",
            _ => targetType.Replace('_', ' '),
        };
    }

    private static string FallbackVerb(string action)
    {
        var dot = action.IndexOf('.', StringComparison.Ordinal);
        return dot >= 0 && dot + 1 < action.Length
            ? action[(dot + 1)..].Replace('_', ' ')
            : action.Replace('_', ' ');
    }
}
