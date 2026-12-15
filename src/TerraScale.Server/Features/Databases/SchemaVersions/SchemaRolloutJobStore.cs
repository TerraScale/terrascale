using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public sealed class SchemaRolloutJobStore(DocumentEngine engine, TimeProvider timeProvider) : IServerInitializer
{
    public const string JobsCollection = "schema_rollout_jobs";
    public const string ItemsCollection = "schema_rollout_job_items";
    public const string ControlsCollection = "schema_rollout_job_controls";

    private const string SystemDb = SystemStore.SystemDb;
    private const string ProjectsCollection = "projects";
    private const int MaxErrorLength = 2000;
    private const int MaxListed = 100;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] collections =
        [
            new(
                JobsCollection,
                CollectionMode.Schema,
                [
                    ProjectField(),
                    new FieldDefinition("template", FieldType.Text, Required: true),
                    new FieldDefinition("version", FieldType.Whole, Required: true),
                    new FieldDefinition("environment", FieldType.Text),
                    new FieldDefinition("service", FieldType.Text),
                    new FieldDefinition("name", FieldType.Text),
                    new FieldDefinition("from_version", FieldType.Whole),
                    new FieldDefinition("preview", FieldType.Bool, Required: true),
                    new FieldDefinition("state", FieldType.Text, Required: true),
                    new FieldDefinition("phase", FieldType.Text, Required: true),
                    new FieldDefinition("scanned", FieldType.Json, Required: true),
                    new FieldDefinition("reported", FieldType.Json, Required: true),
                    new FieldDefinition("cursor", FieldType.Text),
                    new FieldDefinition("batch", FieldType.Json),
                    new FieldDefinition("round", FieldType.Whole, Required: true),
                    new FieldDefinition("control_seq", FieldType.Whole, Required: true),
                    new FieldDefinition("created", FieldType.Text, Required: true),
                    new FieldDefinition("message", FieldType.Text),
                ],
                [
                    new IndexDefinition("schema_rollout_jobs_project", ["project_id"]),
                    new IndexDefinition("schema_rollout_jobs_state", ["state"]),
                ]),
            new(
                ItemsCollection,
                CollectionMode.Schema,
                [
                    ProjectField(),
                    new FieldDefinition("job_id", FieldType.Text, Required: true),
                    new FieldDefinition("database_id", FieldType.Text, Required: true),
                    new FieldDefinition("database", FieldType.Text, Required: true),
                    new FieldDefinition("state", FieldType.Text, Required: true),
                    new FieldDefinition("error", FieldType.Text),
                    new FieldDefinition("round", FieldType.Whole, Required: true),
                ],
                [
                    new IndexDefinition("schema_rollout_job_items_state", ["job_id", "state", "round"]),
                ]),
            new(
                ControlsCollection,
                CollectionMode.Schema,
                [
                    ProjectField(),
                    new FieldDefinition("job_id", FieldType.Text, Required: true),
                    new FieldDefinition("action", FieldType.Text, Required: true),
                    new FieldDefinition("seq", FieldType.Whole, Required: true),
                ],
                []),
        ];

        foreach (var request in collections)
        {
            var outcome = await engine.CreateCollectionAsync(SystemDb, request, cancellationToken);
            var failure = outcome switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => $"Collection '{request.Name}' schema is invalid: {v.Message}",
                StorageFailure s => $"Collection '{request.Name}' storage failed: {s.Detail}",
            };
            if (failure is not null)
            {
                return new StartupFailed(nameof(SchemaRolloutJobStore), failure);
            }
        }

        return new StartupReady();
    }

    public StoredSchemaRolloutJob NewJob(string projectId, SchemaRolloutJobRequest selector) =>
        new(
            Guid.CreateVersion7(timeProvider.GetUtcNow()).ToString("N"),
            projectId,
            selector,
            SchemaRolloutJobStates.Queued,
            SchemaRolloutJobPhases.Scan,
            SchemaRolloutJobCounters.Zero,
            SchemaRolloutJobCounters.Zero,
            null,
            null,
            0,
            0,
            timeProvider.GetUtcNow(),
            null);

    public async ValueTask<SaveSchemaRolloutJobOutcome> SaveJobAsync(StoredSchemaRolloutJob job, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object>
        {
            ["project_id"] = job.ProjectId,
            ["template"] = job.Selector.Template,
            ["version"] = job.Selector.Version,
            ["preview"] = job.Selector.Preview,
            ["state"] = job.State,
            ["phase"] = job.Phase,
            ["scanned"] = job.Scanned,
            ["reported"] = job.Reported,
            ["round"] = job.Round,
            ["control_seq"] = job.ControlSeq,
            ["created"] = job.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
        if (job.Batch is { } batch)
        {
            values["batch"] = batch;
        }

        Optional(values, "environment", job.Selector.Environment);
        Optional(values, "service", job.Selector.Service);
        Optional(values, "name", job.Selector.Name);
        Optional(values, "cursor", job.Cursor);
        Optional(values, "message", Clip(job.Message));
        if (job.Selector.FromVersion is { } from)
        {
            values["from_version"] = from;
        }

        var saved = await UpsertAsync(JobsCollection, job.Id, values, cancellationToken);
        return saved switch
        {
            SchemaJobSaved => job,
            SchemaVersionStorageFailure failure => failure,
        };
    }

    public async ValueTask<GetSchemaRolloutJobOutcome> GetJobAsync(string projectId, string id, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new SchemaRolloutJobMissing(id);
        }

        var found = await engine.GetDocumentAsync(SystemDb, JobsCollection, id, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when ReadJob(doc) is { } job && string.Equals(job.ProjectId, projectId, StringComparison.Ordinal) => job,
            StoredDocument => new SchemaRolloutJobMissing(id),
            DocumentNotFound => new SchemaRolloutJobMissing(id),
            CollectionNotFound => new SchemaRolloutJobMissing(id),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<SchemaRolloutJobPageOutcome> ListJobsAsync(string projectId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > MaxListed)
        {
            return new SchemaTemplateInvalid($"limit must be an integer between 1 and {MaxListed}.");
        }

        var request = new QueryRequest(
            Where: Eq("project_id", projectId),
            Sort: [new SortSpec("createdAt", SortDirection.Desc)],
            Limit: limit ?? 50,
            Cursor: cursor is { Length: > 0 } ? cursor : null,
            IncludeTotal: false);
        var found = await engine.QueryAsync(SystemDb, JobsCollection, request, cancellationToken);
        return found switch
        {
            QueryResponse response => new SchemaRolloutJobPage([.. response.Items.Select(ReadJob).OfType<StoredSchemaRolloutJob>().Select(static job => job.ToJob())], response.NextCursor),
            CollectionNotFound => new SchemaRolloutJobPage([]),
            EngineValidationFailure v => new SchemaTemplateInvalid(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public ValueTask<FindSchemaRolloutJobsOutcome> FindActiveAsync(int limit, CancellationToken cancellationToken) =>
        FindJobsAsync(In("state", SchemaRolloutJobStates.Queued, SchemaRolloutJobStates.Running), SortDirection.Asc, limit, cancellationToken);

    public ValueTask<FindSchemaRolloutJobsOutcome> FindOpenAsync(string projectId, int limit, CancellationToken cancellationToken) =>
        FindJobsAsync(
            new FilterNode(FilterOperator.And, Children:
            [
                Eq("project_id", projectId),
                In("state", SchemaRolloutJobStates.Queued, SchemaRolloutJobStates.Running, SchemaRolloutJobStates.Paused),
            ]),
            SortDirection.Desc,
            limit,
            cancellationToken);

    private async ValueTask<FindSchemaRolloutJobsOutcome> FindJobsAsync(FilterNode filter, SortDirection direction, int limit, CancellationToken cancellationToken)
    {
        var request = new QueryRequest(Where: filter, Sort: [new SortSpec("createdAt", direction)], Limit: limit, IncludeTotal: false);
        var found = await engine.QueryAsync(SystemDb, JobsCollection, request, cancellationToken);
        return found switch
        {
            QueryResponse response => new List<StoredSchemaRolloutJob>(response.Items.Select(ReadJob).OfType<StoredSchemaRolloutJob>()),
            CollectionNotFound => new List<StoredSchemaRolloutJob>(),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<SchemaJobControlsOutcome> PendingControlsAsync(int limit, CancellationToken cancellationToken)
    {
        var request = new QueryRequest(Limit: limit, IncludeTotal: false);
        var found = await engine.QueryAsync(SystemDb, ControlsCollection, request, cancellationToken);
        return found switch
        {
            QueryResponse response => new List<SchemaRolloutJobControl>(response.Items.Select(ReadControl).OfType<SchemaRolloutJobControl>()),
            CollectionNotFound missing => new SchemaVersionStorageFailure(missing.Name),
            EngineValidationFailure invalid => new SchemaVersionStorageFailure(invalid.Message),
            StorageFailure error => new SchemaVersionStorageFailure(error.Detail),
        };
    }

    private static string ControlId(SchemaRolloutJobControl control) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{control.JobId}_{control.Seq}");

    public ValueTask<SaveSchemaJobOutcome> AcknowledgeAsync(SchemaRolloutJobControl control, CancellationToken cancellationToken) =>
        DeleteAsync(ControlsCollection, ControlId(control), cancellationToken);

    public ValueTask<SaveSchemaJobOutcome> SaveControlAsync(SchemaRolloutJobControl control, CancellationToken cancellationToken) =>
        UpsertAsync(
            ControlsCollection,
            ControlId(control),
            new Dictionary<string, object>
            {
                ["project_id"] = control.ProjectId,
                ["job_id"] = control.JobId,
                ["action"] = control.Action,
                ["seq"] = control.Seq,
            },
            cancellationToken);

    public ValueTask<SaveSchemaJobOutcome> SaveItemAsync(
        StoredSchemaRolloutJob job,
        string databaseId,
        string database,
        string state,
        string? error,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object>
        {
            ["project_id"] = job.ProjectId,
            ["job_id"] = job.Id,
            ["database_id"] = databaseId,
            ["database"] = database,
            ["state"] = state,
            ["round"] = job.Round,
        };
        Optional(values, "error", Clip(error));
        return UpsertAsync(ItemsCollection, ItemId(job.Id, databaseId), values, cancellationToken);
    }

    public ValueTask<SaveSchemaJobOutcome> DeleteItemAsync(string jobId, string databaseId, CancellationToken cancellationToken) =>
        DeleteAsync(ItemsCollection, ItemId(jobId, databaseId), cancellationToken);

    private async ValueTask<SaveSchemaJobOutcome> DeleteAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemDb, collection, id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new SchemaJobSaved(),
            DocumentNotFound => new SchemaJobSaved(),
            CollectionNotFound => new SchemaJobSaved(),
            ForeignKeyFailure fk => new SchemaVersionStorageFailure(fk.Detail),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<FindSchemaJobItemsOutcome> RetryCandidatesAsync(StoredSchemaRolloutJob job, int limit, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.And, Children:
        [
            Eq("job_id", job.Id),
            Eq("state", SchemaRolloutStates.Failed),
            new FilterNode(FilterOperator.Lt, "round", JsonSerializer.SerializeToElement(job.Round, ServerJson.Options)),
        ]);
        var found = await engine.QueryAsync(SystemDb, ItemsCollection, new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Limit: limit, IncludeTotal: false), cancellationToken);
        return found switch
        {
            QueryResponse response => new List<SchemaRolloutJobItem>(response.Items.Select(ReadItem).OfType<SchemaRolloutJobItem>()),
            CollectionNotFound => new List<SchemaRolloutJobItem>(),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<CountSchemaJobItemsOutcome> CountItemsAsync(string jobId, CancellationToken cancellationToken)
    {
        string[] states = [SchemaRolloutStates.Applied, SchemaRolloutStates.Pending, SchemaRolloutStates.Blocked, SchemaRolloutStates.Failed];
        var totals = new long[states.Length];
        for (var i = 0; i < states.Length; i++)
        {
            var filter = new FilterNode(FilterOperator.And, Children: [Eq("job_id", jobId), Eq("state", states[i])]);
            var found = await engine.QueryAsync(SystemDb, ItemsCollection, new QueryRequest(Where: filter, Select: ["state"], Limit: 1, IncludeTotal: true), cancellationToken);
            switch (found)
            {
                case QueryResponse response:
                    totals[i] = response.Total;
                    break;
                case CollectionNotFound:
                    break;
                case EngineValidationFailure v:
                    return new SchemaVersionStorageFailure(v.Message);
                case StorageFailure s:
                    return new SchemaVersionStorageFailure(s.Detail);
            }
        }

        return new SchemaRetryCounts(totals[0], totals[1], totals[2], totals[3]);
    }

    private async ValueTask<SaveSchemaJobOutcome> UpsertAsync(string collection, string id, Dictionary<string, object> values, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(values, ServerJson.Options);
        var saved = await engine.UpsertDocumentAsync(SystemDb, collection, id, payload, cancellationToken);
        return saved switch
        {
            StoredDocument => new SchemaJobSaved(),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            DocumentNotFound missing => new SchemaVersionStorageFailure($"Document '{missing.Id}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            UniqueConstraintFailure u => new SchemaVersionStorageFailure(u.Detail),
            ForeignKeyFailure fk => new SchemaVersionStorageFailure(fk.Detail),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    private static StoredSchemaRolloutJob? ReadJob(StoredDocument doc)
    {
        if (Text(doc, "project_id") is not { } projectId
            || Text(doc, "template") is not { } template
            || Whole(doc, "version") is not { } version
            || Bool(doc, "preview") is not { } preview
            || Text(doc, "state") is not { } state
            || Text(doc, "phase") is not { } phase
            || Counters(doc, "scanned") is not { } scanned
            || Counters(doc, "reported") is not { } reported
            || Whole(doc, "round") is not { } round
            || Whole(doc, "control_seq") is not { } seq)
        {
            return null;
        }

        var created = DateTimeOffset.TryParse(Text(doc, "created"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : doc.CreatedAt;
        var selector = new SchemaRolloutJobRequest(
            template,
            (int)version,
            Text(doc, "environment"),
            Text(doc, "service"),
            Text(doc, "name"),
            Whole(doc, "from_version") is { } from ? (int)from : null,
            preview);
        return new StoredSchemaRolloutJob(
            doc.Id,
            projectId,
            selector,
            state,
            phase,
            scanned,
            reported,
            Text(doc, "cursor"),
            doc.Data.TryGetValue("batch", out var batch) && batch.ValueKind == JsonValueKind.Object
                ? batch.Deserialize<DatabaseDirectorySlice>(ServerJson.Options)
                : null,
            (int)round,
            seq,
            created,
            Text(doc, "message"));
    }

    private static SchemaRolloutJobControl? ReadControl(StoredDocument doc) =>
        Text(doc, "job_id") is { } jobId && Text(doc, "project_id") is { } projectId && Text(doc, "action") is { } action && Whole(doc, "seq") is { } seq
            ? new SchemaRolloutJobControl(jobId, projectId, action, seq)
            : null;

    private static SchemaRolloutJobItem? ReadItem(StoredDocument doc) =>
        Text(doc, "database_id") is { } databaseId && Text(doc, "database") is { } database && Text(doc, "state") is { } state && Whole(doc, "round") is { } round
            ? new SchemaRolloutJobItem(doc.Id, databaseId, database, state, (int)round)
            : null;

    private static SchemaRolloutJobCounters? Counters(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.Object
            ? value.Deserialize<SchemaRolloutJobCounters>(ServerJson.Options)
            : null;

    private static FieldDefinition ProjectField() =>
        new("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCollection, OnDelete: OnDeleteAction.Cascade);

    private static void Optional(Dictionary<string, object> values, string field, string? value)
    {
        if (value is { Length: > 0 })
        {
            values[field] = value;
        }
    }

    private static string? Clip(string? value) => value is { Length: > MaxErrorLength } ? value[..MaxErrorLength] : value;

    private static string? Text(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Whole(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static bool? Bool(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private static FilterNode In(string field, params string[] values) =>
        new(FilterOperator.In, field, JsonSerializer.SerializeToElement(values, ServerJson.Options));

    private static string ItemId(string jobId, string databaseId) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "schema-rollout-job-item", jobId, databaseId }, ServerJson.Options)).AsSpan(0, 16));
}
