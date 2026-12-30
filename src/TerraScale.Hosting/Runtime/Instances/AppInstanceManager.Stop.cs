using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager
{
    private void DispatchStops(List<StopWork>? works)
    {
        if (works is null)
        {
            return;
        }

        for (var i = 0; i < works.Count; i++)
        {
            DispatchStop(works[i]);
        }
    }

    private void DispatchStop(StopWork work)
    {
        if (work.Instance is null)
        {
            if (work.BytesToRelease > 0)
            {
                _budget.Release(work.Slot.Group.Source.Key, work.BytesToRelease);
            }

            work.ReleaseModuleOwner?.Invoke();
            return;
        }

        if (!work.RunOnStop || !SafeHasExport(work.Instance, "on_stop"))
        {
            try
            {
                work.Instance.Dispose();
            }
            catch (Exception)
            {
            }

            if (work.BytesToRelease > 0)
            {
                _budget.Release(work.Slot.Group.Source.Key, work.BytesToRelease);
            }

            work.ReleaseModuleOwner?.Invoke();
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = tcs.Task;
        lock (_gate)
        {
            _pendingStops.Add(task);
            _inFlightStops.Add(work.Slot);
            work.Slot.Instance = work.Instance;
        }

        Action runner = () => _ = ExecuteStopAsync(work, tcs);
        if (_options.ScheduleStop is { } customSchedule)
        {
            customSchedule(runner);
        }
        else
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => state(), runner, preferLocal: false);
        }
    }

    private async Task ExecuteStopAsync(StopWork work, TaskCompletionSource completion)
    {
        var acquiredSem = false;
        try
        {
            await _stopConcurrency.WaitAsync().ConfigureAwait(false);
            acquiredSem = true;

            var instance = work.Instance!;
            var now = _time.GetUtcNow();
            var stopTimeout = _options.OnStopTimeout > TimeSpan.Zero && _options.OnStopTimeout < TimeSpan.FromSeconds(2) ? _options.OnStopTimeout : TimeSpan.FromSeconds(2);
            var stopInvocation = new AppInvocation(
                work.Slot.Group.Source.Key,
                work.Slot.Group.Source.Version,
                work.Slot.Group.Source.Manifest,
                AppTrigger.Cron,
                user: null,
                tenant: work.Slot.Tenant,
                deadline: now + stopTimeout);

            var frame = AppInstanceFrames.BuildStopFrame(work.Slot.Group.Source.Manifest.Wire, work.Reason);
            using var cts = new CancellationTokenSource();
            var guard = new CallGuard(instance, cts);
            using var timer = _time.CreateTimer(static s => ((CallGuard)s!).Cancel(), guard, stopTimeout, Timeout.InfiniteTimeSpan);
            try
            {
                _ = instance.Invoke("on_stop", frame, stopInvocation, cts.Token);
            }
            catch (Exception)
            {
            }
            finally
            {
                guard.MarkFinished();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (acquiredSem)
            {
                try
                {
                    _stopConcurrency.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            try
            {
                work.Instance?.Dispose();
            }
            catch (Exception)
            {
            }

            if (work.BytesToRelease > 0)
            {
                _budget.Release(work.Slot.Group.Source.Key, work.BytesToRelease);
            }

            work.ReleaseModuleOwner?.Invoke();

            TaskCompletionSource? toSignal = null;
            lock (_gate)
            {
                work.Slot.Instance = null;
                work.Slot.State = InstanceSlotState.Disposed;
                _inFlightStops.Remove(work.Slot);
                _pendingStops.Remove(completion.Task);
                if (_shuttingDown != 0 && _activeLeases == 0 && _pendingStops.Count == 0)
                {
                    toSignal = _allDrained;
                }
            }

            completion.TrySetResult();
            toSignal?.TrySetResult();
        }
    }

    private void ForceInterruptRemaining()
    {
        List<IAppInstance>? targets = null;
        lock (_gate)
        {
            foreach (var group in _groupsByApp.Values.SelectMany(static groups => groups))
            {
                foreach (var slot in group.ActiveSlots)
                {
                    if (slot.Instance is { } inst)
                    {
                        targets ??= [];
                        targets.Add(inst);
                    }
                }
            }

            foreach (var stopping in _inFlightStops)
            {
                if (stopping.Instance is { } inst)
                {
                    targets ??= [];
                    targets.Add(inst);
                }
            }
        }

        if (targets is not null)
        {
            for (var i = 0; i < targets.Count; i++)
            {
                try
                {
                    targets[i].Interrupt();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private void DrainGroupLocked(
        AppInstanceGroup group,
        AppInstanceStopReason reason,
        bool deleted,
        ref List<StopWork>? toStop,
        ref List<SlotWaiter>? waiters)
    {
        group.IsDraining = true;
        group.DrainReason = reason;
        if (deleted)
        {
            group.IsDeleted = true;
        }

        while (group.IdleLru.First is { } idleNode)
        {
            DetachIdleSlotLocked(idleNode.Value, reason, ref toStop);
        }

        while (group.WarmStandby.First is { } standbyNode)
        {
            DetachStandbySlotLocked(standbyNode.Value, ref toStop);
        }

        while (group.CapacityWaiters.First is { } capNode)
        {
            group.CapacityWaiters.RemoveFirst();
            capNode.Value.Node = null;
            waiters ??= [];
            waiters.Add(capNode.Value);
        }

        if (group.KeyLanes.Count > 0)
        {
            List<AffinityLaneKey>? emptyLanes = null;
            foreach (var (lk, lane) in group.KeyLanes)
            {
                while (lane.Waiters.First is { } wNode)
                {
                    lane.Waiters.RemoveFirst();
                    wNode.Value.Node = null;
                    waiters ??= [];
                    waiters.Add(wNode.Value);
                }

                if (lane.IsEmpty)
                {
                    emptyLanes ??= [];
                    emptyLanes.Add(lk);
                }
            }

            if (emptyLanes is not null)
            {
                for (var i = 0; i < emptyLanes.Count; i++)
                {
                    group.KeyLanes.Remove(emptyLanes[i]);
                }
            }
        }

        CleanupGroupIfEmptyLocked(group);
    }

    private void DetachIdleSlotLocked(InstanceSlot slot, AppInstanceStopReason reason, ref List<StopWork>? toStop)
    {
        var group = slot.Group;
        RemoveFromIdleListsLocked(slot);
        var claimed = slot.TryClaimStop();
        var instance = slot.Instance;
        slot.Instance = null;
        slot.State = InstanceSlotState.Stopping;
        var bytesToRelease = DetachBudgetAccountLocked(group, slot);

        group.ActiveSlots.Remove(slot);
        group.LiveCount = Math.Max(0, group.LiveCount - 1);
        group.Metrics.OnIdleRemoved();
        group.Metrics.OnInstanceRemoved();
        group.Metrics.RecordEviction(AppInstanceReasonFormatting.ToEviction(reason));

        if (slot.LaneKey is { } lk && group.KeyLanes.TryGetValue(lk, out var lane))
        {
            if (ReferenceEquals(lane.Slot, slot))
            {
                lane.Slot = null;
            }

            if (lane.IsEmpty)
            {
                group.KeyLanes.Remove(lk);
            }
        }

        CleanupGroupIfEmptyLocked(group);

        if (claimed)
        {
            toStop ??= [];
            toStop.Add(new StopWork(slot, instance, reason, slot.Started, bytesToRelease, group.ReleaseModuleOwner));
        }
    }

    private void DetachStandbySlotLocked(InstanceSlot slot, ref List<StopWork>? toStop)
    {
        var group = slot.Group;
        RemoveStandbyFromListsLocked(slot);
        var claimed = slot.TryClaimStop();
        var instance = slot.Instance;
        slot.Instance = null;
        slot.State = InstanceSlotState.Stopping;
        var bytesToRelease = DetachBudgetAccountLocked(group, slot);

        group.ActiveSlots.Remove(slot);
        group.LiveCount = Math.Max(0, group.LiveCount - 1);
        group.Metrics.OnStandbyRemoved();
        CleanupGroupIfEmptyLocked(group);

        if (claimed)
        {
            toStop ??= [];
            toStop.Add(new StopWork(slot, instance, AppInstanceStopReason.Evicted, RunOnStop: false, bytesToRelease, group.ReleaseModuleOwner));
        }
    }
}
