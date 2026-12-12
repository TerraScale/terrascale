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
    public bool Browsable => !Cold && CollectionsError is null;

    public string? EvictHint => Storage switch
    {
        null => "Storage status is unavailable.",
        { TieringEnabled: false } => "Cold storage is unavailable.",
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
    bool? BackupsEnabled,
    IReadOnlyList<string>? AvailableRegions = null)
{
    public IReadOnlyList<string> Regions => AvailableRegions ?? [];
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

    public string ExplorerUrl(string database, string? collection) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl("explorer", ProjectId), ("db", database), ("col", collection));

    public string BackupDownloadUrl(string database, string backupId) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/databases/{Uri.EscapeDataString(database)}/backups/{Uri.EscapeDataString(backupId)}/download";

    private static string Snapshots(int count) => count == 1 ? "1 snapshot" : $"{count} snapshots";
}
