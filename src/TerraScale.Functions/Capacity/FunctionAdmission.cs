namespace TerraScale.Functions.Capacity;

public enum GuardLevel
{
    Normal,
    Halved,
    Stopped,
}

public sealed record AdmissionPolicy(int Slots, int BackgroundSlots, long MemoryBytes, PlanConcurrency Plans, GuardLevel Level)
{
    public int ProjectCap(FunctionPlan plan) => Math.Max(1, Math.Min(Plans.For(plan), Slots / 4));

    public long ProjectMemoryShare => MemoryBytes / 4;
}

public sealed record AdmissionSnapshot(
    bool Started,
    int Running,
    int RunningBackground,
    int WaitingInteractive,
    int WaitingBackground,
    int ActiveProjects,
    long ChargedBytes,
    long Admitted,
    long BusyServerFull,
    long BusyProjectConcurrency,
    long BusyGuardStopped,
    long DeferredTotal,
    long StopRefused,
    long StopDeferred,
    double? QueueWaitP95Ms);

public sealed class FunctionAdmission : IFunctionAdmission
{
    public const long RunnerBaseBytes = 40L << 20;
    private const int WaitSamples = 4096;
    private static readonly TimeSpan WaitSampleAge = TimeSpan.FromMinutes(5);
    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private readonly Dictionary<string, ProjectState> projects = new(StringComparer.Ordinal);
    private readonly List<ProjectState> interactiveRing = [];
    private readonly List<ProjectState> backgroundRing = [];
    private readonly Queue<(long At, double Ms)> waits = new();
    private AdmissionPolicy? policy;
    private int interactiveCursor;
    private int backgroundCursor;
    private int running;
    private int runningBackground;
    private long charged;
    private long admitted;
    private long busyServerFull;
    private long busyProjectConcurrency;
    private long busyGuardStopped;
    private long deferred;
    private long stopRefused;
    private long stopDeferred;

    public FunctionAdmission(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        this.time = time;
    }

    public TimeSpan InteractiveWait { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan BackgroundWait { get; init; } = TimeSpan.FromSeconds(2);

    public long Grants => Interlocked.Read(ref admitted);

    public int Running
    {
        get
        {
            lock (gate)
            {
                return running;
            }
        }
    }

    public void Apply(AdmissionPolicy? next)
    {
        lock (gate)
        {
            if (next?.Level == GuardLevel.Stopped && policy?.Level != GuardLevel.Stopped)
            {
                stopRefused = 0;
                stopDeferred = 0;
            }

            policy = next;
            switch (next)
            {
                case null:
                    ResolveAllLocked(static waiter => new AdmissionUnavailable(AdmissionUnavailableReason.NotStarted, TimeSpan.FromSeconds(5)));
                    break;
                case { Level: GuardLevel.Stopped }:
                    ResolveAllLocked(static waiter => Stopped(waiter.Request.Lane));
                    break;
                default:
                    PumpLocked();
                    break;
            }
        }
    }

    public ValueTask<AdmissionOutcome> AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.ProjectId);
        ArgumentException.ThrowIfNullOrEmpty(request.InvocationId);
        ArgumentOutOfRangeException.ThrowIfNegative(request.MemoryBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var charge = request.MemoryBytes + RunnerBaseBytes;
        Waiter waiter;
        lock (gate)
        {
            if (policy is not { } current)
            {
                return ValueTask.FromResult<AdmissionOutcome>(new AdmissionUnavailable(AdmissionUnavailableReason.NotStarted, TimeSpan.FromSeconds(5)));
            }

            if (current.Level == GuardLevel.Stopped)
            {
                CountLocked(Stopped(request.Lane));
                return ValueTask.FromResult(Stopped(request.Lane));
            }

            var project = ProjectLocked(request.ProjectId);
            var queue = request.Lane == AdmissionLane.Interactive ? project.Interactive.Count : project.Background.Count;
            if (queue == 0 && CanRunLocked(current, project, request, charge))
            {
                return ValueTask.FromResult<AdmissionOutcome>(GrantLocked(project, request, charge, TimeSpan.Zero));
            }

            waiter = new Waiter(this, request, charge, time.GetTimestamp(), request.EnqueuedAt ?? time.GetUtcNow());
            EnqueueLocked(project, waiter);
        }

        return WaitAsync(waiter, cancellationToken);
    }

