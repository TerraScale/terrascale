using System.Text;

namespace TerraScale.Sdk;

public static class StackStatuses
{
    public const string Deploying = "deploying";

    public const string Ready = "ready";

    public const string Degraded = "degraded";

    public const string Failed = "failed";

    public const string Stopping = "stopping";
}

public sealed record StackSpec(
    string Name,
    IReadOnlyList<string> Regions,
    IReadOnlyList<StackService> Services,
    int Replicas = 1);

public sealed record StackService(
    string Name,
    string Image,
    int? Port = null,
    string? ReadyPath = null,
    IReadOnlyList<string>? Command = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyDictionary<string, string>? Secrets = null,
    IReadOnlyList<string>? DependsOn = null,
    IReadOnlyList<string>? Volumes = null,
    int CpuMilli = 250,
    int MemoryMiB = 256,
    string? User = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Name), Name),
        (nameof(Image), Image),
        (nameof(Port), Port),
        (nameof(ReadyPath), ReadyPath),
        (nameof(Command), SdkRedaction.Secrets(Command)),
        (nameof(Environment), SdkRedaction.Secrets(Environment)),
        (nameof(Secrets), SdkRedaction.Secrets(Secrets)),
        (nameof(DependsOn), DependsOn),
        (nameof(Volumes), Volumes),
        (nameof(CpuMilli), CpuMilli),
        (nameof(MemoryMiB), MemoryMiB),
        (nameof(User), User));
}

public sealed record DeployStackRequest(StackSpec Spec, string? ExpectedVersion = null, bool CreateOnly = false);
public sealed record RollbackStackRequest(string? Version = null, string? ExpectedVersion = null);
public sealed record StackRegion(string Region, int Desired, int Ready, string Status);
public sealed record StackRelease(string Version, DateTimeOffset CreatedAt, IReadOnlyList<string> Services, int Replicas, bool Stateful);
public sealed record StackUsage(int CpuMilli, int MemoryMiB, long CpuMilliSeconds, long MemoryMiBSeconds);
public sealed record StackInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    string Status,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<StackRegion> Regions,
    IReadOnlyList<StackRelease> Releases,
    StackUsage Usage,
    string? ActiveVersion = null,
    string? Error = null,
    IReadOnlyList<string>? Aliases = null);

public sealed record StackList(IReadOnlyList<StackInfo> Items);

public readonly union ListStacksOutcome(StackList, ApiFailure) : ISdkOutcome<ListStacksOutcome>
{
    static ListStacksOutcome ISdkOutcome<ListStacksOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetStackOutcome(StackInfo, ApiFailure) : ISdkOutcome<GetStackOutcome>
{
    static GetStackOutcome ISdkOutcome<GetStackOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeployStackOutcome(StackInfo, ApiFailure) : ISdkOutcome<DeployStackOutcome>
{
    static DeployStackOutcome ISdkOutcome<DeployStackOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RollbackStackOutcome(StackInfo, ApiFailure) : ISdkOutcome<RollbackStackOutcome>
{
    static RollbackStackOutcome ISdkOutcome<RollbackStackOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteStackOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteStackOutcome>
{
    static DeleteStackOutcome ISdkOutcome<DeleteStackOutcome>.FromFailure(ApiFailure failure) => failure;
}
