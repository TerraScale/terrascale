using System.Collections.Frozen;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record DatabaseDetail(
    string Name,
    DatabaseStorageStatus? Storage,
    DashboardError? StorageError,
    bool Cold,
    IReadOnlyList<CollectionDefinition> Collections,
    DashboardError? CollectionsError,
    IReadOnlyList<BackupInfo> Backups,
    BackupSchedule? BackupSchedule,
    DashboardError? BackupsError,
    CollectionDefinition? Selected = null)
{
    public string Range { get; init; } = DatabasesRoutes.DefaultRange;

    public ProjectAnalytics? Analytics { get; init; }

    public DashboardError? AnalyticsError { get; init; }

    public ChannelOverview Channels { get; init; } = ChannelOverview.Cold;

    public bool Browsable => !Cold && CollectionsError is null;

    public string? Consistency { get; init; }

    public bool IsTenant { get; init; }

    public string? EvictHint => Storage switch
    {
        null => "Storage status is unavailable.",
        { TieringEnabled: false } => "Cold storage is unavailable.",
        { } storage when storage.Tier == StorageTiers.Cold => "Already in cold storage.",
        { } => null,
    };
}

public sealed partial record DatabasesModel(
    string ProjectId,
    DatabasesQuery Query,
    DatabasesContent Content,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    bool? BackupsEnabled,
    IReadOnlyList<string>? AvailableRegions = null)
{
    public TenancyState Tenancy { get; init; } = TenancyState.Unknown;

    public DirectoryPreferences Preferences { get; init; } = DirectoryPreferences.Unavailable;

    public DirectoryCapacity Capacity { get; init; } = new((DatabaseCapacity?)null);

    public DashboardError? Notice { get; init; }

    public string? Role { get; init; }

    public string UserId { get; init; } = string.Empty;

    public bool CanEditSchema => CanEdit(Role);

    public bool CanAdminister => Role is null or ProjectRoles.Owner or ProjectRoles.Admin;

    public static bool CanEdit(string? role) => role is not ProjectRoles.Viewer;

    public DatabasesQuery? Canonical { get; init; }

    public DatabaseDetail? Detail => Content switch
    {
        DatabaseOpened opened => opened.Detail,
        StandardListing => null,
        TenantListing => null,
        TenantDatabases => null,
        SchemaListing => null,
    };

    public DatabaseInfo? Selected => Content switch
    {
        DatabaseOpened opened => opened.Info,
        StandardListing => null,
        TenantListing => null,
        TenantDatabases => null,
        SchemaListing => null,
    };

    public string? SelectedTenantId => Selected?.Tenant?.TenantId;

    public string View => Content switch
    {
        DatabaseOpened opened => opened.Info.Tenant is null ? DatabasesViews.Standard : DatabasesViews.Tenants,
        StandardListing => DatabasesViews.Standard,
        TenantListing => DatabasesViews.Tenants,
        TenantDatabases => DatabasesViews.Tenants,
        SchemaListing => DatabasesViews.Schemas,
    };

    public bool ShowTenants => Tenancy.Readable || View == DatabasesViews.Tenants;

    public IReadOnlyList<RegionPeer> Regions =>
        (AvailableRegions ?? []).Select(static code => new RegionPeer(code, RegionCatalog.Resolve(code).Name, string.Empty, string.Empty)).ToArray();

    public string? PingUrl(string code)
    {
        var trimmed = code?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        var peerUrl = Regions.FirstOrDefault(peer => string.Equals(peer.Region.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))?.Url;
        return RegionLatency.HealthUrl(string.IsNullOrWhiteSpace(peerUrl) ? $"https://{trimmed.ToLowerInvariant()}.terrascale.tech" : peerUrl);
    }

    internal static readonly FrozenSet<string> CoreSystemCollections = FrozenSet.Create(
        StringComparer.Ordinal,
        [
            "users",
            "sessions",
            "projects",
            "api_keys",
            "api_key_ledger",
            "auth_ledger",
            "auth_failures",
            "auth_features",
            "auth_pages",
            .. HostingCollections.All,
            "databases",
            "buckets",
            "objects",
            "project_members",
            "project_invites",
            "project_transfers",
            "transfer_blocks",
            "inherited_access_reviews",
            "scheduled_key_revokes",
            "project_file_purges",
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
            "tenants",
            "tenancy_settings",
            "personal_tenant_jobs",
            "personal_tenant_progress",
            "schema_templates",
            "schema_rollouts",
            "schema_rollout_jobs",
            "schema_rollout_job_items",
            "schema_rollout_job_controls",
            "directory_views",
            "directory_defaults",
            "replication_heartbeats",
            "platform_layout",
        ]);

    public bool IsPlatformDatabase(string database) =>
        Selected is { IsPlatform: true } selected && string.Equals(selected.Name, database, StringComparison.Ordinal);

    public bool IsProtectedCollection(string database, string collection) =>
        IsPlatformDatabase(database) && CoreSystemCollections.Contains(collection);

    public IReadOnlyList<CollectionDefinition> MutableCollections(DatabaseDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return !IsPlatformDatabase(detail.Name)
            ? detail.Collections
            : [.. detail.Collections.Where(c => !IsProtectedCollection(detail.Name, c.Name))];
    }

    public static bool CanEvict(DatabaseStorageStatus? storage) =>
        storage is { TieringEnabled: true } && !string.Equals(storage.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public static bool CanHydrate(DatabaseStorageStatus? storage) =>
        storage is not null && string.Equals(storage.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public static bool BackupScheduleEnabled(DatabaseDetail detail) => detail is { BackupSchedule.Enabled: true };

    public string TierLabel => Detail?.Storage?.Tier is { } tier ? StorageText.Tier(tier) : "—";

    public string TierTone => Detail?.Storage?.Tier == StorageTiers.Cold ? DashboardTones.Info : DashboardTones.Ok;

    public string CompressionLabel => Detail?.Storage is { RawBytes: > 0 } storage
        ? $"{DashboardFormat.Bytes(storage.RawBytes)} raw → {DashboardFormat.Bytes(storage.CompressedBytes)} compressed"
        : "No snapshot yet";

    public string BackupScheduleText(DatabaseDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        if (BackupsEnabled is false)
        {
            return "Automatic backups are unavailable.";
        }

        return detail.BackupSchedule switch
        {
            { Enabled: true, DayOfWeek: { Length: > 0 } day } schedule => $"Automatic backups: {day}s at {(schedule.HourUtc ?? 0):00}:00 UTC · keep {Snapshots(schedule.RetentionCount)}{(schedule.RetentionDays > 0 ? $" / {schedule.RetentionDays} days" : string.Empty)}",
            { Enabled: true, HourUtc: int hourUtc } schedule => $"Automatic backups: daily at {hourUtc:00}:00 UTC · keep {Snapshots(schedule.RetentionCount)}{(schedule.RetentionDays > 0 ? $" / {schedule.RetentionDays} days" : string.Empty)}",
            { Enabled: true } schedule => $"Automatic backups: every {schedule.IntervalHours}h · keep {Snapshots(schedule.RetentionCount)}{(schedule.RetentionDays > 0 ? $" / {schedule.RetentionDays} days" : string.Empty)}",
            { Enabled: false } => "Automatic backups: off · manual snapshots only",
            null => "Automatic backups: status unavailable",
        };
    }

    public string ActionUrl(string action) => ConsoleActions.Url(
        DatabasesRoutes.Key,
        action,
        ProjectId,
        (DatabasesRoutes.RangeField, Query.Range == DatabasesRoutes.DefaultRange ? null : Query.Range));

    public string StateActionUrl(string action) => ConsoleActions.Url(
        DatabasesRoutes.Key,
        action,
        ProjectId,
        [.. Query.Fields(), (DatabasesRoutes.DatabaseField, Detail?.Name)]);

    public string SelectUrl(string database, string? collection = null) =>
        DatabasesRoutes.SelectUrl(ProjectId, database, collection, TenantOf(database));

    public string FragmentUrl(string database, string? collection = null) =>
        DatabasesRoutes.FragmentUrl(ProjectId, database, collection, TenantOf(database));

    public string DirectoryUrl(string view, string? tenant = null, string? search = null, string? cursor = null) =>
        DatabasesRoutes.DirectoryUrl(ProjectId, view, tenant, search, cursor);

    public string DirectoryFragmentUrl(string view, string? tenant = null, string? search = null, string? cursor = null) =>
        DatabasesRoutes.DirectoryFragmentUrl(ProjectId, view, tenant, search, cursor);

    private string? TenantOf(string database) =>
        Selected is { Tenant: { } binding } selected && string.Equals(selected.Name, database, StringComparison.Ordinal) ? binding.TenantId : null;

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([DatabasesRoutes.Key, ProjectId, action, .. keys]);

    public string ExplorerUrl(string database, string? collection) => DatabasesRoutes.DocumentsUrl(ProjectId, database, collection, TenantOf(database));

    public string BackupDownloadUrl(string database, string backupId) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/databases/{Uri.EscapeDataString(database)}/backups/{Uri.EscapeDataString(backupId)}/download";

    private static string Snapshots(int count) => count == 1 ? "1 snapshot" : $"{count} snapshots";
}