    public AdmissionSnapshot Snapshot()
    {
        lock (gate)
        {
            TrimWaitsLocked();
            double? p95 = null;
            if (waits.Count > 0)
            {
                var sorted = waits.Select(static sample => sample.Ms).Order().ToArray();
                p95 = Math.Round(sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1], 1);
            }

            return new AdmissionSnapshot(
                policy is not null,
                running,
                runningBackground,
                projects.Values.Sum(static project => project.Interactive.Count),
                projects.Values.Sum(static project => project.Background.Count),
                projects.Values.Count(static project => project.Running > 0),
                charged,
                admitted,
                busyServerFull,
                busyProjectConcurrency,
                busyGuardStopped,
                deferred,
                stopRefused,
                stopDeferred,
                p95);
        }
    }

    private async ValueTask<AdmissionOutcome> WaitAsync(Waiter waiter, CancellationToken cancellationToken)
    {
        var wait = waiter.Request.Lane == AdmissionLane.Interactive ? InteractiveWait : BackgroundWait;
        using var timer = time.CreateTimer(static state => ((Waiter)state!).Owner.Expire((Waiter)state), waiter, wait, Timeout.InfiniteTimeSpan);
        await using var registration = cancellationToken.Register(static state => ((Waiter)state!).Owner.Cancel((Waiter)state), waiter);
        return await waiter.Completion.Task.ConfigureAwait(false);
    }

    private void Expire(Waiter waiter)
    {
        lock (gate)
        {
            if (waiter.Done)
            {
                return;
            }

            var project = ProjectLocked(waiter.Request.ProjectId);
            var outcome = TimedOutLocked(project, waiter);
            RemoveLocked(project, waiter);
            CountLocked(outcome);
            Finish(waiter, outcome);
        }
    }

    private void Cancel(Waiter waiter)
    {
        lock (gate)
        {
            if (waiter.Done)
            {
                return;
            }

            if (projects.TryGetValue(waiter.Request.ProjectId, out var project))
            {
                RemoveLocked(project, waiter);
            }

            waiter.Done = true;
            _ = waiter.Completion.TrySetCanceled();
            PumpLocked();
        }
    }

    private void Release(AdmissionTicket ticket)
    {
        lock (gate)
        {
            running--;
            charged -= ticket.ChargedBytes;
            if (ticket.Lane == AdmissionLane.Background)
            {
                runningBackground--;
            }

            if (projects.TryGetValue(ticket.ProjectId, out var project))
            {
                project.Running--;
                project.Charged -= ticket.ChargedBytes;
                ForgetIfIdleLocked(project);
            }

            PumpLocked();
        }
    }

    private AdmissionOutcome TimedOutLocked(ProjectState project, Waiter waiter)
    {
        var current = policy;
        var blocked = current is not null && ProjectBlockedLocked(current, project, waiter.Request.Plan, waiter.Charge);
        if (waiter.Request.Lane == AdmissionLane.Interactive)
        {
            var position = PositionLocked(project, waiter);
            return blocked
                ? new AdmissionBusy(AdmissionBusyReason.ProjectConcurrency, TimeSpan.FromSeconds(1), position)
                : new AdmissionBusy(AdmissionBusyReason.ServerFull, TimeSpan.FromSeconds(Math.Clamp((position + Math.Max(1, current?.Slots ?? 1) - 1) / Math.Max(1, current?.Slots ?? 1), 1, 30)), position);
        }

        return current?.Level == GuardLevel.Halved
            ? new AdmissionDeferred(AdmissionDeferredReason.GuardHalved, TimeSpan.FromSeconds(10))
            : blocked
                ? new AdmissionDeferred(AdmissionDeferredReason.ProjectConcurrency, TimeSpan.FromSeconds(2))
                : new AdmissionDeferred(AdmissionDeferredReason.ServerFull, TimeSpan.FromSeconds(5));
    }

    private int PositionLocked(ProjectState project, Waiter waiter)
    {
        var index = 0;
        foreach (var queued in project.Interactive)
        {
            if (ReferenceEquals(queued, waiter))
            {
                break;
            }

            index++;
        }

        var ahead = interactiveRing.Where(other => !ReferenceEquals(other, project)).Sum(other => Math.Min(other.Interactive.Count, index + 1));
        return ahead + index + 1;
    }

    private void PumpLocked()
    {
        if (policy is not { Level: not GuardLevel.Stopped } current)
        {
            return;
        }

        while (running < current.Slots)
        {
            var waiter = NextLocked(current, interactiveRing, ref interactiveCursor, AdmissionLane.Interactive)
                ?? (runningBackground < current.BackgroundSlots ? NextLocked(current, backgroundRing, ref backgroundCursor, AdmissionLane.Background) : null);
            if (waiter is null)
            {
                return;
            }

            var project = projects[waiter.Request.ProjectId];
            var ticket = GrantLocked(project, waiter.Request, waiter.Charge, time.GetElapsedTime(waiter.EnqueuedTimestamp));
            RemoveLocked(project, waiter);
            Finish(waiter, ticket);
        }
    }

    private Waiter? NextLocked(AdmissionPolicy current, List<ProjectState> ring, ref int cursor, AdmissionLane lane)
    {
        for (var step = 0; step < ring.Count; step++)
        {
            var index = (cursor + step) % ring.Count;
            var project = ring[index];
            var head = lane == AdmissionLane.Interactive ? project.Interactive.First?.Value : project.Background.First?.Value;
            if (head is not null && CanRunLocked(current, project, head.Request, head.Charge))
            {
                cursor = ring.Count > 1 ? (index + 1) % ring.Count : 0;
                return head;
            }
        }

        return null;
    }

    private bool CanRunLocked(AdmissionPolicy current, ProjectState project, AdmissionRequest request, long charge)
    {
        if (running >= current.Slots || (request.Lane == AdmissionLane.Background && runningBackground >= current.BackgroundSlots))
        {
            return false;
        }

        if (running > 0 && charged + charge > current.MemoryBytes)
        {
            return false;
        }

        if (ProjectBlockedLocked(current, project, request.Plan, charge))
        {
            return false;
        }

        return request.Lane == AdmissionLane.Interactive || !InteractiveWaitingForServerLocked(current);
    }

    private bool InteractiveWaitingForServerLocked(AdmissionPolicy current) =>
        interactiveRing.Any(project => project.Interactive.First?.Value is { } head && !ProjectBlockedLocked(current, project, head.Request.Plan, head.Charge));

    private static bool ProjectBlockedLocked(AdmissionPolicy current, ProjectState project, FunctionPlan plan, long charge) =>
        project.Running >= current.ProjectCap(plan) || (project.Running > 0 && project.Charged + charge > current.ProjectMemoryShare);

    private AdmissionTicket GrantLocked(ProjectState project, AdmissionRequest request, long charge, TimeSpan waited)
    {
        running++;
        charged += charge;
        project.Running++;
        project.Charged += charge;
        if (request.Lane == AdmissionLane.Background)
        {
            runningBackground++;
        }
        else
        {
            waits.Enqueue((time.GetTimestamp(), waited.TotalMilliseconds));
            TrimWaitsLocked();
        }

        _ = Interlocked.Increment(ref admitted);
        return new AdmissionTicket(request.InvocationId, request.ProjectId, request.Lane, charge, waited, Release);
    }

    private void TrimWaitsLocked()
    {
        while (waits.Count > 0 && (waits.Count > WaitSamples || time.GetElapsedTime(waits.Peek().At) > WaitSampleAge))
        {
            _ = waits.Dequeue();
        }
    }

    private ProjectState ProjectLocked(string projectId)
    {
        if (!projects.TryGetValue(projectId, out var project))
        {
            project = new ProjectState(projectId);
            projects[projectId] = project;
        }

        return project;
    }

    private void EnqueueLocked(ProjectState project, Waiter waiter)
    {
        if (waiter.Request.Lane == AdmissionLane.Interactive)
        {
            if (project.Interactive.Count == 0)
            {
                interactiveRing.Add(project);
            }

            waiter.Node = project.Interactive.AddLast(waiter);
            return;
        }

        if (project.Background.Count == 0)
        {
            backgroundRing.Add(project);
        }

        var after = project.Background.Last;
        while (after is not null && after.Value.Enqueued > waiter.Enqueued)
        {
            after = after.Previous;
        }

        waiter.Node = after is null ? project.Background.AddFirst(waiter) : project.Background.AddAfter(after, waiter);
    }

    private void RemoveLocked(ProjectState project, Waiter waiter)
    {
        if (waiter.Node is not { List: { } list } node)
        {
            return;
        }

        list.Remove(node);
        waiter.Node = null;
        if (list.Count == 0)
        {
            var ring = ReferenceEquals(list, project.Interactive) ? interactiveRing : backgroundRing;
            var index = ring.IndexOf(project);
            if (index >= 0)
            {
                ring.RemoveAt(index);
                if (ReferenceEquals(ring, interactiveRing))
                {
                    interactiveCursor = AdjustCursor(interactiveCursor, index, ring.Count);
                }
                else
                {
                    backgroundCursor = AdjustCursor(backgroundCursor, index, ring.Count);
                }
            }
        }

        ForgetIfIdleLocked(project);
    }

    private static int AdjustCursor(int cursor, int removed, int count) =>
        count == 0 ? 0 : (removed < cursor ? cursor - 1 : cursor) % count;

    private void ForgetIfIdleLocked(ProjectState project)
    {
        if (project.Running <= 0 && project.Interactive.Count == 0 && project.Background.Count == 0)
        {
            _ = projects.Remove(project.Id);
        }
    }

    private void ResolveAllLocked(Func<Waiter, AdmissionOutcome> outcome)
    {
        foreach (var project in projects.Values.ToArray())
        {
            foreach (var waiter in project.Interactive.Concat(project.Background).ToArray())
            {
                RemoveLocked(project, waiter);
                var result = outcome(waiter);
                CountLocked(result);
                Finish(waiter, result);
            }
        }
    }

    private void CountLocked(AdmissionOutcome outcome)
    {
        switch (outcome)
        {
            case AdmissionBusy { Reason: AdmissionBusyReason.ServerFull }:
                busyServerFull++;
                break;
            case AdmissionBusy { Reason: AdmissionBusyReason.ProjectConcurrency }:
                busyProjectConcurrency++;
                break;
            case AdmissionBusy { Reason: AdmissionBusyReason.GuardStopped }:
                busyGuardStopped++;
                stopRefused++;
                break;
            case AdmissionBusy:
                break;
            case AdmissionDeferred { Reason: AdmissionDeferredReason.GuardStopped }:
                stopDeferred++;
                deferred++;
                break;
            case AdmissionDeferred:
                deferred++;
                break;
            case AdmissionTicket or AdmissionUnavailable:
                break;
        }
    }

    private static AdmissionOutcome Stopped(AdmissionLane lane) => lane switch
    {
        AdmissionLane.Interactive => new AdmissionBusy(AdmissionBusyReason.GuardStopped, TimeSpan.FromSeconds(30), 0),
        AdmissionLane.Background => new AdmissionDeferred(AdmissionDeferredReason.GuardStopped, TimeSpan.FromSeconds(60)),
        _ => throw new ArgumentOutOfRangeException(nameof(lane)),
    };

    private static void Finish(Waiter waiter, AdmissionOutcome outcome)
    {
        waiter.Done = true;
        _ = waiter.Completion.TrySetResult(outcome);
    }

    private sealed class ProjectState(string id)
    {
        public string Id { get; } = id;

        public int Running { get; set; }

        public long Charged { get; set; }

        public LinkedList<Waiter> Interactive { get; } = new();

        public LinkedList<Waiter> Background { get; } = new();
    }

    private sealed class Waiter(FunctionAdmission owner, AdmissionRequest request, long charge, long enqueuedTimestamp, DateTimeOffset enqueued)
    {
        public AdmissionRequest Request { get; } = request;

        public long Charge { get; } = charge;

        public long EnqueuedTimestamp { get; } = enqueuedTimestamp;

        public DateTimeOffset Enqueued { get; } = enqueued;

        public TaskCompletionSource<AdmissionOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }

        public FunctionAdmission Owner { get; } = owner;

        public bool Done { get; set; }
    }
}
