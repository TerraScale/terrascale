namespace TerraScale.Server.Infrastructure;

public readonly record struct FileUploadedEvent(string ProjectId, string Bucket, string Key, long SizeBytes, DateTimeOffset OccurredAt, string? TenantId = null);

public readonly record struct FileDeletedEvent(string ProjectId, string Bucket, string Key, DateTimeOffset OccurredAt, string? TenantId = null);

public readonly record struct BackupCompletedEvent(
    string ProjectId,
    string DatabaseId,
    string ObjectKey,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    DateTimeOffset OccurredAt);

public readonly record struct BackupFailedEvent(string ProjectId, string DatabaseId, string BackupId, string Reason, DateTimeOffset OccurredAt);

public readonly record struct BackupRestoredEvent(string ProjectId, string DatabaseId, string BackupId, long RestoreEpoch, DateTimeOffset OccurredAt);

public readonly record struct BackupDeletedEvent(string ProjectId, string DatabaseId, string BackupId, DateTimeOffset OccurredAt);

public readonly record struct BillingUpdatedEvent(string UserId, string PlanSlug, string Status, DateTimeOffset OccurredAt);

public readonly record struct UsageThresholdEvent(
    string OwnerId,
    string? ProjectId,
    string Resource,
    string PlanSlug,
    int Percent,
    long Used,
    long Limit,
    string Period,
    bool AssignedPlan,
    DateTimeOffset OccurredAt,
    string[] TargetProjects);

public readonly record struct DatabaseDeletedEvent(string ProjectId, string DatabaseName, DateTimeOffset OccurredAt, bool UnfinishedFork = false);

public readonly record struct ProjectDeletedEvent(string ProjectId, DateTimeOffset OccurredAt);

public readonly union PlatformEvent(
    FileUploadedEvent,
    FileDeletedEvent,
    BackupCompletedEvent,
    BackupFailedEvent,
    BackupRestoredEvent,
    BackupDeletedEvent,
    BillingUpdatedEvent,
    UsageThresholdEvent,
    DatabaseDeletedEvent,
    ProjectDeletedEvent);

public sealed partial class PlatformEventBus(ILogger<PlatformEventBus> logger)
{
    private readonly Lock _gate = new();
    private Subscription[] _subscriptions = [];

    public int SubscriberCount => Volatile.Read(ref _subscriptions).Length;

    public static string EventName(PlatformEvent platformEvent) => platformEvent switch
    {
        FileUploadedEvent => "file.uploaded",
        FileDeletedEvent => "file.deleted",
        BackupCompletedEvent => "backup.completed",
        BackupFailedEvent => "backup.failed",
        BackupRestoredEvent => "backup.restored",
        BackupDeletedEvent => "backup.deleted",
        BillingUpdatedEvent => "billing.updated",
        UsageThresholdEvent => "usage.threshold",
        DatabaseDeletedEvent => "database.deleted",
        ProjectDeletedEvent => "project.deleted",
    };

    public IDisposable Subscribe(Action<PlatformEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var subscription = new Subscription(this, handler);
        lock (_gate)
        {
            var current = _subscriptions;
            var next = new Subscription[current.Length + 1];
            current.CopyTo(next, 0);
            next[^1] = subscription;
            Volatile.Write(ref _subscriptions, next);
        }

        return subscription;
    }

    public void Publish(PlatformEvent platformEvent)
    {
        var snapshot = Volatile.Read(ref _subscriptions);
        foreach (var subscription in snapshot)
        {
            if (!subscription.IsActive)
            {
                continue;
            }

            try
            {
                subscription.Handler(platformEvent);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogSubscriberFailed(logger, ex, EventName(platformEvent));
            }
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            var current = _subscriptions;
            var index = Array.IndexOf(current, subscription);
            if (index < 0)
            {
                return;
            }

            var next = new Subscription[current.Length - 1];
            Array.Copy(current, 0, next, 0, index);
            Array.Copy(current, index + 1, next, index, current.Length - index - 1);
            Volatile.Write(ref _subscriptions, next);
        }
    }

    [LoggerMessage(EventId = 7300, Level = LogLevel.Error, Message = "Platform event subscriber failed while handling {EventName}")]
    private static partial void LogSubscriberFailed(ILogger logger, Exception exception, string eventName);

    private sealed class Subscription(PlatformEventBus owner, Action<PlatformEvent> handler) : IDisposable
    {
        private int _disposed;

        public Action<PlatformEvent> Handler { get; } = handler;

        public bool IsActive => Volatile.Read(ref _disposed) == 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Remove(this);
            }
        }
    }
}
