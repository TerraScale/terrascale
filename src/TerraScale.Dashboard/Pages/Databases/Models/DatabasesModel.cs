using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record DatabaseDetail(
    string Name,
    DatabaseStorageStatus? Storage,
    DashboardError? StorageError,
    IReadOnlyList<CollectionDefinition> Collections,
    DashboardError? CollectionsError,
    IReadOnlyList<BackupInfo> Backups,
    BackupSchedule? BackupSchedule,
    DashboardError? BackupsError)
{
    public string? EvictHint => Storage switch
    {
        null => "Storage status is unavailable.",
        { TieringEnabled: false } => "S3 tiering is disabled on this deployment.",
        { } storage when storage.Tier == StorageTiers.Cold => "Already in cold storage.",
        { } => null,
    };
}

public sealed record DatabasesModel(
    string ProjectId,
    IReadOnlyList<DatabaseInfo> Databases,
    DatabaseDetail? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    DiscoveryCapabilities? Capabilities)
{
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
        ? $"{DashboardFormat.Bytes(storage.RawBytes)} raw → {DashboardFormat.Bytes(storage.CompressedBytes)} zstd"
        : "No snapshot yet";

    public string BackupScheduleText(DatabaseDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        if (Capabilities?.Backups is { Enabled: false })
        {
            return "Automatic backups: unavailable · backups are disabled on this deployment";
        }

        return detail.BackupSchedule switch
        {
            { Enabled: true } schedule => $"Automatic backups: every {schedule.IntervalHours}h · keep {Snapshots(schedule.RetentionCount)}{(schedule.RetentionDays > 0 ? $" / {schedule.RetentionDays} days" : string.Empty)}",
            { Enabled: false } => "Automatic backups: off · manual snapshots only",
            null => "Automatic backups: status unavailable",
        };
    }

    public string ActionUrl(string action) => DashboardTabs.ActionUrl(DatabasesRoutes.Key, action, ProjectId);

    public string SelectUrl(string database) => DatabasesRoutes.SelectUrl(ProjectId, database);

    public string FragmentUrl(string database) => DatabasesRoutes.FragmentUrl(ProjectId, database);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([DatabasesRoutes.Key, ProjectId, action, .. keys]);

    public string ExplorerUrl(string database, string? collection) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl("explorer", ProjectId), ("db", database), ("col", collection));

    public string BackupDownloadUrl(string database, string backupId) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/databases/{Uri.EscapeDataString(database)}/backups/{Uri.EscapeDataString(backupId)}/download";

    private static string Snapshots(int count) => count == 1 ? "1 snapshot" : $"{count} snapshots";
}
