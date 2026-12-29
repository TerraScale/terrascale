using TerraScale.Engine.Schema;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public static class SchemaRolloutStates
{
    public const string Current = "current";
    public const string Planned = "planned";
    public const string Applied = "applied";
    public const string Pending = "pending";
    public const string Blocked = "blocked";
    public const string Failed = "failed";
}

public sealed record StoredSchemaTemplate(
    string ProjectId,
    string Name,
    int Version,
    string Digest,
    IReadOnlyList<CreateCollectionRequest> Collections,
    DateTimeOffset CreatedAt)
{
    public SchemaTemplateInfo ToInfo() => new(Name, Version, Collections, CreatedAt);
}

public sealed record SchemaRolloutRecord(
    string Id,
    string ProjectId,
    string DatabaseId,
    string Database,
    string Template,
    int Version,
    string State,
    IReadOnlyList<string> Changes,
    string? Error,
    int Attempts,
    DateTimeOffset UpdatedAt);

public readonly record struct SchemaTemplateInvalid(string Message);

public readonly record struct SchemaTemplateMissing(string Name, int Version)
{
    public string Message => $"Schema template '{Name}' version {Version} was not found.";
}

public readonly record struct SchemaTemplateImmutable(string Name, int Version)
{
    public string Message => $"Schema template '{Name}' version {Version} is already published with different collections. Publish a new version instead.";
}

public readonly record struct SchemaVersionStorageFailure(string Message);

public readonly record struct SchemaRecordAbsent;

public readonly union ValidateSchemaTemplateOutcome(SchemaTemplateRequest, SchemaTemplateInvalid);

public readonly record struct SchemaPublished(StoredSchemaTemplate Template);

public readonly union PublishSchemaTemplateOutcome(SchemaPublished, StoredSchemaTemplate, SchemaTemplateInvalid, SchemaTemplateImmutable, SchemaVersionStorageFailure);

public readonly union GetSchemaTemplateOutcome(StoredSchemaTemplate, SchemaTemplateMissing, SchemaVersionStorageFailure);

public readonly union SchemaTemplatePageOutcome(SchemaTemplateList, SchemaVersionStorageFailure);

public readonly union GetSchemaRolloutRecordOutcome(SchemaRolloutRecord, SchemaRecordAbsent, SchemaVersionStorageFailure);

public readonly union SaveSchemaRolloutRecordOutcome(SchemaRolloutRecord, SchemaVersionStorageFailure);

public readonly record struct SchemaRecordsRemoved(int Count);

public readonly union RemoveSchemaRecordsOutcome(SchemaRecordsRemoved, SchemaVersionStorageFailure);

public readonly union SchemaRolloutOutcome(SchemaRolloutResult, SchemaTemplateInvalid, SchemaTemplateMissing, SchemaVersionStorageFailure);

public readonly record struct SchemaTemplateNotBound(string Database);

public readonly record struct SchemaTemplateCurrent(string Database, string Template, int Version);

public readonly record struct SchemaTemplateApplied(string Database, string Template, int Version, IReadOnlyList<string> Changes);

public readonly record struct SchemaTemplateBlocked(string Database, string Template, int Version, IReadOnlyList<string> Changes);

public readonly record struct SchemaTemplateFailed(string Database, string Template, int Version, string Message);

public readonly union EnsureSchemaTemplateOutcome(
    SchemaTemplateNotBound,
    SchemaTemplateCurrent,
    SchemaTemplateApplied,
    SchemaTemplateBlocked,
    SchemaTemplateFailed);

public sealed record CreateCollectionStep(CreateCollectionRequest Request);

public sealed record AddFieldStep(string Collection, FieldDefinition Field);

public sealed record CreateIndexStep(string Collection, IndexDefinition Index);

public sealed record AddRelationStep(string Collection, RelationDefinition Relation);

public sealed record SetDescriptionStep(string Collection, string Description, string Expected);

public readonly union SchemaStep(CreateCollectionStep, AddFieldStep, CreateIndexStep, AddRelationStep, SetDescriptionStep);

public sealed record SchemaPlan(IReadOnlyList<SchemaStep> Steps, IReadOnlyList<string> Blockers, IReadOnlyList<string> Notes)
{
    public bool IsCurrent => Steps.Count == 0 && Blockers.Count == 0;

    public IReadOnlyList<string> Describe() =>
    [
        .. Steps.Select(SchemaPlanner.Describe),
        .. Blockers.Select(static blocker => SchemaRolloutService.BlockedPrefix + blocker),
        .. Notes.Select(static note => "keep: " + note),
    ];
}

public readonly record struct SchemaPlanFailure(string Message);

public readonly union SchemaPlanOutcome(SchemaPlan, SchemaPlanFailure);

public readonly record struct SchemaStepsApplied(IReadOnlyList<string> Collections);

public readonly record struct SchemaStepFailed(string Step, string Message);

public readonly union ApplySchemaStepsOutcome(SchemaStepsApplied, SchemaStepFailed);
