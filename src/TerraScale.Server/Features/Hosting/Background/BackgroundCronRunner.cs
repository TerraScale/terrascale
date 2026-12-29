using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Queues;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed partial class BackgroundCronRunner(
    BackgroundAppRegistry registry,
    IBackgroundCluster cluster,
    IBackgroundInvoker invoker,
    BackgroundScheduler scheduler,
    AppTickStore tickStore,
    DocumentEngine engine,
    HostingDatabase database,
    TimeProvider time,
    BackgroundOptions options,
    ILogger logger,
    IBackgroundTenancy? tenancy = null,
    IBackgroundReleaseResolver? releaseResolver = null)
{
    private sealed class CronEntry(
        BackgroundAppSnapshot app,
        AppCronBinding binding,
        CronSchedule schedule,
        long version)
    {
        public BackgroundAppSnapshot App { get; } = app;
        public AppCronBinding Binding { get; } = binding;
        public CronSchedule Schedule { get; } = schedule;
        public long Version { get; } = version;
        public volatile bool Active = true;
        public DateTimeOffset? NextDue;
        public DateTimeOffset? LastAttemptedSlot;
        public volatile bool InFlight;
    }

    private sealed record TenantCronTask(
        CronEntry Entry,
        DateTimeOffset Slot,
        AppTenant Tenant,
        AppTenancyBinding Tenancy,
        DateTimeOffset RunAt);

    private readonly Lock _gate = new();
    private readonly Dictionary<(string AppId, string CronName), CronEntry> _entries = new();
    private readonly PriorityQueue<CronEntry, DateTimeOffset> _heap = new();
    private readonly PriorityQueue<TenantCronTask, DateTimeOffset> _tenantHeap = new();
    private readonly BackgroundWakeSignal _wake = new();
    private long _entryVersion;
    private DateTimeOffset _lastObservedUtc;
    private DateTimeOffset _nextRecoveryUtc;
    private DateTimeOffset _nextCleanupUtc;
    private long _evaluations;
    private long _tenantDispatched;

    public long Evaluations => Interlocked.Read(ref _evaluations);

    public long TenantDispatched => Interlocked.Read(ref _tenantDispatched);

    public int PendingTenantTaskCount
    {
        get
        {
            lock (_gate)
            {
                return _tenantHeap.Count;
            }
        }
    }

    public int TrackedCronCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public void OnAppChanged(AppKey key, BackgroundAppSnapshot? previous, BackgroundAppSnapshot? current)
    {
        var now = time.GetUtcNow();
        var changed = false;

        lock (_gate)
        {
            var newCrons = new Dictionary<string, AppCronBinding>(StringComparer.Ordinal);
            if (current is not null)
            {
                for (var i = 0; i < current.Manifest.Crons.Count; i++)
                {
                    var binding = current.Manifest.Crons[i];
                    newCrons[binding.Name] = binding;
                }
            }

            if (previous is not null)
            {
                for (var i = 0; i < previous.Manifest.Crons.Count; i++)
                {
                    var name = previous.Manifest.Crons[i].Name;
                    if (!newCrons.ContainsKey(name) && _entries.Remove((key.Id, name), out var removed))
                    {
                        removed.Active = false;
                        changed = true;
                    }
                }
            }
            else if (current is null)
            {
                var toRemove = new List<(string, string)>();
                foreach (var entryKey in _entries.Keys)
                {
                    if (string.Equals(entryKey.AppId, key.Id, StringComparison.Ordinal))
                    {
                        toRemove.Add(entryKey);
                    }
                }

                for (var i = 0; i < toRemove.Count; i++)
                {
                    if (_entries.Remove(toRemove[i], out var removed))
                    {
                        removed.Active = false;
                        changed = true;
                    }
                }
            }

            if (current is not null)
            {
                for (var i = 0; i < current.Manifest.Crons.Count; i++)
                {
                    var binding = current.Manifest.Crons[i];
                    var entryKey = (key.Id, binding.Name);
                    if (_entries.TryGetValue(entryKey, out var existing)
                        && string.Equals(existing.Binding.Schedule, binding.Schedule, StringComparison.Ordinal)
                        && string.Equals(existing.Binding.Timezone, binding.Timezone, StringComparison.Ordinal)
                        && string.Equals(existing.Binding.Export, binding.Export, StringComparison.Ordinal))
                    {
                        if (!string.Equals(existing.App.Version, current.Version, StringComparison.Ordinal))
                        {
                            existing.Active = false;
                            var updated = CreateEntryLocked(current, binding, existing.NextDue, existing.LastAttemptedSlot);
                            if (updated is not null)
                            {
                                _entries[entryKey] = updated;
                                changed = true;
                            }
                        }

                        continue;
                    }

                    if (existing is not null)
                    {
                        existing.Active = false;
                    }

                    var parsed = CronSchedule.Parse(binding.Schedule, binding.Timezone);
                    if (parsed is CronSchedule schedule)
                    {
                        var initialDue = ComputeInitialDue(schedule, now, options.MaxCronCatchUp);
                        var created = new CronEntry(current, binding, schedule, ++_entryVersion)
                        {
                            NextDue = initialDue,
                        };
                        _entries[entryKey] = created;
                        if (initialDue is { } due)
                        {
                            _heap.Enqueue(created, due);
                        }

                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            Signal();
        }
    }

    public void Signal() => _wake.Signal();

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var startNow = time.GetUtcNow();
        lock (_gate)
        {
            _lastObservedUtc = startNow;
            _nextRecoveryUtc = startNow + options.LeaseDuration;
            _nextCleanupUtc = startNow + options.TickCleanupInterval;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = time.GetUtcNow();
                DetectClockJump(now);
                await ProcessDueAsync(now, stoppingToken).ConfigureAwait(false);
                await ProcessDueTenantTasksAsync(time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
                await MaybeRecoverExpiredAsync(now, stoppingToken).ConfigureAwait(false);
                await MaybeCleanupAsync(now, stoppingToken).ConfigureAwait(false);

                var wait = ComputeNextWait(time.GetUtcNow());
                if (wait is null)
                {
                    await _wake.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                else if (wait.Value > TimeSpan.Zero)
                {
                    await _wake.WaitAsync(wait.Value, time, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public static TimeSpan ComputeTenantSpreadOffset(
        string appId,
        string cronName,
        string tenantId,
        DateTimeOffset slot,
        TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var hash = BackgroundOwnership.Score($"{appId}\n{cronName}\n{slot.ToUnixTimeMilliseconds()}", tenantId);
        var windowMs = Math.Max(1L, (long)window.TotalMilliseconds);
        return TimeSpan.FromMilliseconds((long)(hash % (ulong)windowMs));
    }

    public static DateTimeOffset? LatestDueSlot(CronSchedule schedule, DateTimeOffset now, TimeSpan maxCatchUp)
    {
        var floor = now - maxCatchUp;
        var cursor = floor - TimeSpan.FromMilliseconds(1);
        DateTimeOffset? latest = null;
        for (var i = 0; i < 4096; i++)
        {
            var next = schedule.Next(cursor);
            if (next is null || next.Value > now)
            {
                break;
            }

            latest = next.Value;
            cursor = next.Value;
        }

        return latest;
    }

    private CronEntry? CreateEntryLocked(
        BackgroundAppSnapshot app,
        AppCronBinding binding,
        DateTimeOffset? nextDue,
        DateTimeOffset? lastAttemptedSlot)
    {
        if (CronSchedule.Parse(binding.Schedule, binding.Timezone) is not CronSchedule schedule)
        {
            return null;
        }

        var entry = new CronEntry(app, binding, schedule, ++_entryVersion)
        {
            NextDue = nextDue,
            LastAttemptedSlot = lastAttemptedSlot,
        };
        if (nextDue is { } due)
        {
            _heap.Enqueue(entry, due);
        }

        return entry;
    }

    private static DateTimeOffset? ComputeInitialDue(CronSchedule schedule, DateTimeOffset now, TimeSpan maxCatchUp)
    {
        var missed = LatestDueSlot(schedule, now, maxCatchUp);
        return missed ?? schedule.Next(now);
    }

    private void DetectClockJump(DateTimeOffset now)
    {
        lock (_gate)
        {
            var prev = _lastObservedUtc;
            _lastObservedUtc = now;
            if (prev == default)
            {
                return;
            }

            var backward = now < prev;
            var largeForward = now - prev > options.MaxCronCatchUp;
            if (!backward && !largeForward)
            {
                return;
            }

            if (backward)
            {
                _nextRecoveryUtc = now + options.LeaseDuration;
                _nextCleanupUtc = now + options.TickCleanupInterval;
            }

            _heap.Clear();
            foreach (var entry in _entries.Values)
            {
                if (!entry.Active)
                {
                    continue;
                }

                var latest = LatestDueSlot(entry.Schedule, now, options.MaxCronCatchUp);
                var due = latest is { } slot && (entry.LastAttemptedSlot is null || slot > entry.LastAttemptedSlot.Value)
                    ? slot
                    : entry.Schedule.Next(now);
                entry.NextDue = due;
                if (due is { } next)
                {
                    _heap.Enqueue(entry, next);
                }
            }
        }
    }

    private TimeSpan? ComputeNextWait(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_entries.Count == 0 && _tenantHeap.Count == 0)
            {
                return null;
            }

            DateTimeOffset? earliest = null;
            while (_heap.TryPeek(out var head, out var dueAt))
            {
                if (!head.Active || head.NextDue != dueAt)
                {
                    _heap.Dequeue();
                    continue;
                }

                earliest = dueAt;
                break;
            }

            while (_tenantHeap.TryPeek(out var tenantHead, out var runAt))
            {
                if (!tenantHead.Entry.Active)
                {
                    _tenantHeap.Dequeue();
                    continue;
                }

                if (earliest is null || runAt < earliest.Value)
                {
                    earliest = runAt;
                }

                break;
            }

            if (earliest is null)
            {
                return options.MaxTimerWait;
            }

            var delay = earliest.Value - now;
            if (delay <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return delay < options.MaxTimerWait ? delay : options.MaxTimerWait;
        }
    }

    private async ValueTask ProcessDueAsync(DateTimeOffset now, CancellationToken stoppingToken)
    {
        List<(CronEntry Entry, DateTimeOffset DueAt)>? due = null;

        lock (_gate)
        {
            while (_heap.TryPeek(out var entry, out var dueAt) && dueAt <= now)
            {
                _heap.Dequeue();
                if (!entry.Active || entry.NextDue != dueAt)
                {
                    continue;
                }

                Interlocked.Increment(ref _evaluations);
                var targetSlot = LatestDueSlot(entry.Schedule, now, options.MaxCronCatchUp);
                var nextAfter = entry.Schedule.Next(now);
                entry.NextDue = nextAfter;
                if (nextAfter is { } next)
                {
                    _heap.Enqueue(entry, next);
                }

                if (targetSlot is not { } slot)
                {
                    continue;
                }

                if (entry.LastAttemptedSlot is { } last && slot <= last)
                {
                    continue;
                }

                if (entry.InFlight)
                {
                    continue;
                }

                if (registry.IsExportPaused(entry.App.Key.Id, entry.App.Version, entry.Binding.Export))
                {
                    continue;
                }

                entry.LastAttemptedSlot = slot;
                due ??= [];
                due.Add((entry, slot));
            }
        }

        if (due is null)
        {
            return;
        }

        for (var i = 0; i < due.Count; i++)
        {
            var (entry, slot) = due[i];
            if (!entry.Active)
            {
                continue;
            }

            var regions = await cluster.GetAppRegionsAsync(entry.App, stoppingToken).ConfigureAwait(false);
            var peers = cluster.GetPeers(options.TakeoverSilence);
            if (!BackgroundOwnership.IsOwner(entry.App.Key.Id, regions, cluster.SelfNode, cluster.SelfRegion, peers))
            {
                continue;
            }

            if (entry.App.Manifest.Tenancy is { Required: true } tenancyBinding)
            {
                await EnqueueTenantTasksAsync(entry, slot, tenancyBinding, stoppingToken).ConfigureAwait(false);
                continue;
            }

            var claim = await tickStore.ClaimAsync(
                entry.App.Key,
                entry.Binding.Name,
                slot,
                options.LeaseDuration,
                cluster.SelfNode,
                options.MaxCronAttempts,
                tenantId: null,
                cancellationToken: stoppingToken).ConfigureAwait(false);

            switch (claim)
            {
                case AppTickClaimed won:
                    entry.InFlight = true;
                    var capturedEntry = entry;
                    scheduler.TryEnqueue(
                        entry.App.Key.Id,
                        entry.App.Manifest.Limits.Concurrency,
                        ct => ExecuteTickAsync(capturedEntry, won.Tick, tenant: null, entry.App.Version, ct),
                        onDropped: () => capturedEntry.InFlight = false);
                    break;
                case AppTickAlreadyClaimed or AppTickExhausted:
                    break;
                case HostFailure failure:
                    LogTickClaimFailed(logger, entry.App.Key.Id, entry.Binding.Name, failure.Code);
                    break;
            }
        }
    }
}
