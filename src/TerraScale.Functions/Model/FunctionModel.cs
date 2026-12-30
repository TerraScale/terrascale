using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Model;

public sealed record FunctionDefinition(
    string ProjectId,
    string Name,
    FunctionLanguage Language,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeletedAt);

public sealed record FunctionVersion(
    string Id,
    string ProjectId,
    string FunctionName,
    int Number,
    FunctionLanguage Language,
    string Sha256,
    long ArtifactBytes,
    bool HasSourceMap,
    FunctionManifest Manifest,
    string CreatedBy,
    DateTimeOffset CreatedAt);

public sealed record FunctionEnvironment(
    string ProjectId,
    string Name,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> DatabaseMap,
    DateTimeOffset CreatedAt)
{
    public const string Production = "production";

    public string DatabaseFor(string logicalName) =>
        DatabaseMap.TryGetValue(logicalName, out var real) ? real : logicalName;
}

public sealed record FunctionManifest(
    IReadOnlyList<FunctionHandler> Handlers,
    IReadOnlyList<string> Secrets,
    IReadOnlyList<string> Databases,
    IReadOnlyList<string> Buckets,
    IReadOnlyList<string> Queues,
    string SdkVersion);

public sealed record FunctionHandler(string Name, HandlerTrigger Trigger);

public readonly union HandlerTrigger(CallTrigger, HttpTrigger, ScheduleTrigger, ChangeTrigger, QueueTrigger, JobTrigger);

public sealed record CallTrigger(HandlerAccess Access);

public sealed record HttpTrigger(string Path, IReadOnlyList<string> Methods, HandlerAccess Access);

public sealed record ScheduleTrigger(string Cron, string TimeZone, ScheduleOverlap Overlap, ScheduleCatchUp CatchUp);

public sealed record ChangeTrigger(
    string Database,
    string? Collection,
    IReadOnlyList<string> Ops,
    int BatchSize,
    TimeSpan MaxWait,
    int Concurrency,
    ChangeFailureMode OnFailure,
    ChangeConsistency Consistency,
    ChangeDeliveryMode Mode,
    ChangeEpochMode OnEpochChange,
    bool IncludeOwnWrites,
    int MaxAttempts);

public sealed record QueueTrigger(string Queue, int Concurrency, int BatchSize = 1);

public sealed record JobTrigger;

public enum HandlerAccess
{
    ApiKey,
    SignedIn,
    Public,
}

public enum ScheduleOverlap
{
    Skip,
    Queue,
    Allow,
}

public enum ScheduleCatchUp
{
    Latest,
    All,
    None,
}

public enum ChangeFailureMode
{
    Skip,
    Block,
}

public enum ChangeConsistency
{
    Available,
    Strict,
}

public enum ChangeDeliveryMode
{
    All,
    Latest,
}

public enum ChangeEpochMode
{
    Resync,
    Block,
}
