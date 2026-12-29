using System.Collections.Concurrent;
using TerraScale.Functions.Hosting;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Features.Functions;

public sealed record ProjectFunctionUsage(
    string ProjectId,
    string OwnerId,
    int ActiveCalls,
    long Invocations,
    long Errors,
    long LimitExceeded,
    long RejectedByLimit,
    long CpuMs,
    long EgressBytes,
    long Uploads,
    DateTimeOffset LastSeenAt);

public sealed record FunctionUsageReport(
    bool KillSwitchActive,
    int ActiveCalls,
    int TrackedProjects,
    IReadOnlyList<ProjectFunctionUsage> Projects);

public sealed class FunctionAbuseControl(
    FunctionsKillSwitch killSwitch,
    FeatureGateStore features,
    TimeProvider time) : BackgroundService
{
    public const int MaxTrackedProjects = 1000;
    public const int FreeUploadsPerMinute = 20;
    public const int PaidUploadsPerMinute = 60;
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, ActiveCall> active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProjectCounters> usage = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, UploadWindow> uploads = new(StringComparer.Ordinal);

    public bool IsKillSwitchActive => killSwitch.IsActive();

    public ActiveScope Enter(string invocationId, string ownerId, string projectId, string function, CancellationToken parentToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        var entry = new ActiveCall(invocationId, ownerId, projectId, function, time.GetUtcNow(), linked);
        active[invocationId] = entry;
        var counters = Counters(projectId, ownerId);
        counters.Enter(time.GetUtcNow());
        return new ActiveScope(this, entry);
    }

    public void RecordOutcome(string projectId, string ownerId, string status, long cpuMs, long egressBytes)
    {
        var counters = Counters(projectId, ownerId);
        counters.Record(status, cpuMs, egressBytes, time.GetUtcNow());
    }

    public void RecordLimitRejection(string projectId, string ownerId) =>
        Counters(projectId, ownerId).RecordRejected(time.GetUtcNow());

    public bool AllowUpload(string projectId, string ownerId, string plan)
    {
        var limit = FunctionBudgets.Paid(plan) ? PaidUploadsPerMinute : FreeUploadsPerMinute;
        var minute = time.GetUtcNow().ToUnixTimeSeconds() / 60;
        if (uploads.Count > MaxTrackedProjects)
        {
            foreach (var pair in uploads)
            {
                if (minute - pair.Value.LastMinute > 2)
                {
                    _ = uploads.TryRemove(pair.Key, out _);
                }
            }
        }

        var window = uploads.GetOrAdd(projectId, static _ => new UploadWindow());
        if (!window.Take(minute, limit))
        {
            Counters(projectId, ownerId).RecordRejected(time.GetUtcNow());
            return false;
        }

        Counters(projectId, ownerId).RecordUpload(time.GetUtcNow());
        return true;
    }

    public int CancelOwner(string ownerId)
    {
        var cancelled = 0;
        foreach (var entry in active.Values)
        {
            if (string.Equals(entry.OwnerId, ownerId, StringComparison.Ordinal))
            {
                entry.Cancel();
                cancelled++;
            }
        }

        return cancelled;
    }

    public int CancelAll()
    {
        var cancelled = 0;
        foreach (var entry in active.Values)
        {
            entry.Cancel();
            cancelled++;
        }

        return cancelled;
    }

    public FunctionUsageReport Report()
    {
        var items = usage.Values
            .Select(static counter => counter.Snapshot())
            .OrderByDescending(static item => item.ActiveCalls > 0 ? 1 : 0)
            .ThenByDescending(static item => item.CpuMs + (item.EgressBytes / 1024))
            .Take(50)
            .ToList();
        return new FunctionUsageReport(killSwitch.IsActive(), active.Count, usage.Count, items);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(WatchInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (active.IsEmpty)
                {
                    continue;
                }

                if (killSwitch.IsActive())
                {
                    _ = CancelAll();
                    continue;
                }

                var owners = active.Values.Select(static entry => entry.OwnerId).Distinct(StringComparer.Ordinal).ToList();
                foreach (var owner in owners)
                {
                    if (await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, owner, stoppingToken).ConfigureAwait(false) is PlatformFeatureDisabled)
                    {
                        _ = CancelOwner(owner);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private ProjectCounters Counters(string projectId, string ownerId)
    {
        if (usage.Count >= MaxTrackedProjects && !usage.ContainsKey(projectId))
        {
            var oldest = usage.Values
                .Where(static counter => counter.ActiveCalls == 0)
                .OrderBy(static counter => counter.LastSeenTicks)
                .Take(usage.Count - MaxTrackedProjects + 1)
                .ToList();
            foreach (var item in oldest)
            {
                _ = usage.TryRemove(item.ProjectId, out _);
            }
        }

        return usage.GetOrAdd(projectId, id => new ProjectCounters(id, ownerId, time.GetUtcNow()));
    }

    private void Leave(ActiveCall entry)
    {
        _ = active.TryRemove(entry.InvocationId, out _);
        if (usage.TryGetValue(entry.ProjectId, out var counter))
        {
            counter.Leave();
        }

        entry.Dispose();
    }

    public sealed class ActiveScope(FunctionAbuseControl owner, ActiveCall entry) : IDisposable
    {
        private int disposed;

        public CancellationToken Token => entry.Token;

        public bool StoppedByControl => entry.Cancelled;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                owner.Leave(entry);
            }
        }
    }

    public sealed class ActiveCall(string invocationId, string ownerId, string projectId, string function, DateTimeOffset startedAt, CancellationTokenSource cancellation) : IDisposable
    {
        private int cancelled;

        public string InvocationId { get; } = invocationId;

        public string OwnerId { get; } = ownerId;

        public string ProjectId { get; } = projectId;

        public string Function { get; } = function;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public CancellationToken Token => cancellation.Token;

        public bool Cancelled => Volatile.Read(ref cancelled) != 0;

        public void Cancel()
        {
            if (Interlocked.Exchange(ref cancelled, 1) == 0)
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void Dispose() => cancellation.Dispose();
    }

    private sealed class ProjectCounters(string projectId, string ownerId, DateTimeOffset now)
    {
        private int activeCalls;
        private long invocations;
        private long errors;
        private long limitExceeded;
        private long rejectedByLimit;
        private long cpuMs;
        private long egressBytes;
        private long uploads;
        private long lastSeenTicks = now.UtcTicks;

        public string ProjectId { get; } = projectId;

        public int ActiveCalls => Volatile.Read(ref activeCalls);

        public long LastSeenTicks => Interlocked.Read(ref lastSeenTicks);

        public void Enter(DateTimeOffset at)
        {
            _ = Interlocked.Increment(ref activeCalls);
            _ = Interlocked.Exchange(ref lastSeenTicks, at.UtcTicks);
        }

        public void Leave() => _ = Interlocked.Decrement(ref activeCalls);

        public void Record(string status, long cpu, long egress, DateTimeOffset at)
        {
            _ = Interlocked.Increment(ref invocations);
            if (status is "failed")
            {
                _ = Interlocked.Increment(ref errors);
            }
            else if (status is "limit_exceeded")
            {
                _ = Interlocked.Increment(ref limitExceeded);
            }

            if (cpu > 0)
            {
                _ = Interlocked.Add(ref cpuMs, cpu);
            }

            if (egress > 0)
            {
                _ = Interlocked.Add(ref egressBytes, egress);
            }

            _ = Interlocked.Exchange(ref lastSeenTicks, at.UtcTicks);
        }

        public void RecordRejected(DateTimeOffset at)
        {
            _ = Interlocked.Increment(ref rejectedByLimit);
            _ = Interlocked.Exchange(ref lastSeenTicks, at.UtcTicks);
        }

        public void RecordUpload(DateTimeOffset at)
        {
            _ = Interlocked.Increment(ref uploads);
            _ = Interlocked.Exchange(ref lastSeenTicks, at.UtcTicks);
        }

        public ProjectFunctionUsage Snapshot() => new(
            ProjectId,
            ownerId,
            Volatile.Read(ref activeCalls),
            Interlocked.Read(ref invocations),
            Interlocked.Read(ref errors),
            Interlocked.Read(ref limitExceeded),
            Interlocked.Read(ref rejectedByLimit),
            Interlocked.Read(ref cpuMs),
            Interlocked.Read(ref egressBytes),
            Interlocked.Read(ref uploads),
            new DateTimeOffset(Interlocked.Read(ref lastSeenTicks), TimeSpan.Zero));
    }

    private sealed class UploadWindow
    {
        private readonly Lock gate = new();
        private long minute;
        private int count;

        public long LastMinute => Interlocked.Read(ref minute);

        public bool Take(long nowMinute, int limit)
        {
            lock (gate)
            {
                if (nowMinute != minute)
                {
                    Interlocked.Exchange(ref minute, nowMinute);
                    count = 0;
                }

                if (count >= limit)
                {
                    return false;
                }

                count++;
                return true;
            }
        }
    }
}
