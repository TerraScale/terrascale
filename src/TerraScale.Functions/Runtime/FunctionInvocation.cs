namespace TerraScale.Functions.Runtime;

public sealed record FunctionInvocation(
    string InvocationId,
    string ProjectId,
    string FunctionName,
    string VersionId,
    string Export,
    int Attempt,
    int CallDepth,
    DateTimeOffset StartedAt,
    FunctionEvent Event,
    IReadOnlyDictionary<string, string> Settings);

public readonly union FunctionEvent(HttpEvent, CallEvent, ScheduleEvent, ChangeEvent, QueueEvent, JobEvent, TestEvent);

public sealed record HttpEvent(
    string Method,
    string Path,
    IReadOnlyList<KeyValuePair<string, string>> Query,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    ReadOnlyMemory<byte> Body,
    string? Caller);

public sealed record CallEvent(ReadOnlyMemory<byte> ArgsJson, string? Caller);

public sealed record ScheduleEvent(string Schedule, DateTimeOffset ScheduledAt, string FireId);

public sealed record ChangeEvent(string Database, string Collection, string? Tenant, string DeliveryId, IReadOnlyList<ChangeRecord> Changes);

public sealed record ChangeRecord(string Op, string Id, string Version, ReadOnlyMemory<byte>? BeforeJson, ReadOnlyMemory<byte>? AfterJson, DateTimeOffset CommittedAt);

public sealed record QueueBatchItem(string MessageId, ReadOnlyMemory<byte> PayloadJson, int Attempt, DateTimeOffset EnqueuedAt, string? Group = null);

public sealed record QueueEvent(string Queue, string MessageId, ReadOnlyMemory<byte> PayloadJson, int Attempt, DateTimeOffset EnqueuedAt, IReadOnlyList<QueueBatchItem>? Messages = null);

public sealed record JobEvent(string JobId, ReadOnlyMemory<byte> ArgsJson);

public sealed record TestEvent(FunctionEvent Inner, bool DryRunWrites);
