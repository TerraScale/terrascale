using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager
{
    private void RunSweep()
    {
        if (Volatile.Read(ref _shuttingDown) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sweeping, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var now = _time.GetUtcNow();
            List<StopWork>? toStop = null;
            List<AppInstanceGroup>? groupsToWarm = null;
            List<IWasmInstanceMemoryControl>? idle = null;

            lock (_gate)
            {
                if (_shuttingDown != 0)
                {
                    return;
                }

                var node = _globalIdleLru.Last;
                while (node is not null)
                {
                    var prev = node.Previous;
                    var slot = node.Value;
                    var group = slot.Group;

                    if (slot.State == InstanceSlotState.Standby)
                    {
                        if (now >= slot.ExpiresAt)
                        {
                            DetachStandbySlotLocked(slot, ref toStop);
                        }
                    }
                    else if (slot.State == InstanceSlotState.Idle)
                    {
                        if (now >= slot.ExpiresAt)
                        {
                            DetachIdleSlotLocked(slot, AppInstanceStopReason.Age, ref toStop);
                        }
                        else if (now - slot.LastUsedAt >= group.IdleTimeout)
                        {
                            var keepWarm = group.IsUnkeyedWarm && !group.IsDraining && group.IdleLru.Count <= group.WarmTarget;
                            if (!keepWarm)
                            {
                                DetachIdleSlotLocked(slot, AppInstanceStopReason.Idle, ref toStop);
                            }
                        }
                    }

                    if (slot.Instance is IWasmInstanceMemoryControl memory && !slot.IdleHinted
                        && now - slot.LastUsedAt >= TimeSpan.FromSeconds(2))
                    {
                        slot.IdleHinted = true;
                        (idle ??= []).Add(memory);
                    }

                    node = prev;
                }

                foreach (var group in _groups.Values)
                {
                    if (group.Backoff.BackoffUntil != default && now >= group.Backoff.BackoffUntil)
                    {
                        group.Backoff.BackoffUntil = default;
                    }

                    if (!group.IsDraining
                        && group.WarmTarget > 0
                        && group.Backoff.BackoffUntil <= now
                        && NeedsWarmLocked(group))
                    {
                        groupsToWarm ??= [];
                        groupsToWarm.Add(group);
                    }
                }
            }

            DispatchStops(toStop);
            if (idle is not null)
            {
                foreach (var memory in idle)
                {
                    memory.HintIdle();
                }
            }

            if (groupsToWarm is not null && !_budget.IsUnderPressure())
            {
                for (var i = 0; i < groupsToWarm.Count; i++)
                {
                    TriggerBackgroundWarm(groupsToWarm[i]);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    private long ReclaimMemory(long neededBytes, bool aggressive)
    {
        List<StopWork>? toStop = null;
        long freed = 0;

        lock (_gate)
        {
            while (_globalIdleLru.Last is { } oldest && (aggressive || neededBytes <= 0 || freed < neededBytes))
            {
                var slot = oldest.Value;
                var slotBytes = slot.ChargedBytes;
                if (slot.State == InstanceSlotState.Standby)
                {
                    DetachStandbySlotLocked(slot, ref toStop);
                }
                else
                {
                    DetachIdleSlotLocked(slot, AppInstanceStopReason.Memory, ref toStop);
                }

                freed += slotBytes;
                if (!aggressive && neededBytes > 0 && freed >= neededBytes)
                {
                    break;
                }
            }
        }

        DispatchStops(toStop);
        return freed;
    }

    private bool TryReserveBudgetForSlot(AppInstanceGroup group, long bytes, out long reserved)
    {
        reserved = 0;
        if (bytes <= 0)
        {
            return true;
        }

        var appCap = ComputeShareCap(_options.MaxAppBudgetShare);
        var projectCap = ComputeShareCap(_options.MaxProjectBudgetShare);
        List<StopWork>? evicted = null;
        var shareDenied = false;

        lock (_gate)
        {
            var appAcc = GetOrCreateAppAccountLocked(group.Source.Key);
            var projAcc = GetOrCreateProjectAccountLocked(group.Source.Key.ProjectId);

            while (appAcc.ChargedBytes + bytes > appCap && appAcc.IdleLru.Last is { } appVictim)
            {
                DetachEvictedForBudgetLocked(appVictim.Value, ref evicted);
            }

            if (appAcc.ChargedBytes + bytes > appCap)
            {
                shareDenied = true;
            }
            else
            {
                while (projAcc.ChargedBytes + bytes > projectCap && projAcc.IdleLru.Last is { } projVictim)
                {
                    DetachEvictedForBudgetLocked(projVictim.Value, ref evicted);
                }

                if (projAcc.ChargedBytes + bytes > projectCap)
                {
                    shareDenied = true;
                }
            }
        }

        DispatchStops(evicted);
        if (shareDenied)
        {
            return false;
        }

        if (!_budget.TryReserve(group.Source.Key, bytes, allowReclaim: false))
        {
            List<StopWork>? globalEvicted = null;
            long globalFreed = 0;
            lock (_gate)
            {
                while (globalFreed < bytes && _globalIdleLru.Last is { } victim)
                {
                    globalFreed += DetachEvictedForBudgetLocked(victim.Value, ref globalEvicted);
                }
            }

            DispatchStops(globalEvicted);

            if (!_budget.TryReserve(group.Source.Key, bytes, allowReclaim: true))
            {
                return false;
            }
        }

        var rolledBack = false;
        lock (_gate)
        {
            var appAcc = GetOrCreateAppAccountLocked(group.Source.Key);
            var projAcc = GetOrCreateProjectAccountLocked(group.Source.Key.ProjectId);
            if (appAcc.ChargedBytes + bytes > appCap || projAcc.ChargedBytes + bytes > projectCap)
            {
                rolledBack = true;
            }
            else
            {
                appAcc.ChargedBytes += bytes;
                projAcc.ChargedBytes += bytes;
                group.Metrics.AdjustMemoryBytes(bytes);
            }
        }

        if (rolledBack)
        {
            _budget.Release(group.Source.Key, bytes);
            return false;
        }

        reserved = bytes;
        return true;
    }

    private void ReleaseBudgetBytes(AppInstanceGroup group, long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_appAccounts.TryGetValue(group.Source.Key, out var appAcc))
            {
                appAcc.ChargedBytes = Math.Max(0, appAcc.ChargedBytes - bytes);
            }

            if (_projectAccounts.TryGetValue(group.Source.Key.ProjectId, out var projAcc))
            {
                projAcc.ChargedBytes = Math.Max(0, projAcc.ChargedBytes - bytes);
            }

            group.Metrics.AdjustMemoryBytes(-bytes);
        }

        _budget.Release(group.Source.Key, bytes);
    }

    private long ComputeShareCap(double share)
    {
        var clamped = Math.Clamp(share, 0.05, 1.0);
        return Math.Max(64L * 1024, (long)(_budget.CacheBudgetBytes * clamped));
    }

    private long DetachEvictedForBudgetLocked(InstanceSlot victim, ref List<StopWork>? evicted)
    {
        var freed = victim.ChargedBytes;
        if (victim.State == InstanceSlotState.Standby)
        {
            DetachStandbySlotLocked(victim, ref evicted);
        }
        else
        {
            DetachIdleSlotLocked(victim, AppInstanceStopReason.Memory, ref evicted);
        }

        return freed;
    }
}
