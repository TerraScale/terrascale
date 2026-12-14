using System.Collections.Frozen;
using TerraScale.Hosting;

namespace TerraScale.Server.Infrastructure;

public readonly record struct PlatformWorkspaceReady;

public readonly union PlatformWorkspaceOutcome(PlatformWorkspaceReady, SystemConflict, SystemStorageError);

public static class PlatformIdentity
{
    public const string ProjectId = "00000000000000000000000001";
    public const string ProjectName = "terrascale";
    public const string SystemDatabaseId = "00000000000000000000000002";
    public const string SystemDatabaseName = "system";

    private static readonly FrozenSet<string> CoreSystemCollections = FrozenSet.Create(
        StringComparer.Ordinal,
        "users",
        "sessions",
        "projects",
        "api_keys",
        "api_key_ledger",
        "auth_ledger",
        "auth_failures",
        Features.Auth.FeatureGateStore.Collection,
        Features.Auth.AuthPageStore.Collection,
        HostingSchema.Apps,
        HostingSchema.Releases,
        HostingSchema.State,
        HostingSchema.Users,
        HostingSchema.Payments,
        "databases",
        "buckets",
        "objects",
        "project_members",
        "project_invites",
        SystemStore.ProjectFilePurgesCol,
        "audit_logs",
        "signing_keys",
        "oauth_clients",
        "oauth_codes",
        "oauth_refresh_tokens",
        "social_accounts",
        "social_states",
        "oauth_consumed_consents",
        "email_verification_tokens",
        "password_reset_tokens",
        "login_codes",
        "magic_link_tokens",
        "email_change_tokens",
        "passkeys",
        "passkey_challenges",
        "user_mfa",
        "mfa_challenges",
        "plans",
        "subscriptions",
        "billing_events",
        "invoice_reviews",
        "stripe_usage",
        "usage",
        "usage_requests",
        "request_budgets",
        "request_alerts",
        "analytics_rollups",
        "analytics_nodes",
        "backups",
        "db_restore_epochs",
        "pending_s3_purges",
        "db_storage_residency",
        "db_storage_state",
        "webhooks",
        "webhook_deliveries",
        "mail_outbox",
        Features.Replication.ReplicationLatencyTracker.Collection);

    public static bool IsPlatformProject(string projectId) =>
        string.Equals(projectId, ProjectId, StringComparison.Ordinal);

    public static bool IsSystemDatabase(string projectId, string databaseName) =>
        IsPlatformProject(projectId) && string.Equals(databaseName, SystemDatabaseName, StringComparison.Ordinal);

    public static bool IsCoreSystemCollection(string collectionName) =>
        CoreSystemCollections.Contains(collectionName);
}
