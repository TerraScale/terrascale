using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager
{
    private static void WakeCapacityWaiter(AppInstanceGroup group)
    {
        if (group.CapacityWaiters.First is { } node)
        {
            group.CapacityWaiters.RemoveFirst();
            node.Value.Node = null;
            node.Value.TryComplete(new WaiterRetry());
        }
    }

    private void AddToIdleListsLocked(AppInstanceGroup group, InstanceSlot slot)
    {
        WakeCapacityWaiter(group);
        _globalIdleLru.AddFirst(slot.GlobalIdleNode ??= new LinkedListNode<InstanceSlot>(slot));
        group.IdleLru.AddFirst(slot.GroupIdleNode ??= new LinkedListNode<InstanceSlot>(slot));
        GetOrCreateAppAccountLocked(group.Source.Key).IdleLru.AddFirst(slot.AppIdleNode ??= new LinkedListNode<InstanceSlot>(slot));
        GetOrCreateProjectAccountLocked(group.Source.Key.ProjectId).IdleLru.AddFirst(slot.ProjectIdleNode ??= new LinkedListNode<InstanceSlot>(slot));

        if (slot.LaneKey is null)
        {
            if (slot.TenantId is { } tid)
            {
                if (!group.TenantBuckets.TryGetValue(tid, out var bucket))
                {
                    bucket = new LinkedList<InstanceSlot>();
                    group.TenantBuckets.Add(tid, bucket);
                }

                bucket.AddLast(slot.BucketNode ??= new LinkedListNode<InstanceSlot>(slot));
            }
            else
            {
                group.UnkeyedIdle.AddLast(slot.BucketNode ??= new LinkedListNode<InstanceSlot>(slot));
            }
        }
    }

    private void RemoveFromIdleListsLocked(InstanceSlot slot)
    {
        var group = slot.Group;
        if (slot.GlobalIdleNode is { } gNode)
        {
            _globalIdleLru.Remove(gNode);
        }

        if (slot.GroupIdleNode is { } grpNode)
        {
            group.IdleLru.Remove(grpNode);
        }

        if (slot.AppIdleNode is { } appNode && _appAccounts.TryGetValue(group.Source.Key, out var appAcc))
        {
            appAcc.IdleLru.Remove(appNode);
        }

        if (slot.ProjectIdleNode is { } projNode && _projectAccounts.TryGetValue(group.Source.Key.ProjectId, out var projAcc))
        {
            projAcc.IdleLru.Remove(projNode);
        }

        if (slot.BucketNode is { } bNode)
        {
            if (slot.TenantId is { } tid)
            {
                if (group.TenantBuckets.TryGetValue(tid, out var bucket))
                {
                    bucket.Remove(bNode);
                    if (bucket.Count == 0)
                    {
                        group.TenantBuckets.Remove(tid);
                    }
                }
            }
            else
            {
                group.UnkeyedIdle.Remove(bNode);
            }
        }
    }

    private void AddStandbyToListsLocked(AppInstanceGroup group, InstanceSlot slot)
    {
        WakeCapacityWaiter(group);
        _globalIdleLru.AddFirst(slot.GlobalIdleNode ??= new LinkedListNode<InstanceSlot>(slot));
        group.WarmStandby.AddFirst(slot.StandbyNode ??= new LinkedListNode<InstanceSlot>(slot));
        GetOrCreateAppAccountLocked(group.Source.Key).IdleLru.AddFirst(slot.AppIdleNode ??= new LinkedListNode<InstanceSlot>(slot));
        GetOrCreateProjectAccountLocked(group.Source.Key.ProjectId).IdleLru.AddFirst(slot.ProjectIdleNode ??= new LinkedListNode<InstanceSlot>(slot));
    }

    private void RemoveStandbyFromListsLocked(InstanceSlot slot)
    {
        var group = slot.Group;
        if (slot.GlobalIdleNode is { } gNode)
        {
            _globalIdleLru.Remove(gNode);
        }

        if (slot.StandbyNode is { } sNode)
        {
            group.WarmStandby.Remove(sNode);
        }

        if (slot.AppIdleNode is { } appNode && _appAccounts.TryGetValue(group.Source.Key, out var appAcc))
        {
            appAcc.IdleLru.Remove(appNode);
        }

        if (slot.ProjectIdleNode is { } projNode && _projectAccounts.TryGetValue(group.Source.Key.ProjectId, out var projAcc))
        {
            projAcc.IdleLru.Remove(projNode);
        }
    }

    private static bool TryPopUnkeyedIdleLocked(AppInstanceGroup group, string? tenantId, out InstanceSlot slot)
    {
        if (tenantId is null)
        {
            if (group.UnkeyedIdle.Last is { } node)
            {
                slot = node.Value;
                return true;
            }
        }
        else if (group.TenantBuckets.TryGetValue(tenantId, out var bucket) && bucket.Last is { } tNode)
        {
            slot = tNode.Value;
            return true;
        }

        slot = null!;
        return false;
    }

    private static SlotWaiter? TryPopDirectHandoffWaiterLocked(AppInstanceGroup group, InstanceSlot slot)
    {
        if (slot.LaneKey is { } lk)
        {
            if (group.KeyLanes.TryGetValue(lk, out var lane) && lane.Waiters.First is { } node)
            {
                lane.Waiters.RemoveFirst();
                node.Value.Node = null;
                return node.Value;
            }

            return null;
        }

        var current = group.CapacityWaiters.First;
        while (current is not null)
        {
            var next = current.Next;
            if (string.Equals(current.Value.TenantId, slot.TenantId, StringComparison.Ordinal))
            {
                group.CapacityWaiters.Remove(current);
                current.Value.Node = null;
                return current.Value;
            }

            current = next;
        }

        return null;
    }

    private static void WakeAfterSlotGoneLocked(AppInstanceGroup group, InstanceSlot slot, ref List<SlotWaiter>? waiters)
    {
        if (slot.LaneKey is { } lk && group.KeyLanes.TryGetValue(lk, out var lane))
        {
            if (ReferenceEquals(lane.Slot, slot))
            {
                lane.Slot = null;
            }

            while (lane.Waiters.First is { } wNode)
            {
                lane.Waiters.RemoveFirst();
                wNode.Value.Node = null;
                waiters ??= [];
                waiters.Add(wNode.Value);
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
            waiters ??= [];
            waiters.Add(capNode.Value);
        }
    }

    private long DetachBudgetAccountLocked(AppInstanceGroup group, InstanceSlot slot)
    {
        var charged = slot.ChargedBytes;
        if (charged <= 0)
        {
            return 0;
        }

        slot.ChargedBytes = 0;
        if (_appAccounts.TryGetValue(group.Source.Key, out var appAcc))
        {
            appAcc.ChargedBytes = Math.Max(0, appAcc.ChargedBytes - charged);
        }

        if (_projectAccounts.TryGetValue(group.Source.Key.ProjectId, out var projAcc))
        {
            projAcc.ChargedBytes = Math.Max(0, projAcc.ChargedBytes - charged);
        }

        group.AdjustBudgetMetrics(-charged);
        slot.ReportLinearMemory(0);
        return charged;
    }

    private AppInstanceGroup GetOrCreateGroupLocked(
        AppModuleSource source,
        IAppModule module,
        long estimatedBytes,
        Func<bool>? tryAcquireModuleOwner,
        Action? releaseModuleOwner)
    {
        var key = new AppInstanceGroupKey(
            source.Key,
            source.Version,
            module,
            source.Manifest.EffectiveInstances,
            source.Manifest.Tenancy?.Required == true);

        if (_groups.TryGetValue(key, out var existing) && !existing.IsDraining)
        {
            return existing;
        }

        var metrics = GetOrCreateMetricsLocked(source.Key);
        var group = new AppInstanceGroup(key, source, module, metrics, estimatedBytes, tryAcquireModuleOwner, releaseModuleOwner);
        _groups[key] = group;

        if (!_groupsByApp.TryGetValue(source.Key, out var list))
        {
            list = [];
            _groupsByApp.Add(source.Key, list);
        }

        list.Add(group);
        return group;
    }

    private void CleanupGroupIfEmptyLocked(AppInstanceGroup group)
    {
        if (!group.IsDraining || !group.IsEmpty)
        {
            return;
        }

        if (_groups.TryGetValue(group.Key, out var current) && ReferenceEquals(current, group))
        {
            _groups.Remove(group.Key);
        }

        if (_groupsByApp.TryGetValue(group.Source.Key, out var list))
        {
            list.Remove(group);
            if (list.Count == 0)
            {
                _groupsByApp.Remove(group.Source.Key);
            }
        }
    }

    private AppInstanceMetrics GetOrCreateMetricsLocked(AppKey key)
    {
        if (!_metricsByApp.TryGetValue(key, out var metrics))
        {
            metrics = new AppInstanceMetrics(key);
            _metricsByApp.Add(key, metrics);
        }

        return metrics;
    }

    private AppBudgetAccount GetOrCreateAppAccountLocked(AppKey key)
    {
        if (!_appAccounts.TryGetValue(key, out var account))
        {
            account = new AppBudgetAccount(key);
            _appAccounts.Add(key, account);
        }

        return account;
    }

    private ProjectBudgetAccount GetOrCreateProjectAccountLocked(string projectId)
    {
        if (!_projectAccounts.TryGetValue(projectId, out var account))
        {
            account = new ProjectBudgetAccount(projectId);
            _projectAccounts.Add(projectId, account);
        }

        return account;
    }

    private async ValueTask<WaiterOutcome> AwaitWaiterAsync(SlotWaiter waiter, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var delay = timeout > MaxTimerDelay ? MaxTimerDelay : timeout;
        using var timer = _time.CreateTimer(
            static state =>
            {
                var (mgr, w) = ((AppInstanceManager, SlotWaiter))state!;
                if (mgr.RemoveWaiter(w))
                {
                    w.TryComplete(new WaiterRejected(TimeoutError()));
                }
            },
            (this, waiter),
            delay,
            Timeout.InfiniteTimeSpan);
        using var reg = cancellationToken.UnsafeRegister(
            static (state, token) =>
            {
                var (mgr, w) = ((AppInstanceManager, SlotWaiter))state!;
                if (mgr.RemoveWaiter(w))
                {
                    w.TryCancel(token);
                }
            },
            (this, waiter));

        return await waiter.Task.ConfigureAwait(false);
    }

    private bool RemoveWaiter(SlotWaiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node is null)
            {
                return false;
            }

            if (waiter.Lane is { } lane)
            {
                lane.Waiters.Remove(waiter.Node);
                waiter.Node = null;
                if (lane.IsEmpty)
                {
                    waiter.Group.KeyLanes.Remove(lane.Key);
                }
            }
            else
            {
                waiter.Group.CapacityWaiters.Remove(waiter.Node);
                waiter.Node = null;
            }

            CleanupGroupIfEmptyLocked(waiter.Group);
            return true;
        }
    }

    private AppManagedInstanceLease BuildLeaseForHit(InstanceSlot slot)
    {
        slot.Calls++;
        var meta = new AppInstanceMetadata(slot.Id, slot.Calls, slot.StartedAt, slot.GuestKey);
        return new AppManagedInstanceLease(this, slot, slot.Instance!, meta, wasHit: true, isFresh: false, metrics: slot.Group.Metrics);
    }

    private void DecrementActiveLeases()
    {
        if (Interlocked.Decrement(ref _activeLeases) != 0)
        {
            return;
        }

        TaskCompletionSource? toSignal = null;
        lock (_gate)
        {
            if (_shuttingDown != 0 && _activeLeases == 0 && _pendingStops.Count == 0)
            {
                toSignal = _allDrained;
            }
        }

        toSignal?.TrySetResult();
    }

    private DateTimeOffset ComputeExpiresAt(DateTimeOffset now, TimeSpan maxAge)
    {
        var spread = Math.Clamp(_options.MaxAgeSpreadRatio, 0.0, 0.5);
        var rand = _options.RandomDouble is { } custom ? Math.Clamp(custom(), 0.0, 1.0) : Random.Shared.NextDouble();
        var factor = 1.0 - (spread * rand);
        var seconds = Math.Max(1.0, maxAge.TotalSeconds * factor);
        return now + TimeSpan.FromSeconds(seconds);
    }

    private static bool NeedsWarmLocked(AppInstanceGroup group)
    {
        if (group.WarmTarget <= 0 || group.LiveCount >= group.MaxInstances)
        {
            return false;
        }

        var currentWarm = group.IsUnkeyedWarm
            ? group.IdleLru.Count + group.WarmingCount
            : group.WarmStandby.Count + group.WarmingCount;
        return currentWarm < group.WarmTarget;
    }

    private static bool IsSlotExpired(InstanceSlot slot, DateTimeOffset now) =>
        now >= slot.ExpiresAt || (now - slot.LastUsedAt >= slot.Group.IdleTimeout && !(slot.Group.IsUnkeyedWarm && slot.Group.IdleLru.Count <= slot.Group.WarmTarget));

    private readonly record struct InstanceMemory(long LinearBytes, long ChargedBytes);

    private static InstanceMemory ReadInstanceMemory(IAppInstance instance, long fallbackBytes)
    {
        if (instance is WasmtimeInstance { ReservedHeapBytes: > 0 } guest)
        {
            var linear = guest.LinearMemoryBytes;
            return new(linear, guest.ReservedHeapBytes + Math.Max(64L * 1024, linear));
        }

        if (instance is IWasmInstanceMemoryControl wasm && wasm.LinearMemoryBytes is > 0 and var bytes)
        {
            return new(bytes, bytes);
        }

        if (instance is IAppInstanceMemory mem)
        {
            var reported = mem.MemoryBytes;
            if (reported > 0)
            {
                return new(reported, reported);
            }
        }

        var fallback = Math.Max(64L * 1024, fallbackBytes);
        return new(fallback, fallback);
    }

    private static long ReadInstanceMemoryLimitBytes(IAppInstance instance, long fallbackLimitBytes)
    {
        if (instance is IWasmInstanceMemoryControl wasm && wasm.MemoryLimitBytes is > 0 and var bytes)
        {
            return bytes;
        }

        if (instance is IAppInstanceMemory mem)
        {
            var limit = mem.MemoryLimitBytes;
            if (limit > 0)
            {
                return limit;
            }
        }

        return fallbackLimitBytes;
    }

    private static void TryReleaseIdlePages(IAppInstance instance)
    {
        if (instance is IAppInstanceMemory mem)
        {
            try
            {
                _ = mem.TryReleaseUnusedPages();
            }
            catch (Exception)
            {
            }
        }
    }

    private static bool SafeHasExport(IAppInstance instance, string exportName)
    {
        try
        {
            return instance.HasExport(exportName);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void WakeWaitersRetry(List<SlotWaiter>? waiters)
    {
        if (waiters is null)
        {
            return;
        }

        for (var i = 0; i < waiters.Count; i++)
        {
            waiters[i].TryComplete(new WaiterRetry());
        }
    }

    private static void WakeWaitersError(List<SlotWaiter>? waiters, HostingError error)
    {
        if (waiters is null)
        {
            return;
        }

        for (var i = 0; i < waiters.Count; i++)
        {
            waiters[i].TryComplete(new WaiterRejected(error));
        }
    }

    private static HostingError TimeoutError() =>
        new(504, "app_timeout", "The application did not finish before the deadline.");
}
