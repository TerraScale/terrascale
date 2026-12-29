using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppInstanceManager
{
    private void TriggerBackgroundWarm(AppInstanceGroup group)
    {
        if (Volatile.Read(ref _shuttingDown) != 0 || _budget.IsUnderPressure())
        {
            return;
        }

        lock (_gate)
        {
            if (group.IsDraining || !NeedsWarmLocked(group))
            {
                return;
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static state => _ = state.mgr.WarmGroupAsync(state.grp, CancellationToken.None).AsTask(),
            (mgr: this, grp: group),
            preferLocal: false);
    }

    private async ValueTask WarmGroupAsync(AppInstanceGroup group, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _shuttingDown) == 0)
        {
            var warmStamp = Stopwatch.GetTimestamp();
            var isUnkeyed = false;
            var now = _time.GetUtcNow();

            lock (_gate)
            {
                if (_shuttingDown != 0 || group.IsDraining || group.Backoff.BackoffUntil > now || !NeedsWarmLocked(group))
                {
                    return;
                }

                isUnkeyed = group.IsUnkeyedWarm;
                Interlocked.Increment(ref _activeLeases);
                group.WarmingCount++;
                group.LiveCount++;
            }

            IAppInstance? instance = null;
            var reservedBytes = 0L;
            var ownsModule = false;
            var kept = false;
            var countFailure = false;

            try
            {
                if (!TryReserveBudgetForSlot(group, group.EstimatedInstanceBytes, out reservedBytes))
                {
                    return;
                }

                if (group.TryAcquireModuleOwner is not null && !group.TryAcquireModuleOwner())
                {
                    return;
                }

                ownsModule = group.ReleaseModuleOwner is not null;
                instance = group.Module.CreateInstance();

                var slot = new InstanceSlot(group, Guid.NewGuid().ToString("N"), tenant: null, guestKey: null, laneKey: null)
                {
                    Instance = instance,
                    StartedAt = _time.GetUtcNow(),
                    LastUsedAt = _time.GetUtcNow(),
                    ExpiresAt = ComputeExpiresAt(_time.GetUtcNow(), group.MaxAge),
                    ChargedBytes = reservedBytes,
                };

                if (isUnkeyed)
                {
                    if (instance.HasExport("on_start"))
                    {
                        var dummyInvocation = new AppInvocation(
                            group.Source.Key,
                            group.Source.Version,
                            group.Source.Manifest,
                            AppTrigger.Preflight,
                            user: null,
                            tenant: null,
                            deadline: _time.GetUtcNow() + _options.OnStartTimeout);

                        var err = RunOnStart(group, slot, instance, dummyInvocation, cancellationToken);
                        if (err is not null)
                        {
                            countFailure = true;
                            return;
                        }
                    }

                    slot.Started = true;
                    slot.State = InstanceSlotState.Idle;
                    slot.LastMemoryBytes = ReadInstanceMemoryBytes(instance, reservedBytes);
                }
                else
                {
                    slot.Started = false;
                    slot.State = InstanceSlotState.Standby;
                    slot.LastMemoryBytes = ReadInstanceMemoryBytes(instance, reservedBytes);
                }

                if (slot.LastMemoryBytes > reservedBytes)
                {
                    if (!TryReserveBudgetForSlot(group, slot.LastMemoryBytes - reservedBytes, out var extra))
                    {
                        return;
                    }

                    reservedBytes += extra;
                    slot.ChargedBytes = reservedBytes;
                }

                lock (_gate)
                {
                    if (_shuttingDown == 0 && !group.IsDraining && group.LiveCount <= group.MaxInstances)
                    {
                        group.ActiveSlots.Add(slot);
                        if (isUnkeyed)
                        {
                            AddToIdleListsLocked(group, slot);
                            group.Metrics.OnInstanceAdded(isStandby: false);
                            group.Metrics.OnIdleEntered();
                            group.Metrics.RecordStart((long)Stopwatch.GetElapsedTime(warmStamp).TotalMicroseconds);
                            group.Backoff.ConsecutiveFailures = 0;
                            group.Backoff.BackoffUntil = default;
                        }
                        else
                        {
                            AddStandbyToListsLocked(group, slot);
                            group.Metrics.OnInstanceAdded(isStandby: true);
                        }

                        kept = true;
                        instance = null;
                    }
                }
            }
            catch (Exception)
            {
                countFailure = true;
                return;
            }
            finally
            {
                lock (_gate)
                {
                    group.WarmingCount = Math.Max(0, group.WarmingCount - 1);
                    if (!kept)
                    {
                        group.LiveCount = Math.Max(0, group.LiveCount - 1);
                        WakeCapacityWaiter(group);
                        if (countFailure)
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
                }

                if (!kept)
                {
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

                    if (reservedBytes > 0)
                    {
                        ReleaseBudgetBytes(group, reservedBytes);
                    }

                    if (ownsModule)
                    {
                        group.ReleaseModuleOwner?.Invoke();
                    }
                }

                DecrementActiveLeases();
            }

            if (!kept)
            {
                return;
            }

            await Task.Yield();
        }
    }
}
