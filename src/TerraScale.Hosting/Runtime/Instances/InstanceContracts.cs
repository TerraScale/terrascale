namespace TerraScale.Hosting;

public interface IAppInstanceMemory
{
    long MemoryBytes { get; }

    long MemoryLimitBytes { get; }

    bool TryReleaseUnusedPages();
}

public enum AppInstanceStopReason
{
    Idle,
    Age,
    Memory,
    Deploy,
    Shutdown,
    Evicted,
}

public enum AppInstanceEvictionReason
{
    Idle,
    Age,
    Memory,
    Deploy,
    Shutdown,
    Evicted,
    Fault,
    MemoryLimit,
}

public sealed record AppInstanceMetadata(
    string Id,
    long Calls,
    DateTimeOffset StartedAt,
    string? Key);

public sealed record AppInstanceManagerOptions
{
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan OnStartTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan OnStopTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    public int BackoffFailureThreshold { get; init; } = 3;

    public double MemoryReplaceRatio { get; init; } = 0.80;

    public double MaxAgeSpreadRatio { get; init; } = 0.20;

    public double MaxAppBudgetShare { get; init; } = 0.25;

    public double MaxProjectBudgetShare { get; init; } = 0.50;

    public int MaxKeyWaiters { get; init; } = 128;

    public int MaxConcurrentStops { get; init; } = 8;

    public Action<Action>? ScheduleStop { get; init; }

    public Func<double>? RandomDouble { get; init; }
}

public sealed record AppInstanceMetricsSnapshot(
    AppKey Key,
    int InstancesNow,
    int IdleNow,
    int BusyNow,
    int WarmStandbyNow,
    long Starts,
    long StartFailures,
    long Hits,
    long FreshFallbacks,
    long EvictionsIdle,
    long EvictionsAge,
    long EvictionsMemory,
    long EvictionsDeploy,
    long EvictionsShutdown,
    long EvictionsEvicted,
    long EvictionsFault,
    long EvictionsMemoryLimit,
    long TotalStartMicros,
    long StartSamples,
    long LastStartMicros,
    long MaxStartMicros,
    long MemoryBytes)
{
    public long Calls { get; init; }
    public long? StartP50Micros { get; init; }
    public long? StartP95Micros { get; init; }

    public double AverageStartMicros => StartSamples > 0 ? (double)TotalStartMicros / StartSamples : 0.0;
}

public readonly union AppInstanceAcquireResult(AppManagedInstanceLease, HostingError);

public readonly union AppInstanceInvokeOutcome(GuestOutput, GuestFailure, HostingError);

public sealed class AppManagedInstanceLease : IDisposable
{
    private readonly AppInstanceManager _manager;
    private readonly AppInstanceMetrics _metrics;
    private int _returned;

    internal AppManagedInstanceLease(
        AppInstanceManager manager,
        InstanceSlot? slot,
        IAppInstance instance,
        AppInstanceMetadata metadata,
        bool wasHit,
        bool isFresh,
        AppInstanceMetrics metrics)
    {
        _manager = manager;
        Slot = slot;
        Instance = instance;
        Metadata = metadata;
        WasHit = wasHit;
        IsFresh = isFresh;
        _metrics = metrics;
    }

    internal InstanceSlot? Slot { get; }


    public IAppInstance Instance { get; }

    public AppInstanceMetadata Metadata { get; }

    public bool WasHit { get; }

    public bool IsFresh { get; }

    public void Return(bool healthy, bool countCall = true)
    {
        if (Interlocked.Exchange(ref _returned, 1) == 0)
        {
            if (countCall)
            {
                if (WasHit)
                {
                    _metrics.RecordHit();
                }
                else
                {
                    _metrics.RecordMiss();
                }
            }

            _manager.ReturnLease(this, healthy, countCall);
        }
    }

    public void Dispose() => Return(healthy: false, countCall: false);
}

internal static class AppInstanceReasonFormatting
{
    public static string ToWire(AppInstanceStopReason reason) => reason switch
    {
        AppInstanceStopReason.Idle => "idle",
        AppInstanceStopReason.Age => "age",
        AppInstanceStopReason.Memory => "memory",
        AppInstanceStopReason.Deploy => "deploy",
        AppInstanceStopReason.Shutdown => "shutdown",
        AppInstanceStopReason.Evicted => "evicted",
        _ => "evicted",
    };

    public static AppInstanceEvictionReason ToEviction(AppInstanceStopReason reason) => reason switch
    {
        AppInstanceStopReason.Idle => AppInstanceEvictionReason.Idle,
        AppInstanceStopReason.Age => AppInstanceEvictionReason.Age,
        AppInstanceStopReason.Memory => AppInstanceEvictionReason.Memory,
        AppInstanceStopReason.Deploy => AppInstanceEvictionReason.Deploy,
        AppInstanceStopReason.Shutdown => AppInstanceEvictionReason.Shutdown,
        AppInstanceStopReason.Evicted => AppInstanceEvictionReason.Evicted,
        _ => AppInstanceEvictionReason.Evicted,
    };
}
