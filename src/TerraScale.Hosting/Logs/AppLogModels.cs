using System.Threading.Channels;

namespace TerraScale.Hosting;

public enum AppLogKind
{
    Request,
    Guest,
}

public enum AppLogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

public sealed record AppLogLimits(
    int MaxEntriesPerApp = 1_000,
    long MaxBytesPerApp = 1024 * 1024,
    int MaxTotalEntries = 20_000,
    long MaxTotalBytes = 32L * 1024 * 1024)
{
    public static AppLogLimits Default { get; } = new();
}

public sealed record AppRequestLogEntry(
    long Sequence,
    DateTimeOffset At,
    string Method,
    string Path,
    int Status,
    int DurationMs,
    AppTrigger Trigger,
    string Version,
    string? ErrorCode);

public sealed record AppGuestLogEntry(
    long Sequence,
    DateTimeOffset At,
    AppLogLevel Level,
    string Message,
    IReadOnlyDictionary<string, string>? Fields,
    string InvocationId,
    string Version);

public readonly union AppLogItem(AppRequestLogEntry, AppGuestLogEntry);

public sealed record AppLogStreamPage(
    IReadOnlyList<AppLogItem> Items,
    string? NextCursor,
    bool HasMore,
    int Retained,
    long RetainedBytes,
    long Missed,
    bool Gap);

public readonly union AppLogReadResult(AppLogStreamPage, HostingError);

public sealed record AppLogStats(
    long Calls,
    long GuestLines,
    long Faults,
    long Evicted,
    long DroppedLines,
    int RetainedEntries,
    long RetainedBytes,
    int RetainedApps);

public sealed class AppLogSubscription : IDisposable
{
    private readonly Channel<AppLogItem> channel;
    private readonly Action<AppLogSubscription> unsubscribe;
    private readonly AppLogLevel? levelFilter;
    private readonly AppLogKind? kindFilter;
    private long dropped;
    private int disposed;

    internal AppLogSubscription(
        string appId,
        int capacity,
        AppLogLevel? levelFilter,
        AppLogKind? kindFilter,
        Action<AppLogSubscription> unsubscribe)
    {
        AppId = appId;
        this.levelFilter = levelFilter;
        this.kindFilter = kindFilter;
        this.unsubscribe = unsubscribe;
        channel = Channel.CreateBounded<AppLogItem>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            },
            _ => Interlocked.Increment(ref dropped));
    }

    internal string AppId { get; }

    public ChannelReader<AppLogItem> Reader => channel.Reader;

    public long Dropped => Interlocked.Read(ref dropped);

    public long TakeDropped() => Interlocked.Exchange(ref dropped, 0);

    internal void Publish(AppLogItem item)
    {
        if (Matches(item))
        {
            channel.Writer.TryWrite(item);
        }
    }

    private bool Matches(AppLogItem item) => item switch
    {
        AppRequestLogEntry => kindFilter is null or AppLogKind.Request && levelFilter is null,
        AppGuestLogEntry guest => kindFilter is null or AppLogKind.Guest
            && (levelFilter is null || guest.Level >= levelFilter.Value),
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        unsubscribe(this);
        channel.Writer.TryComplete();
    }
}
