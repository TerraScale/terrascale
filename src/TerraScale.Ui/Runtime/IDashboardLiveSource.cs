namespace TerraScale.Ui.Runtime;

public sealed record DashboardLiveEvent(string Kind, string? ProjectId, string? Database, string? Collection, string? OwnerId = null);

public static class DashboardLiveKinds
{
    public const string DocumentInsert = "document.insert";
    public const string DocumentUpdate = "document.update";
    public const string DocumentDelete = "document.delete";
    public const string SystemChange = "system.change";
    public const string FileUploaded = "file.uploaded";
    public const string FileDeleted = "file.deleted";
    public const string BackupCompleted = "backup.completed";
    public const string BackupFailed = "backup.failed";
    public const string BackupRestored = "backup.restored";
    public const string BackupDeleted = "backup.deleted";
    public const string BillingUpdated = "billing.updated";
    public const string DatabaseDeleted = "database.deleted";
    public const string ProjectDeleted = "project.deleted";
    public const string MetricsFlushed = "metrics.flushed";
}

public readonly record struct DashboardLiveRefused(string Reason);

public readonly union DashboardLiveSubscribeOutcome(IDisposable, DashboardLiveRefused);

public interface IDashboardLiveSource
{
    DashboardLiveSubscribeOutcome Subscribe(string? projectId, string userId, bool includeProjectDocuments, Action<DashboardLiveEvent> onEvent);
}
