namespace TerraScale.Hosting;

internal readonly record struct AppInstanceGroupKey(
    AppKey App,
    string Version,
    IAppModule Module,
    AppInstanceConfig Config,
    bool TenancyRequired);

internal sealed class AppInstanceGroup
{
    public AppInstanceGroup(
        AppInstanceGroupKey key,
        AppModuleSource source,
        IAppModule module,
        AppInstanceMetrics metrics,
        long estimatedInstanceBytes,
        Func<bool>? tryAcquireModuleOwner,
        Action? releaseModuleOwner)
    {
        Key = key;
        Source = source;
        Module = module;
        Metrics = metrics;
        TryAcquireModuleOwner = tryAcquireModuleOwner;
        ReleaseModuleOwner = releaseModuleOwner;
        Config = source.Manifest.EffectiveInstances;
        TenancyRequired = key.TenancyRequired;
        IdleTimeout = TimeSpan.FromSeconds(Math.Max(1, Config.IdleSeconds));
        MaxAge = TimeSpan.FromSeconds(Math.Max(1, Config.MaxAgeSeconds));
        MemoryLimitBytes = (long)Math.Max(1, source.Manifest.Limits.MemoryMb) * 1024L * 1024L;
        ReservedHeapBytes = module is WasmtimeModule { UsesExceptions: true } ? MemoryLimitBytes / 2 : 0;
        EstimatedInstanceBytes = Math.Max(64L * 1024, estimatedInstanceBytes) + ReservedHeapBytes;
        MaxInstances = Math.Max(1, Config.Max);
        WarmTarget = Config.Mode == AppInstances.LongLived
            ? Math.Clamp(Config.Warm, 0, Math.Min(AppInstanceConfig.MaxWarm, MaxInstances))
            : 0;
        IsUnkeyedWarm = WarmTarget > 0 && Config.Key == AppInstanceKeyMode.None && !TenancyRequired;
    }

    public AppInstanceGroupKey Key { get; }

    public AppModuleSource Source { get; }

    public IAppModule Module { get; }

    public AppInstanceMetrics Metrics { get; }

    public AppInstanceConfig Config { get; }

    public bool TenancyRequired { get; }

    public long ReservedHeapBytes { get; }

    public void AdjustBudgetMetrics(long delta)
    {
        if (ReservedHeapBytes == 0)
        {
            Metrics.AdjustMemoryBytes(delta);
        }
    }

    public long EstimatedInstanceBytes { get; }

    public long MemoryLimitBytes { get; }

    public TimeSpan IdleTimeout { get; }

    public TimeSpan MaxAge { get; }

    public int MaxInstances { get; }

    public int WarmTarget { get; }

    public bool IsUnkeyedWarm { get; }

    public Func<bool>? TryAcquireModuleOwner { get; }

    public Action? ReleaseModuleOwner { get; }

    public Dictionary<AffinityLaneKey, KeyLane> KeyLanes { get; } = [];

    public LinkedList<InstanceSlot> UnkeyedIdle { get; } = new();

    public Dictionary<string, LinkedList<InstanceSlot>> TenantBuckets { get; } = new(StringComparer.Ordinal);

    public LinkedList<InstanceSlot> WarmStandby { get; } = new();

    public LinkedList<InstanceSlot> IdleLru { get; } = new();

    public LinkedList<SlotWaiter> CapacityWaiters { get; } = new();

    public HashSet<InstanceSlot> ActiveSlots { get; } = [];

    public StartBackoffState Backoff;

    public int LiveCount { get; set; }

    public int WarmingCount { get; set; }

    public bool IsDraining { get; set; }

    public AppInstanceStopReason DrainReason { get; set; } = AppInstanceStopReason.Deploy;

    public bool IsDeleted { get; set; }

    public bool IsEmpty => LiveCount == 0 && WarmingCount == 0 && ActiveSlots.Count == 0 && CapacityWaiters.Count == 0 && KeyLanes.Count == 0;
}

internal sealed class AppBudgetAccount(AppKey key)
{
    public AppKey Key { get; } = key;

    public long ChargedBytes { get; set; }

    public LinkedList<InstanceSlot> IdleLru { get; } = new();
}

internal sealed class ProjectBudgetAccount(string projectId)
{
    public string ProjectId { get; } = projectId;

    public long ChargedBytes { get; set; }

    public LinkedList<InstanceSlot> IdleLru { get; } = new();
}
