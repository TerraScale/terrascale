namespace TerraScale.Hosting;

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
    string? User = null);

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
