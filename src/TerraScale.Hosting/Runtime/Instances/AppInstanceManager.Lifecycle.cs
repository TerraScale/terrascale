using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager
{
    private readonly record struct StopWork(
        InstanceSlot Slot,
        IAppInstance? Instance,
        AppInstanceStopReason Reason,
        bool RunOnStop,
        long BytesToRelease,
        Action? ReleaseModuleOwner);

    private AppInstanceAcquireResult StartAndAcquireSlot(
        AppInstanceGroup group,
        InstanceSlot slot,
        InstanceSlot? standbySlot,
        AppInvocation invocation,
        CancellationToken cancellationToken)
    {
        var startStamp = Stopwatch.GetTimestamp();
        var estimatedBytes = standbySlot is not null ? standbySlot.ChargedBytes : group.EstimatedInstanceBytes;
        var reservedBytes = 0L;
        var ownsModule = false;
        IAppInstance? created = null;

        try
        {
            if (standbySlot is not null)
            {
                created = standbySlot.Instance;
                reservedBytes = standbySlot.ChargedBytes;
                standbySlot.Instance = null;
                standbySlot.ChargedBytes = 0;
                standbySlot.ReportLinearMemory(0);
                ownsModule = group.ReleaseModuleOwner is not null;
            }
            else
            {
                if (!TryReserveBudgetForSlot(group, estimatedBytes, out reservedBytes))
                {
                    FailStartingSlot(group, slot, created: null, reservedBytes: 0, ownsModule: false, countStartFailure: false);
                    return HostingError.Busy();
                }

                if (group.TryAcquireModuleOwner is not null && !group.TryAcquireModuleOwner())
                {
                    FailStartingSlot(group, slot, created: null, reservedBytes, ownsModule: false, countStartFailure: false);
                    return HostingError.Busy();
                }

                ownsModule = group.ReleaseModuleOwner is not null;
                created = group.Module.CreateInstance();
            }

            if (created is null)
            {
                FailStartingSlot(group, slot, created: null, reservedBytes, ownsModule, countStartFailure: true);
                return new HostingError(502, "app_start_failed", "Failed to create application instance.");
            }

            if (created.HasExport("on_start"))
            {
                var startErr = RunOnStart(group, slot, created, invocation, cancellationToken);
                if (startErr is not null)
                {
                    FailStartingSlot(group, slot, created, reservedBytes, ownsModule, countStartFailure: true);
                    return startErr;
                }
            }

            var memory = ReadInstanceMemory(created, estimatedBytes);
            var actualBytes = memory.ChargedBytes;
            var delta = actualBytes - reservedBytes;
            if (delta > 0)
            {
                if (TryReserveBudgetForSlot(group, delta, out var extra))
                {
                    reservedBytes += extra;
                }
                else
                {
                    FailStartingSlot(group, slot, created, reservedBytes, ownsModule, countStartFailure: false);
                    return HostingError.Busy();
                }
            }
            else if (delta < 0)
            {
                ReleaseBudgetBytes(group, -delta);
                reservedBytes = actualBytes;
            }

            var startMicros = (long)(Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds * 1000.0);
            var now = _time.GetUtcNow();

            lock (_gate)
            {
                slot.Instance = created;
                slot.Started = true;
                slot.State = InstanceSlotState.Busy;
                slot.StartedAt = now;
                slot.LastUsedAt = now;
                slot.ExpiresAt = ComputeExpiresAt(now, group.MaxAge);
                slot.ChargedBytes = reservedBytes;
                slot.ReportLinearMemory(memory.LinearBytes);
                slot.Calls = 1;
                group.Backoff.ConsecutiveFailures = 0;
                group.Backoff.BackoffUntil = default;
            }

            group.Metrics.RecordStart(startMicros);

            if (standbySlot is not null && group.WarmTarget > 0)
            {
                TriggerBackgroundWarm(group);
            }

            var meta = new AppInstanceMetadata(slot.Id, slot.Calls, slot.StartedAt, slot.GuestKey);
            return new AppManagedInstanceLease(this, slot, created, meta, wasHit: false, isFresh: false, metrics: group.Metrics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FailStartingSlot(group, slot, created, reservedBytes, ownsModule, countStartFailure: false);
            throw;
        }
        catch (Exception)
        {
            FailStartingSlot(group, slot, created, reservedBytes, ownsModule, countStartFailure: true);
            return new HostingError(502, "app_start_failed", "Application instance startup failed.");
        }
    }

    private HostingError? RunOnStart(
        AppInstanceGroup group,
        InstanceSlot slot,
        IAppInstance instance,
        AppInvocation callerInvocation,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var startCap = now + _options.OnStartTimeout;
        var deadline = callerInvocation.Deadline < startCap ? callerInvocation.Deadline : startCap;
        var remaining = deadline - now;
        if (remaining <= TimeSpan.Zero)
        {
            return TimeoutError();
        }

        var startInvocation = new AppInvocation(
            group.Source.Key,
            group.Source.Version,
            group.Source.Manifest,
            callerInvocation.Trigger,
            user: null,
            tenant: slot.Tenant,
            deadline: deadline)
        {
            Trace = callerInvocation.Trace,
        };

        var frame = AppInstanceFrames.BuildStartFrame(
            group.Source.Manifest.Wire,
            slot.Id,
            slot.GuestKey,
            slot.Tenant,
            group.Source.Version);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var guard = new CallGuard(instance, cts);
        var delay = remaining > MaxTimerDelay ? MaxTimerDelay : remaining;
        using var timer = _time.CreateTimer(static s => ((CallGuard)s!).Cancel(), guard, delay, Timeout.InfiniteTimeSpan);
        using var reg = cancellationToken.UnsafeRegister(static s => ((CallGuard)s!).Cancel(), guard);

        GuestResult result;
        try
        {
            result = instance.Invoke("on_start", frame, startInvocation, cts.Token);
        }
        catch (Exception)
        {
            return new HostingError(502, "app_start_failed", "Application on_start hook failed.");
        }
        finally
        {
            guard.MarkFinished();
        }

        if (guard.WasTimedOutOrCancelled)
        {
            return new HostingError(504, "app_start_timeout", "Application on_start hook exceeded its timeout.");
        }

        return result switch
        {
            GuestOutput => null,
            GuestFailure { Fault: GuestFault.MissingExport } => null,
            GuestFailure => new HostingError(502, "app_start_failed", "Application on_start hook failed."),
        };
    }

    private void FailStartingSlot(
        AppInstanceGroup group,
        InstanceSlot slot,
        IAppInstance? created,
        long reservedBytes,
        bool ownsModule,
        bool countStartFailure)
    {
        slot.TryClaimStop();

        List<SlotWaiter>? waitersToWake = null;
        lock (_gate)
        {
            slot.State = InstanceSlotState.Disposed;
            group.ActiveSlots.Remove(slot);
            group.LiveCount = Math.Max(0, group.LiveCount - 1);
            group.Metrics.OnLeftBusy(toIdle: false);
            group.Metrics.OnInstanceRemoved();

            if (slot.LaneKey is { } lk && group.KeyLanes.TryGetValue(lk, out var lane))
            {
                if (ReferenceEquals(lane.Slot, slot))
                {
                    lane.Slot = null;
                }

                while (lane.Waiters.First is { } nextNode)
                {
                    lane.Waiters.RemoveFirst();
                    nextNode.Value.Node = null;
                    waitersToWake ??= [];
                    waitersToWake.Add(nextNode.Value);
                }

                if (lane.IsEmpty)
                {
                    group.KeyLanes.Remove(lk);
                }
            }

            if (group.CapacityWaiters.First is { } capNode)
            {
                group.CapacityWaiters.RemoveFirst();
                capNode.Value.Node = null;
                waitersToWake ??= [];
                waitersToWake.Add(capNode.Value);
            }

            if (countStartFailure)
            {
                group.Metrics.RecordStartFailure();
                group.Backoff.ConsecutiveFailures++;
                if (group.Backoff.ConsecutiveFailures >= _options.BackoffFailureThreshold)
                {
                    var shift = Math.Min(group.Backoff.ConsecutiveFailures - _options.BackoffFailureThreshold, 6);
                    var delayMs = _options.InitialBackoff.TotalMilliseconds * (1 << shift);
                    var cappedMs = Math.Min(delayMs, _options.MaxBackoff.TotalMilliseconds);
                    group.Backoff.BackoffUntil = _time.GetUtcNow() + TimeSpan.FromMilliseconds(Math.Max(1.0, cappedMs));
                }
            }

            CleanupGroupIfEmptyLocked(group);
        }

        if (created is not null)
        {
            try
            {
                created.Dispose();
            }
            catch (Exception)
            {
            }
        }

        if (reservedBytes > 0)
        {
            ReleaseBudgetBytes(group, reservedBytes);
        }

        if (ownsModule)
        {
            group.ReleaseModuleOwner?.Invoke();
        }

        DecrementActiveLeases();
        WakeWaitersRetry(waitersToWake);
    }

    internal void ReturnLease(AppManagedInstanceLease lease, bool healthy, bool countCall)
    {
        if (lease.IsFresh || lease.Slot is null)
        {
            try
            {
                lease.Instance.Dispose();
            }
            catch (Exception)
            {
            }

            DecrementActiveLeases();
            return;
        }

        var slot = lease.Slot;
        var group = slot.Group;

        if (!countCall && slot.Calls > 0)
        {
            slot.Calls--;
        }

        if (!healthy)
        {
            ReturnFaultedSlot(group, slot);
            return;
        }

        var now = _time.GetUtcNow();
        var memory = ReadInstanceMemory(lease.Instance, slot.ChargedBytes > 0 ? slot.ChargedBytes : group.EstimatedInstanceBytes);
        var memBytes = memory.ChargedBytes;
        var limitBytes = ReadInstanceMemoryLimitBytes(lease.Instance, group.MemoryLimitBytes) - group.ReservedHeapBytes;
        var overMemoryThreshold = limitBytes > 0 && memory.LinearBytes > (long)(limitBytes * _options.MemoryReplaceRatio);

        if (overMemoryThreshold)
        {
            group.Metrics.RecordEviction(AppInstanceEvictionReason.MemoryLimit);
            ReturnCleanStopSlot(group, slot, AppInstanceStopReason.Memory, recordStopReasonMetric: false);
            return;
        }

        var delta = memBytes - slot.ChargedBytes;
        if (delta > 0)
        {
            if (TryReserveBudgetForSlot(group, delta, out var added))
            {
                slot.ChargedBytes += added;
            }
            else
            {
                ReturnCleanStopSlot(group, slot, AppInstanceStopReason.Memory, recordStopReasonMetric: true);
                return;
            }
        }
        else if (delta < 0)
        {
            ReleaseBudgetBytes(group, -delta);
            slot.ChargedBytes = memBytes;
        }

        slot.ReportLinearMemory(memory.LinearBytes);

        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            ReturnCleanStopSlot(group, slot, AppInstanceStopReason.Shutdown, recordStopReasonMetric: true);
            return;
        }

        if (now >= slot.ExpiresAt)
        {
            ReturnCleanStopSlot(group, slot, AppInstanceStopReason.Age, recordStopReasonMetric: true);
            return;
        }

        TryReleaseIdlePages(lease.Instance);
        while (true)
        {
            SlotWaiter? handoffWaiter = null;
            StopWork? stopWork = null;

            lock (_gate)
            {
                if (_shuttingDown != 0)
                {
                    stopWork = DetachBusySlotForCleanStopLocked(group, slot, AppInstanceStopReason.Shutdown, recordStopReasonMetric: true, out _);
                }
                else if (group.IsDraining)
                {
                    stopWork = DetachBusySlotForCleanStopLocked(group, slot, group.DrainReason, recordStopReasonMetric: true, out _);
                }
                else
                {
                    handoffWaiter = TryPopDirectHandoffWaiterLocked(group, slot);
                    if (handoffWaiter is not null)
                    {
                        slot.State = InstanceSlotState.Busy;
                        slot.LastUsedAt = now;
                    }
                    else
                    {
                        slot.IdleHinted = false;
                        slot.State = InstanceSlotState.Idle;
                        slot.LastUsedAt = now;
                        AddToIdleListsLocked(group, slot);
                        group.Metrics.OnLeftBusy(toIdle: true);
                    }
                }
            }

            if (stopWork is { } work)
            {
                DispatchStop(work);
                DecrementActiveLeases();
                return;
            }

            if (handoffWaiter is not null)
            {
                if (handoffWaiter.TryComplete(new WaiterGrantedSlot(slot)))
                {
                    return;
                }

                continue;
            }

            DecrementActiveLeases();
            return;
        }
    }

    private void ReturnFaultedSlot(AppInstanceGroup group, InstanceSlot slot)
    {
        slot.TryClaimStop();

        IAppInstance? instance;
        long bytesToRelease;
        List<SlotWaiter>? waitersToWake = null;

        lock (_gate)
        {
            instance = slot.Instance;
            slot.Instance = null;
            slot.State = InstanceSlotState.Disposed;
            bytesToRelease = DetachBudgetAccountLocked(group, slot);
            group.ActiveSlots.Remove(slot);
            group.LiveCount = Math.Max(0, group.LiveCount - 1);
            group.Metrics.OnLeftBusy(toIdle: false);
            group.Metrics.OnInstanceRemoved();
            group.Metrics.RecordEviction(AppInstanceEvictionReason.Fault);

            WakeAfterSlotGoneLocked(group, slot, ref waitersToWake);
            CleanupGroupIfEmptyLocked(group);
        }

        if (instance is not null)
        {
            try
            {
                instance.Dispose();
            }
            catch (Exception)
            {
            }
        }

        if (bytesToRelease > 0)
        {
            _budget.Release(group.Source.Key, bytesToRelease);
        }

        group.ReleaseModuleOwner?.Invoke();
        DecrementActiveLeases();
        WakeWaitersRetry(waitersToWake);

        if (group.WarmTarget > 0 && !group.IsDraining && Volatile.Read(ref _shuttingDown) == 0)
        {
            TriggerBackgroundWarm(group);
        }
    }

    private void ReturnCleanStopSlot(
        AppInstanceGroup group,
        InstanceSlot slot,
        AppInstanceStopReason reason,
        bool recordStopReasonMetric)
    {
        StopWork? work;
        List<SlotWaiter>? waitersToWake;
        lock (_gate)
        {
            work = DetachBusySlotForCleanStopLocked(group, slot, reason, recordStopReasonMetric, out waitersToWake);
        }

        WakeWaitersRetry(waitersToWake);
        if (work is { } stop)
        {
            DispatchStop(stop);
        }

        DecrementActiveLeases();

        if (group.WarmTarget > 0 && !group.IsDraining && Volatile.Read(ref _shuttingDown) == 0)
        {
            TriggerBackgroundWarm(group);
        }
    }

    private StopWork? DetachBusySlotForCleanStopLocked(
        AppInstanceGroup group,
        InstanceSlot slot,
        AppInstanceStopReason reason,
        bool recordStopReasonMetric,
        out List<SlotWaiter>? waitersToWake)
    {
        waitersToWake = null;
        var claimed = slot.TryClaimStop();
        var instance = slot.Instance;
        slot.Instance = null;
        slot.State = InstanceSlotState.Stopping;
        var bytesToRelease = DetachBudgetAccountLocked(group, slot);
        group.ActiveSlots.Remove(slot);
        group.LiveCount = Math.Max(0, group.LiveCount - 1);
        group.Metrics.OnLeftBusy(toIdle: false);
        group.Metrics.OnInstanceRemoved();
        if (recordStopReasonMetric)
        {
            group.Metrics.RecordEviction(AppInstanceReasonFormatting.ToEviction(reason));
        }

        WakeAfterSlotGoneLocked(group, slot, ref waitersToWake);
        CleanupGroupIfEmptyLocked(group);

        if (!claimed)
        {
            return null;
        }

        return new StopWork(slot, instance, reason, slot.Started, bytesToRelease, group.ReleaseModuleOwner);
    }
}
