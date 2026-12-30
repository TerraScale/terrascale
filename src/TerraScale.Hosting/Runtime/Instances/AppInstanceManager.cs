using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager : IAsyncDisposable, IDisposable
{
    private const long DefaultEstimatedInstanceBytes = 512L * 1024;
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(30);

    private readonly AppMemoryBudget _budget;
    private readonly TimeProvider _time;
    private readonly AppInstanceManagerOptions _options;
    private readonly IDisposable _reclaimer;
    private readonly IDisposable? _releaseSubscription;
    private readonly ITimer? _sweepTimer;
    private readonly SemaphoreSlim _stopConcurrency;
    private readonly Lock _gate = new();
    private readonly Dictionary<AppInstanceGroupKey, AppInstanceGroup> _groups = [];
    private readonly Dictionary<AppKey, List<AppInstanceGroup>> _groupsByApp = [];
    private readonly Dictionary<AppKey, AppInstanceMetrics> _metricsByApp = [];
    private readonly Dictionary<AppKey, AppBudgetAccount> _appAccounts = [];
    private readonly Dictionary<string, ProjectBudgetAccount> _projectAccounts = new(StringComparer.Ordinal);
    private readonly Dictionary<AppKey, string> _activeVersions = [];
    private readonly HashSet<AppKey> _deletedApps = [];
    private readonly LinkedList<InstanceSlot> _globalIdleLru = new();
    private readonly HashSet<Task> _pendingStops = [];
    private readonly HashSet<InstanceSlot> _inFlightStops = [];
    private TaskCompletionSource? _allDrained;
    private int _activeLeases;
    private int _sweeping;
    private int _shuttingDown;
    private int _disposed;

    public AppInstanceManager(
        AppMemoryBudget? memoryBudget = null,
        TimeProvider? time = null,
        AppInstanceManagerOptions? options = null,
        AppReleaseCache? releases = null)
    {
        _budget = memoryBudget ?? AppMemoryBudget.Default;
        _time = time ?? TimeProvider.System;
        _options = options ?? new AppInstanceManagerOptions();
        _stopConcurrency = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentStops));
        _reclaimer = _budget.RegisterReclaimer(ReclaimMemory);
        _releaseSubscription = releases?.Subscribe(change =>
        {
            if (change.Version.Length == 0)
            {
                OnAppDeleted(change.Key);
            }
            else
            {
                OnVersionActivated(change.Key, change.Version);
            }
        });

        if (_options.SweepInterval > TimeSpan.Zero && _options.SweepInterval != Timeout.InfiniteTimeSpan)
        {
            _sweepTimer = _time.CreateTimer(
                static state => ((AppInstanceManager)state!).RunSweep(),
                this,
                _options.SweepInterval,
                _options.SweepInterval);
        }
    }

    public int TotalIdleCount
    {
        get
        {
            lock (_gate)
            {
                return _globalIdleLru.Count;
            }
        }
    }

    public int ActiveLeaseCount => Volatile.Read(ref _activeLeases);

    public int PendingStopCount
    {
        get
        {
            lock (_gate)
            {
                return _pendingStops.Count;
            }
        }
    }

    public int KeyLaneCount(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (!_groupsByApp.TryGetValue(key, out var list))
            {
                return 0;
            }

            var total = 0;
            for (var i = 0; i < list.Count; i++)
            {
                total += list[i].KeyLanes.Count;
            }

            return total;
        }
    }

    public AppInstanceMetricsSnapshot GetMetrics(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            return _metricsByApp.TryGetValue(key, out var metrics)
                ? metrics.Snapshot()
                : new AppInstanceMetrics(key).Snapshot();
        }
    }

    public IReadOnlyList<AppInstanceMetricsSnapshot> GetAllMetrics()
    {
        AppInstanceMetrics[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _metricsByApp.Values];
        }

        var result = new AppInstanceMetricsSnapshot[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            result[i] = snapshot[i].Snapshot();
        }

        return result;
    }

    public ValueTask<AppInstanceAcquireResult> AcquireAsync(
        AppModuleSource source,
        IAppModule module,
        AppInvocation invocation,
        string? room = null,
        long estimatedInstanceBytes = DefaultEstimatedInstanceBytes,
        Func<bool>? tryAcquireModuleOwner = null,
        Action? releaseModuleOwner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(invocation);

        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            return ValueTask.FromResult<AppInstanceAcquireResult>(HostingError.Busy());
        }

        var tenancyRequired = source.Manifest.Tenancy?.Required == true;
        var config = source.Manifest.EffectiveInstances;
        var resolved = ResolvedInstanceKey.Resolve(config, tenancyRequired, invocation, room);

        if (resolved.UseFresh)
        {
            return AcquireFreshAsync(source, module, invocation, config.Mode == AppInstances.LongLived);
        }

        return AcquireLongLivedAsync(
            source,
            module,
            invocation,
            resolved,
            Math.Max(64L * 1024, estimatedInstanceBytes),
            tryAcquireModuleOwner,
            releaseModuleOwner,
            cancellationToken);
    }

    public async ValueTask<AppInstanceInvokeOutcome> ExecuteAsync(
        AppModuleSource source,
        IAppModule module,
        string exportName,
        ReadOnlyMemory<byte> requestFrame,
        AppInvocation invocation,
        string? room = null,
        long estimatedInstanceBytes = DefaultEstimatedInstanceBytes,
        Func<bool>? tryAcquireModuleOwner = null,
        Action? releaseModuleOwner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(module);
        ArgumentException.ThrowIfNullOrEmpty(exportName);
        ArgumentNullException.ThrowIfNull(invocation);

        cancellationToken.ThrowIfCancellationRequested();

        var trace = invocation.Trace;
        var startStamp = AppTraceTiming.Start(trace);
        var acquired = await AcquireAsync(
            source,
            module,
            invocation,
            room,
            estimatedInstanceBytes,
            tryAcquireModuleOwner,
            releaseModuleOwner,
            cancellationToken).ConfigureAwait(false);

        var lease = acquired switch
        {
            AppManagedInstanceLease ok => ok,
            HostingError error => null,
        };
        if (lease is null)
        {
            var err = acquired switch
            {
                HostingError error => error,
                AppManagedInstanceLease => HostingError.Failed(),
            };
            AppTraceTiming.Record(trace, "runtime", "instance", startStamp, "error");
            return err;
        }

        AppTraceTiming.Record(trace, "runtime", "instance", startStamp, lease.WasHit ? "hit" : "start");

        var healthy = false;
        var countCall = false;
        try
        {
            if (!lease.Instance.HasExport(exportName))
            {
                healthy = true;
                countCall = false;
                return new GuestFailure(GuestFault.MissingExport, $"Export '{exportName}' was not found.");
            }

            var remaining = invocation.Deadline - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return new GuestFailure(GuestFault.Cancelled, "Invocation deadline expired before execution.");
            }

            var wireFrame = AppInstanceFrames.InjectInstance(requestFrame.Span, lease.Metadata);
            countCall = true;

            using var hostCalls = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var guard = new CallGuard(lease.Instance, hostCalls);
            var deadlineDelay = remaining > MaxTimerDelay ? MaxTimerDelay : remaining;
            using var deadlineTimer = _time.CreateTimer(
                static state => ((CallGuard)state!).Cancel(),
                guard,
                deadlineDelay,
                Timeout.InfiniteTimeSpan);
            using var cancelReg = cancellationToken.UnsafeRegister(
                static state => ((CallGuard)state!).Cancel(),
                guard);

            GuestResult guestResult;
            try
            {
                guestResult = lease.Instance.Invoke(exportName, wireFrame, invocation, hostCalls.Token);
            }
            catch (Exception ex)
            {
                guestResult = new GuestFailure(GuestFault.Trap, ex.Message);
            }
            finally
            {
                guard.MarkFinished();
            }

            if (guard.WasTimedOutOrCancelled || cancellationToken.IsCancellationRequested)
            {
                return guestResult switch
                {
                    GuestFailure failure => failure,
                    GuestOutput => new GuestFailure(GuestFault.Cancelled, "The application call was cancelled."),
                };
            }

            switch (guestResult)
            {
                case GuestOutput output:
                    healthy = true;
                    return output;
                case GuestFailure failure:
                    healthy = false;
                    return failure;
            }
            throw new System.Diagnostics.UnreachableException();
        }
        finally
        {
            lease.Return(healthy, countCall);
        }
    }

    public ValueTask WarmAsync(
        AppModuleSource source,
        IAppModule module,
        long estimatedInstanceBytes = DefaultEstimatedInstanceBytes,
        Func<bool>? tryAcquireModuleOwner = null,
        Action? releaseModuleOwner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(module);

        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            return ValueTask.CompletedTask;
        }

        var config = source.Manifest.EffectiveInstances;
        if (config.Mode != AppInstances.LongLived || config.Warm <= 0)
        {
            return ValueTask.CompletedTask;
        }

        AppInstanceGroup? group;
        lock (_gate)
        {
            if (_shuttingDown != 0 || _deletedApps.Contains(source.Key)
                || (_activeVersions.TryGetValue(source.Key, out var active) && active != source.Version))
            {
                return ValueTask.CompletedTask;
            }

            group = GetOrCreateGroupLocked(source, module, Math.Max(64L * 1024, estimatedInstanceBytes), tryAcquireModuleOwner, releaseModuleOwner);
            if (group.IsDraining)
            {
                return ValueTask.CompletedTask;
            }
        }

        return WarmGroupAsync(group, cancellationToken);
    }

    public void OnVersionActivated(AppKey key, string activeVersion)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrEmpty(activeVersion);

        List<StopWork>? toStop = null;
        List<SlotWaiter>? waitersToRetry = null;

        lock (_gate)
        {
            _deletedApps.Remove(key);
            _activeVersions[key] = activeVersion;

            if (_groupsByApp.TryGetValue(key, out var groups))
            {
                for (var i = groups.Count - 1; i >= 0; i--)
                {
                    var group = groups[i];
                    if (string.Equals(group.Source.Version, activeVersion, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    DrainGroupLocked(group, AppInstanceStopReason.Deploy, deleted: false, ref toStop, ref waitersToRetry);
                }
            }
        }

        WakeWaitersRetry(waitersToRetry);
        DispatchStops(toStop);
    }

    public void OnAppDeleted(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        List<StopWork>? toStop = null;
        List<SlotWaiter>? waitersToReject = null;

        lock (_gate)
        {
            _deletedApps.Add(key);
            _activeVersions.Remove(key);

            if (_groupsByApp.TryGetValue(key, out var groups))
            {
                for (var i = groups.Count - 1; i >= 0; i--)
                {
                    DrainGroupLocked(groups[i], AppInstanceStopReason.Evicted, deleted: true, ref toStop, ref waitersToReject);
                }
            }
        }

        WakeWaitersError(waitersToReject, HostingError.Missing());
        DispatchStops(toStop);
    }

    public void OnModuleEvicted(IAppModule module)
    {
        List<StopWork>? stops = null;
        List<SlotWaiter>? waiters = null;
        lock (_gate)
        {
            foreach (var group in _groupsByApp.Values.SelectMany(static groups => groups).ToArray())
            {
                if (ReferenceEquals(group.Module, module))
                {
                    DrainGroupLocked(group, AppInstanceStopReason.Evicted, false, ref stops, ref waiters);
                }
            }
        }

        WakeWaitersError(waiters, HostingError.Busy());
        DispatchStops(stops);
    }

    public void SweepNow() => RunSweep();

    public async Task DrainPendingStopsAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] snapshot;
            lock (_gate)
            {
                if (_pendingStops.Count == 0)
                {
                    return;
                }

                snapshot = [.. _pendingStops];
            }

            await Task.WhenAll(snapshot).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0)
        {
            return;
        }

        _sweepTimer?.Dispose();
        _releaseSubscription?.Dispose();
        _reclaimer.Dispose();

        List<StopWork>? toStop = null;
        List<SlotWaiter>? waitersToReject = null;
        Task drainedTask;

        lock (_gate)
        {
            Interlocked.Increment(ref _activeLeases);
            foreach (var group in _groupsByApp.Values.SelectMany(static groups => groups).ToArray())
            {
                DrainGroupLocked(group, AppInstanceStopReason.Shutdown, deleted: false, ref toStop, ref waitersToReject);
            }

            _allDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            drainedTask = _allDrained.Task;
        }

        WakeWaitersError(waitersToReject, HostingError.Busy());
        DispatchStops(toStop);
        DecrementActiveLeases();

        var shutdownTimeout = _options.ShutdownTimeout > TimeSpan.Zero ? _options.ShutdownTimeout : TimeSpan.FromSeconds(5);
        using var deadlineCts = new CancellationTokenSource(shutdownTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCts.Token);

        try
        {
            await drainedTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ForceInterruptRemaining();
            try
            {
                await drainedTask.WaitAsync(TimeSpan.FromMilliseconds(500), _time, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await ShutdownAsync().ConfigureAwait(false);
        _stopConcurrency.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ShutdownAsync().AsTask().GetAwaiter().GetResult();
        _stopConcurrency.Dispose();
    }
}
