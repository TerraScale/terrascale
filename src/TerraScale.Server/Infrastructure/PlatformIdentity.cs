using System.Collections.Frozen;
using TerraScale.Hosting;

namespace TerraScale.Server.Infrastructure;

public readonly record struct PlatformWorkspaceReady;

public readonly union PlatformWorkspaceOutcome(PlatformWorkspaceReady, SystemConflict, SystemStorageError);

public static class PlatformIdentity
{
    public const string ProjectId = PlatformMigrationLayout.ReservedProjectId;
    public const string ProjectName = "terrascale";
    public const string SystemDatabaseId = "00000000000000000000000002";
    public const string SystemDatabaseName = "system";
    public const string AuthDatabaseId = PlatformMigrationLayout.ReservedAuthDatabaseId;
    public const string AuthDatabaseName = PlatformMigrationLayout.ReservedAuthDatabaseName;
    public const string DashboardDatabaseId = PlatformMigrationLayout.ReservedDashboardDatabaseId;
    public const string DashboardDatabaseName = PlatformMigrationLayout.ReservedDashboardDatabaseName;

    private static readonly FrozenSet<string> CoreSystemCollections = FrozenSet.Create(
        StringComparer.Ordinal,
        "users",
        "sessions",
        "projects",
        "api_keys",
        "api_key_ledger",
        SystemStore.KeyTenantReachCol,
        SystemStore.TenantTokenCutoffsCol,
        SystemStore.UsedTenantIdsCol,
        SystemStore.AppRemovalsCol,
        "auth_ledger",
        "auth_failures",
        Features.Auth.FeatureGateStore.Collection,
        Features.Auth.AuthPageStore.Collection,
        HostingSchema.Apps,
        HostingSchema.Releases,
        HostingSchema.State,
        HostingSchema.Users,
        HostingSchema.Payments,
        HostingSchema.AuthClients,
        HostingSchema.AuthGrants,
        HostingSchema.AuthKeys,
        HostingSchema.AuthLogouts,
        HostingSchema.AppSecrets,
        HostingSchema.AppJobs,
        HostingSchema.AppTicks,
        TerraScale.Ui.Runtime.HostingCollections.AppDescriptions,
        TerraScale.Ui.Runtime.HostingCollections.AppAlertRules,
        TerraScale.Ui.Runtime.HostingCollections.AppAlertStates,
        TerraScale.Ui.Runtime.HostingCollections.AppSymbols,
        TerraScale.Ui.Runtime.HostingCollections.AppErrorIssues,
        TerraScale.Ui.Runtime.HostingCollections.AppErrorAlertRules,
        TerraScale.Ui.Runtime.HostingCollections.AppErrorAlertStates,
        TerraScale.Ui.Runtime.HostingCollections.AssetBundles,
        Features.Hosting.AppDomainStore.Routes,
        Features.Hosting.AppDomainStore.Claims,
        "databases",
        "buckets",
        "objects",
        "project_members",
        "project_invites",
        Features.Projects.Transfers.TransferStore.Collection,
        Features.Projects.Transfers.TransferStore.BlocksCollection,
        Features.Projects.Transfers.TransferStore.ReviewsCollection,
        Features.Projects.Transfers.KeyRevokeSchedule.Collection,
        SystemStore.ProjectFilePurgesCol,
        "audit_logs",
        "signing_keys",
        "oauth_clients",
        "oauth_codes",
        "oauth_refresh_tokens",
        "oauth_authorizations",
        "oauth_tokens",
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
        Features.Billing.BillingStore.ProjectPlanOverridesCol,
        "billing_events",
        "invoice_reviews",
        "stripe_usage",
        "usage",
        "usage_requests",
        "request_budgets",
        "storage_budgets",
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
        Features.Replication.ReplicationLatencyTracker.Collection,
        "tenants",
        "tenancy_settings",
        Features.Tenancy.PersonalTenantJobs.JobsCollection,
        Features.Tenancy.PersonalTenantJobs.ProgressCollection,
        "schema_templates",
        "schema_rollouts",
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.JobsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.ItemsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.ControlsCollection,
        Features.DashboardPreferences.DashboardPreferencesSchema.ViewsCollection,
        Features.DashboardPreferences.DashboardPreferencesSchema.DefaultsCollection,
        PlatformStorage.LayoutCollection);

    public static bool IsPlatformProject(string projectId) =>
        string.Equals(projectId, ProjectId, StringComparison.Ordinal);

    public static bool IsSystemDatabase(string projectId, string databaseName) =>
        IsPlatformProject(projectId) && string.Equals(databaseName, SystemDatabaseName, StringComparison.Ordinal);

    public static bool IsAuthDatabase(string projectId, string databaseName) =>
        IsPlatformProject(projectId) && string.Equals(databaseName, AuthDatabaseName, StringComparison.Ordinal);

    public static bool IsDashboardDatabase(string projectId, string databaseName) =>
        IsPlatformProject(projectId) && string.Equals(databaseName, DashboardDatabaseName, StringComparison.Ordinal);

    public static bool IsProtectedDatabase(string projectId, string databaseName) =>
        IsSystemDatabase(projectId, databaseName)
        || (PlatformStorage.IsSplit && (IsAuthDatabase(projectId, databaseName) || IsDashboardDatabase(projectId, databaseName)));

    public static bool IsReservedDatabaseName(string projectId, string databaseName) =>
        IsPlatformProject(projectId) && IsReservedName(databaseName);

    public static bool IsProtectedDatabaseId(string databaseId) =>
        string.Equals(databaseId, SystemDatabaseId, StringComparison.Ordinal)
        || string.Equals(databaseId, AuthDatabaseId, StringComparison.Ordinal)
        || string.Equals(databaseId, DashboardDatabaseId, StringComparison.Ordinal);

    public static bool IsCoreSystemCollection(string collectionName) =>
        CoreSystemCollections.Contains(collectionName);

    private static bool IsReservedName(string databaseName) =>
        string.Equals(databaseName, SystemDatabaseName, StringComparison.Ordinal)
        || string.Equals(databaseName, AuthDatabaseName, StringComparison.Ordinal)
        || string.Equals(databaseName, DashboardDatabaseName, StringComparison.Ordinal);
}
