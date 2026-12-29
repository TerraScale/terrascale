using System.Text.Json.Serialization;

namespace TerraScale.Functions.Capacity;

public interface IFunctionAdmission
{
    ValueTask<AdmissionOutcome> AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken);
}

[JsonConverter(typeof(JsonStringEnumConverter<AdmissionLane>))]
public enum AdmissionLane
{
    Interactive,
    Background,
}

public enum FunctionPlan
{
    Free,
    Hobby,
    Pro,
    Scale,
    Enterprise,
}

public enum AdmissionBusyReason
{
    ServerFull,
    ProjectConcurrency,
    GuardStopped,
}

public enum AdmissionDeferredReason
{
    ServerFull,
    ProjectConcurrency,
    GuardHalved,
    GuardStopped,
}

public enum AdmissionUnavailableReason
{
    FunctionsOff,
    NotStarted,
}

public sealed record AdmissionRequest(
    string InvocationId,
    string ProjectId,
    FunctionPlan Plan,
    AdmissionLane Lane,
    long MemoryBytes,
    DateTimeOffset? EnqueuedAt);

public readonly union AdmissionOutcome(AdmissionTicket, AdmissionBusy, AdmissionDeferred, AdmissionUnavailable);

public sealed record AdmissionBusy(AdmissionBusyReason Reason, TimeSpan RetryAfter, int QueuePosition);

public sealed record AdmissionDeferred(AdmissionDeferredReason Reason, TimeSpan RetryAfter);

public sealed record AdmissionUnavailable(AdmissionUnavailableReason Reason, TimeSpan RetryAfter);

public sealed class AdmissionTicket : IDisposable
{
    private readonly Action<AdmissionTicket>? release;
    private int released;

    internal AdmissionTicket(string invocationId, string projectId, AdmissionLane lane, long chargedBytes, TimeSpan waited, Action<AdmissionTicket>? release)
    {
        InvocationId = invocationId;
        ProjectId = projectId;
        Lane = lane;
        ChargedBytes = chargedBytes;
        Waited = waited;
        this.release = release;
    }

    public string InvocationId { get; }

    public string ProjectId { get; }

    public AdmissionLane Lane { get; }

    public TimeSpan Waited { get; }

    internal long ChargedBytes { get; }

    public bool Released => Volatile.Read(ref released) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            release?.Invoke(this);
        }
    }
}

public static class FunctionPlans
{
    public static FunctionPlan FromSlug(string? slug) => slug?.Trim().ToLowerInvariant() switch
    {
        "hobby" => FunctionPlan.Hobby,
        "pro" => FunctionPlan.Pro,
        "scale" => FunctionPlan.Scale,
        "enterprise" or "platform" => FunctionPlan.Enterprise,
        _ => FunctionPlan.Free,
    };

    public static string Slug(FunctionPlan plan) => plan switch
    {
        FunctionPlan.Free => "free",
        FunctionPlan.Hobby => "hobby",
        FunctionPlan.Pro => "pro",
        FunctionPlan.Scale => "scale",
        FunctionPlan.Enterprise => "enterprise",
        _ => throw new ArgumentOutOfRangeException(nameof(plan)),
    };
}
