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

    public bool Browsable => !Cold && CollectionsError is null;

    public string? EvictHint => Storage switch
    {
        null => "Storage status is unavailable.",
        { TieringEnabled: false } => "Cold storage is unavailable.",
        { } storage when storage.Tier == StorageTiers.Cold => "Already in cold storage.",
        { } => null,
    };
}

public sealed record DatabaseCard(DatabaseInfo Info, DatabaseStorageStatus? Storage, ProjectAnalytics? Analytics)
{
    public long Requests => Analytics?.Totals.Requests ?? 0;

    public double ErrorRate => Analytics?.Totals.ErrorRate ?? 0d;

    public IReadOnlyList<double> Series => Analytics?.Series.Select(static bucket => (double)bucket.Requests).ToArray() ?? [];

    public long? Bytes => Storage switch
    {
        null => null,
        { Tier: StorageTiers.Cold } cold => cold.CompressedBytes,
        { } hot => hot.LocalBytes,
    };
}

public sealed record DatabasesModel(
    string ProjectId,
    IReadOnlyList<DatabaseInfo> Databases,
    DatabaseDetail? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    bool? BackupsEnabled,
    IReadOnlyList<string>? AvailableRegions = null)
{
    public IReadOnlyList<DatabaseCard> Cards { get; init; } = [];

    public DatabaseInfo? Info(string database) =>
        Databases.FirstOrDefault(d => string.Equals(d.Name, database, StringComparison.Ordinal));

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

    private static readonly FrozenSet<string> CoreSystemCollections = FrozenSet.Create(
        StringComparer.Ordinal,
        "users",
        "sessions",
        "projects",
        "api_keys",
        "api_key_ledger",
        "auth_ledger",
        "auth_failures",
        "auth_features",
        "auth_pages",
        "hosted_apps",
        "hosted_releases",
        "hosted_state",
        "hosted_users",
        "hosted_payments",
        "databases",
        "buckets",
        "objects",
        "project_members",
        "project_invites",
        "project_file_purges",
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
        "mail_outbox");

    public bool IsPlatform(string database) =>
        Databases.Any(d => d.IsPlatform && string.Equals(d.Name, database, StringComparison.Ordinal));

    public bool IsProtectedCollection(string database, string collection) =>
        IsPlatform(database) && CoreSystemCollections.Contains(collection);

    public IReadOnlyList<CollectionDefinition> MutableCollections(DatabaseDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return !IsPlatform(detail.Name)
            ? detail.Collections
            : [.. detail.Collections.Where(c => !IsProtectedCollection(detail.Name, c.Name))];
    }

    public static bool CanEvict(DatabaseStorageStatus? storage) =>
        storage is { TieringEnabled: true } && !string.Equals(storage.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public static bool CanHydrate(DatabaseStorageStatus? storage) =>
        storage is not null && string.Equals(storage.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public static bool BackupScheduleEnabled(DatabaseDetail detail) => detail is { BackupSchedule.Enabled: true };

    public bool IsSelected(DatabaseInfo database) =>
        string.Equals(database?.Name, Detail?.Name, StringComparison.Ordinal);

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

    public string ActionUrl(string action) => DashboardTabs.ActionUrl(DatabasesRoutes.Key, action, ProjectId);

    public string SelectUrl(string database, string? collection = null) => DatabasesRoutes.SelectUrl(ProjectId, database, collection);

    public string FragmentUrl(string database, string? collection = null) => DatabasesRoutes.FragmentUrl(ProjectId, database, collection);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([DatabasesRoutes.Key, ProjectId, action, .. keys]);

    public string ExplorerUrl(string database, string? collection) => DatabasesRoutes.DocumentsUrl(ProjectId, database, collection);

    public string BackupDownloadUrl(string database, string backupId) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/databases/{Uri.EscapeDataString(database)}/backups/{Uri.EscapeDataString(backupId)}/download";

    private static string Snapshots(int count) => count == 1 ? "1 snapshot" : $"{count} snapshots";
}
