using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public static class SchemaRolloutJobStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Failed = "failed";

    public static bool IsActive(string state) => state is Queued or Running;
}

public static class SchemaRolloutJobActions
{
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Retry = "retry";

    public static bool IsKnown(string action) => action is Pause or Resume or Retry;
}

public static class SchemaRolloutJobPhases
{
    public const string Scan = "scan";
    public const string Retry = "retry";
}

public sealed record SchemaRolloutJobCounters(long Processed, long Applied, long Pending, long Blocked, long Failed)
{
    public static readonly SchemaRolloutJobCounters Zero = new(0, 0, 0, 0, 0);

    public SchemaRolloutJobCounters Add(string state) =>
        state switch
        {
            SchemaRolloutStates.Applied or SchemaRolloutStates.Current or SchemaRolloutStates.Planned => this with { Processed = Processed + 1, Applied = Applied + 1 },
            SchemaRolloutStates.Pending => this with { Processed = Processed + 1, Pending = Pending + 1 },
            SchemaRolloutStates.Blocked => this with { Processed = Processed + 1, Blocked = Blocked + 1 },
            string => this with { Processed = Processed + 1, Failed = Failed + 1 },
        };
}

public sealed record StoredSchemaRolloutJob(
    string Id,
    string ProjectId,
    SchemaRolloutJobRequest Selector,
    string State,
    string Phase,
    SchemaRolloutJobCounters Scanned,
    SchemaRolloutJobCounters Reported,
    string? Cursor,
    DatabaseDirectorySlice? Batch,
    int Round,
    long ControlSeq,
    DateTimeOffset CreatedAt,
    string? Message)
{
    public SchemaRolloutJob ToJob() =>
        new(Id, Selector, State, Reported.Processed, Reported.Applied, Reported.Pending, Reported.Blocked, Reported.Failed, CreatedAt, Message);
}

public sealed record SchemaRolloutJobControl(string JobId, string ProjectId, string Action, long Seq);

public sealed record SchemaRolloutJobItem(string Id, string DatabaseId, string Database, string State, int Round);

public readonly record struct SchemaRolloutJobMissing(string Id)
{
    public string Message => $"Schema rollout job '{Id}' was not found.";
}

public readonly record struct SchemaRolloutJobRejected(string Message);

public readonly record struct SchemaRolloutJobUnhosted(string Code, string Message, bool Retryable);

public readonly record struct SchemaJobSaved;

public readonly record struct SchemaRetryCounts(long Applied, long Pending, long Blocked, long Failed);

public readonly union GetSchemaRolloutJobOutcome(StoredSchemaRolloutJob, SchemaRolloutJobMissing, SchemaVersionStorageFailure);

public readonly union SaveSchemaRolloutJobOutcome(StoredSchemaRolloutJob, SchemaVersionStorageFailure);

public readonly union FindSchemaRolloutJobsOutcome(IReadOnlyList<StoredSchemaRolloutJob>, SchemaVersionStorageFailure);

public readonly union SchemaRolloutJobPageOutcome(SchemaRolloutJobPage, SchemaTemplateInvalid, SchemaVersionStorageFailure);

public readonly union SchemaJobControlsOutcome(IReadOnlyList<SchemaRolloutJobControl>, SchemaVersionStorageFailure);

public readonly union SaveSchemaJobOutcome(SchemaJobSaved, SchemaVersionStorageFailure);

public readonly union FindSchemaJobItemsOutcome(IReadOnlyList<SchemaRolloutJobItem>, SchemaVersionStorageFailure);

public readonly union CountSchemaJobItemsOutcome(SchemaRetryCounts, SchemaVersionStorageFailure);

public readonly union CreateSchemaRolloutJobOutcome(
    StoredSchemaRolloutJob,
    SchemaTemplateInvalid,
    SchemaTemplateMissing,
    SchemaRolloutJobUnhosted,
    SchemaVersionStorageFailure);

public readonly union ControlSchemaRolloutJobOutcome(
    StoredSchemaRolloutJob,
    SchemaTemplateInvalid,
    SchemaRolloutJobMissing,
    SchemaRolloutJobRejected,
    SchemaRolloutJobUnhosted,
    SchemaVersionStorageFailure);
