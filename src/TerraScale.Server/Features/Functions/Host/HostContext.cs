using System.Collections.Concurrent;
using System.Text;

namespace TerraScale.Server.Features.Functions.Host;

public sealed class SharedInvocationBudget
{
    private int fetches;

    public SharedInvocationBudget(TimeSpan maxWallClock, TimeProvider time)
    {
        Deadline = time.GetUtcNow() + maxWallClock;
    }

    public DateTimeOffset Deadline { get; }

    public SemaphoreSlim FetchSlots { get; } = new(HostContext.MaxConcurrentFetches, HostContext.MaxConcurrentFetches);

    public bool TakeFetch() => Interlocked.Increment(ref fetches) <= HostContext.MaxFetches;
}

public sealed class HostContext(
    string projectId,
    string ownerId,
    string plan,
    FunctionRecord function,
    VersionRecord version,
    EnvironmentRecord environment,
    string invocationId,
    int callDepth,
    bool dryRun,
    SharedInvocationBudget? sharedBudget = null)
{
    public const int MaxCallDepth = 8;
    public const int MaxFetches = 50;
    public const int MaxConcurrentFetches = 10;
    public const int MaxTimeline = 200;

    private readonly ConcurrentQueue<TimelineEntry> timeline = new();
    private readonly ConcurrentDictionary<string, string> secretValues = new(StringComparer.Ordinal);
    private int timelineCount;
    private int mayHaveWritten;
    private long readUnits;
    private long writeUnits;
    private long egressBytes;
    private long egressRequests;
    private int fetches;
    private int fetchHappened;
    private int writesDiscarded;

    public string ProjectId { get; } = projectId;

    public string OwnerId { get; } = ownerId;

    public string Plan { get; } = plan;

    public FunctionRecord Function { get; } = function;

    public VersionRecord Version { get; } = version;

    public EnvironmentRecord Environment { get; } = environment;

    public string InvocationId { get; } = invocationId;

    public int CallDepth { get; } = callDepth;

    public bool DryRun { get; } = dryRun;

    public SharedInvocationBudget? SharedBudget { get; } = sharedBudget;

    public SemaphoreSlim FetchSlots { get; } = sharedBudget?.FetchSlots ?? new(MaxConcurrentFetches, MaxConcurrentFetches);

    public ConcurrentDictionary<string, HostTransaction> Transactions { get; } = new(StringComparer.Ordinal);

    public long ReadUnits => Interlocked.Read(ref readUnits);

    public long WriteUnits => Interlocked.Read(ref writeUnits);

    public long EgressBytes => Interlocked.Read(ref egressBytes);

    public long EgressRequests => Interlocked.Read(ref egressRequests);

    public bool MayHaveWritten => Volatile.Read(ref mayHaveWritten) == 1;

    public void WriteStarting() => Volatile.Write(ref mayHaveWritten, 1);

    public bool FetchHappened => Volatile.Read(ref fetchHappened) == 1;

    public bool WritesDiscarded => Volatile.Read(ref writesDiscarded) == 1;

    public IReadOnlyList<TimelineEntry> Timeline => [.. timeline];

    public void Read(long units) => Interlocked.Add(ref readUnits, Math.Max(1, units));

    public void Wrote(long units) => Interlocked.Add(ref writeUnits, Math.Max(1, units));

    public void Egress(long bytes) => Interlocked.Add(ref egressBytes, bytes);

    public void EgressBilled(long requests) => Interlocked.Add(ref egressRequests, requests);

    public bool TakeFetch()
    {
        Volatile.Write(ref fetchHappened, 1);
        return SharedBudget is { } shared
            ? shared.TakeFetch()
            : Interlocked.Increment(ref fetches) <= MaxFetches;
    }

    public void PropagateFrom(HostContext child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.MayHaveWritten)
        {
            Volatile.Write(ref mayHaveWritten, 1);
        }

        if (child.FetchHappened)
        {
            Volatile.Write(ref fetchHappened, 1);
        }

        if (child.WritesDiscarded)
        {
            Volatile.Write(ref writesDiscarded, 1);
        }

        _ = Interlocked.Add(ref readUnits, child.ReadUnits);
        _ = Interlocked.Add(ref writeUnits, child.WriteUnits);
        _ = Interlocked.Add(ref egressBytes, child.EgressBytes);
        _ = Interlocked.Add(ref egressRequests, child.EgressRequests);
    }

    public void Discarded() => Volatile.Write(ref writesDiscarded, 1);

    public void Trace(string capability, string target, string outcome, long startedAtMs, long durationMs)
    {
        if (Interlocked.Increment(ref timelineCount) <= MaxTimeline)
        {
            timeline.Enqueue(new TimelineEntry(capability, target, outcome, startedAtMs, durationMs));
        }
    }

    public string DatabaseFor(string logical) =>
        Environment.Databases.TryGetValue(logical, out var mapped) ? mapped : logical;

    public GrantRecord? Grant(string kind, string name) =>
        Function.Grants.FirstOrDefault(grant => grant.Kind == kind && string.Equals(grant.Name, name, StringComparison.Ordinal));

    public bool CanRead(string kind, string name) => Grant(kind, name) is not null;

    public bool CanWrite(string kind, string name) => Grant(kind, name) is { Access: "write" or "call" };

    public void Remember(string name, string value)
    {
        if (value.Length >= 4)
        {
            secretValues[name] = value;
        }
    }

    public string Redact(string text)
    {
        if (secretValues.IsEmpty || string.IsNullOrEmpty(text))
        {
            return text;
        }

        var builder = new StringBuilder(text);
        foreach (var (name, value) in secretValues.OrderByDescending(static pair => pair.Value.Length))
        {
            builder.Replace(value, $"[secret {name}]");
        }

        return builder.ToString();
    }
}
