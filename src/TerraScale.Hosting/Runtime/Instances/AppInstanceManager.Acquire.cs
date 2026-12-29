using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager
{
    private ValueTask<AppInstanceAcquireResult> AcquireFreshAsync(
        AppModuleSource source,
        IAppModule module,
        AppInvocation invocation,
        bool isFallback)
    {
        AppInstanceMetrics metrics;
        lock (_gate)
        {
            if (_shuttingDown != 0)
            {
                return ValueTask.FromResult<AppInstanceAcquireResult>(HostingError.Busy());
            }

            if (_deletedApps.Contains(source.Key))
            {
                return ValueTask.FromResult<AppInstanceAcquireResult>(HostingError.Missing());
            }

            metrics = GetOrCreateMetricsLocked(source.Key);
            Interlocked.Increment(ref _activeLeases);
        }

        if (isFallback)
        {
            metrics.RecordFreshFallback();
        }

        var startStamp = Stopwatch.GetTimestamp();
        IAppInstance instance;
        try
        {
            instance = module.CreateInstance();
        }
        catch (Exception)
        {
            DecrementActiveLeases();
            metrics.RecordStartFailure();
            return ValueTask.FromResult<AppInstanceAcquireResult>(
                new HostingError(502, "app_start_failed", "Failed to start application instance."));
        }

        var now = _time.GetUtcNow();
        var startMicros = (long)(Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds * 1000.0);
        metrics.RecordStart(startMicros);

        var metadata = new AppInstanceMetadata(Guid.NewGuid().ToString("N"), 1, now, null);
        var lease = new AppManagedInstanceLease(this, slot: null, instance, metadata, wasHit: false, isFresh: true, metrics: metrics);
        return ValueTask.FromResult<AppInstanceAcquireResult>(lease);
    }

    private async ValueTask<AppInstanceAcquireResult> AcquireLongLivedAsync(
        AppModuleSource source,
        IAppModule module,
        AppInvocation invocation,
        ResolvedInstanceKey resolved,
        long estimatedBytes,
        Func<bool>? tryAcquireModuleOwner,
        Action? releaseModuleOwner,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = _time.GetUtcNow();
            if (invocation.Deadline <= now)
            {
                return TimeoutError();
            }

            AppInstanceGroup? group;
            InstanceSlot? hitSlot = null;
            InstanceSlot? startingSlot = null;
            InstanceSlot? standbySlot = null;
            SlotWaiter? waiter = null;
            List<StopWork>? toStop = null;
            HostingError? immediateError = null;
            var fallbackFreshForDeploy = false;

            lock (_gate)
            {
                if (_shuttingDown != 0)
                {
                    return HostingError.Busy();
                }

                if (_deletedApps.Contains(source.Key))
                {
                    return HostingError.Missing();
                }

                if (_activeVersions.TryGetValue(source.Key, out var activeVer)
                    && !string.Equals(activeVer, source.Version, StringComparison.Ordinal))
                {
                    fallbackFreshForDeploy = true;
                    group = null;
                }
                else
                {
                    group = GetOrCreateGroupLocked(source, module, estimatedBytes, tryAcquireModuleOwner, releaseModuleOwner);
                    if (group.IsDeleted)
                    {
                        immediateError = HostingError.Missing();
                    }
                    else if (group.IsDraining)
                    {
                        if (group.DrainReason == AppInstanceStopReason.Deploy)
                        {
                            fallbackFreshForDeploy = true;
                        }
                        else
                        {
                            immediateError = HostingError.Busy();
                        }
                    }
                    else
                    {
                        TryAcquireStepLocked(
                            group,
                            invocation,
                            resolved,
                            now,
                            out hitSlot,
                            out startingSlot,
                            out standbySlot,
                            out waiter,
                            out immediateError,
                            ref toStop);
                    }
                }
            }

            DispatchStops(toStop);

            if (fallbackFreshForDeploy)
            {
                return await AcquireFreshAsync(source, module, invocation, isFallback: true).ConfigureAwait(false);
            }

            if (immediateError is not null)
            {
                return immediateError;
            }

            if (hitSlot is not null)
            {
                return BuildLeaseForHit(hitSlot);
            }

            if (startingSlot is not null)
            {
                return StartAndAcquireSlot(group!, startingSlot, standbySlot, invocation, cancellationToken);
            }

            if (waiter is not null)
            {
                var remaining = invocation.Deadline - _time.GetUtcNow();
                if (remaining <= TimeSpan.Zero && RemoveWaiter(waiter))
                {
                    return TimeoutError();
                }

                var outcome = await AwaitWaiterAsync(waiter, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
                switch (outcome)
                {
                    case WaiterGrantedSlot granted:
                        return BuildLeaseForHit(granted.Slot);
                    case WaiterRejected rejected:
                        return rejected.Error;
                    case WaiterRetry:
                        continue;
                }
            }
        }
    }

    private void TryAcquireStepLocked(
        AppInstanceGroup group,
        AppInvocation invocation,
        ResolvedInstanceKey resolved,
        DateTimeOffset now,
        out InstanceSlot? hitSlot,
        out InstanceSlot? startingSlot,
        out InstanceSlot? standbySlot,
        out SlotWaiter? waiter,
        out HostingError? error,
        ref List<StopWork>? toStop)
    {
        hitSlot = null;
        startingSlot = null;
        standbySlot = null;
        waiter = null;
        error = null;

        if (resolved.IsKeyedLane)
        {
            var laneKey = resolved.ToLaneKey();
            if (group.KeyLanes.TryGetValue(laneKey, out var existingLane))
            {
                if (existingLane.Slot is { } existing)
                {
                    if (existing.State == InstanceSlotState.Idle)
                    {
                        if (IsSlotExpired(existing, now))
                        {
                            var reason = now >= existing.ExpiresAt ? AppInstanceStopReason.Age : AppInstanceStopReason.Idle;
                            DetachIdleSlotLocked(existing, reason, ref toStop);
                        }
                        else
                        {
                            RemoveFromIdleListsLocked(existing);
                            existing.State = InstanceSlotState.Busy;
                            existing.LastUsedAt = now;
                            group.Metrics.OnEnteredBusy(fromIdle: true);
                            Interlocked.Increment(ref _activeLeases);
                            hitSlot = existing;
                            return;
                        }
                    }
                    else
                    {
                        if (existingLane.Waiters.Count >= _options.MaxKeyWaiters)
                        {
                            error = HostingError.Busy();
                            return;
                        }

                        waiter = new SlotWaiter(group, existingLane, resolved.TenantId);
                        waiter.Node = existingLane.Waiters.AddLast(waiter);
                        return;
                    }
                }
            }
        }
        else
        {
            while (TryPopUnkeyedIdleLocked(group, resolved.TenantId, out var idle))
            {
                if (IsSlotExpired(idle, now))
                {
                    var reason = now >= idle.ExpiresAt ? AppInstanceStopReason.Age : AppInstanceStopReason.Idle;
                    DetachIdleSlotLocked(idle, reason, ref toStop);
                    continue;
                }

                RemoveFromIdleListsLocked(idle);
                idle.State = InstanceSlotState.Busy;
                idle.LastUsedAt = now;
                group.Metrics.OnEnteredBusy(fromIdle: true);
                Interlocked.Increment(ref _activeLeases);
                hitSlot = idle;
                return;
            }
        }

        if (group.Backoff.BackoffUntil > now)
        {
            var retryAfter = Math.Max(1, (int)Math.Ceiling((group.Backoff.BackoffUntil - now).TotalSeconds));
            error = new HostingError(
                503,
                "app_start_backoff",
                $"Application instance startup is backing off after repeated failures. Retry in {retryAfter}s.");
            return;
        }

        if (group.LiveCount >= group.MaxInstances && group.WarmStandby.Count == 0)
        {
            if (group.IdleLru.Last is { } victimNode)
            {
                DetachIdleSlotLocked(victimNode.Value, AppInstanceStopReason.Evicted, ref toStop);
            }
            else
            {
                if (group.CapacityWaiters.Count >= _options.MaxKeyWaiters)
                {
                    error = HostingError.Busy();
                    return;
                }

                waiter = new SlotWaiter(group, lane: null, resolved.TenantId);
                waiter.Node = group.CapacityWaiters.AddLast(waiter);
                return;
            }
        }

        if (group.WarmStandby.First is { } standbyNode)
        {
            standbySlot = standbyNode.Value;
            RemoveStandbyFromListsLocked(standbySlot);
            group.ActiveSlots.Remove(standbySlot);
            group.Metrics.OnStandbyRemoved();
            group.LiveCount = Math.Max(0, group.LiveCount - 1);
        }

        AffinityLaneKey? slotLaneKey = resolved.IsKeyedLane ? resolved.ToLaneKey() : null;
        var slot = new InstanceSlot(
            group,
            Guid.NewGuid().ToString("N"),
            invocation.Tenant,
            resolved.GuestKey,
            slotLaneKey)
        {
            State = InstanceSlotState.Starting,
            StartedAt = now,
            LastUsedAt = now,
            ExpiresAt = ComputeExpiresAt(now, group.MaxAge),
        };

        if (slotLaneKey is { } lk)
        {
            if (!group.KeyLanes.TryGetValue(lk, out var lane))
            {
                lane = new KeyLane(lk);
                group.KeyLanes.Add(lk, lane);
            }

            lane.Slot = slot;
        }

        group.LiveCount++;
        group.ActiveSlots.Add(slot);
        group.Metrics.OnInstanceAdded(isStandby: false);
        group.Metrics.OnEnteredBusy(fromIdle: false);

        Interlocked.Increment(ref _activeLeases);
        startingSlot = slot;
    }

    private sealed class CallGuard(IAppInstance instance, CancellationTokenSource hostCalls)
    {
        private readonly Lock _lock = new();
        private bool _finished;
        private bool _cancelled;

        public bool WasTimedOutOrCancelled => Volatile.Read(ref _cancelled);

        public void Cancel()
        {
            lock (_lock)
            {
                if (_finished || _cancelled)
                {
                    return;
                }

                _cancelled = true;
                try
                {
                    hostCalls.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                try
                {
                    instance.Interrupt();
                }
                catch (Exception)
                {
                }
            }
        }

        public void MarkFinished()
        {
            lock (_lock)
            {
                _finished = true;
            }
        }
    }
}
