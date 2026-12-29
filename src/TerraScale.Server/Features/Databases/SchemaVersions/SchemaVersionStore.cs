using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public sealed class SchemaTemplateStore(DocumentEngine engine, TimeProvider timeProvider) : IServerInitializer
{
    public const string TemplatesCollection = "schema_templates";
    public const string RolloutsCollection = "schema_rollouts";

    private const string SystemDb = SystemStore.SystemDb;
    private const string ProjectsCollection = "projects";
    private const int MaxChanges = 200;
    private const int MaxErrorLength = 2000;
    private const int MaxCachedTemplates = 4096;
    private const int RecordPageSize = 100;

    private readonly ConcurrentDictionary<(string ProjectId, string Name, int Version), StoredSchemaTemplate> _cached = new();

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] collections =
        [
            new(
                TemplatesCollection,
                CollectionMode.Schema,
                [
                    new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCollection, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("name", FieldType.Text, Required: true),
                    new FieldDefinition("version", FieldType.Whole, Required: true),
                    new FieldDefinition("digest", FieldType.Text, Required: true),
                    new FieldDefinition("collections", FieldType.Json, Required: true),
                ],
                [
                    new IndexDefinition("schema_templates_version", ["project_id", "name", "version"], Unique: true),
                ]),
            new(
                RolloutsCollection,
                CollectionMode.Schema,
                [
                    new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCollection, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("database_id", FieldType.Text, Required: true),
                    new FieldDefinition("database", FieldType.Text, Required: true),
                    new FieldDefinition("template", FieldType.Text, Required: true),
                    new FieldDefinition("version", FieldType.Whole, Required: true),
                    new FieldDefinition("state", FieldType.Text, Required: true),
                    new FieldDefinition("changes", FieldType.Json),
                    new FieldDefinition("error", FieldType.Text),
                    new FieldDefinition("attempts", FieldType.Whole, Required: true),
                ],
                [
                    new IndexDefinition("schema_rollouts_target", ["project_id", "database_id", "template", "version"], Unique: true),
                    new IndexDefinition("schema_rollouts_state", ["project_id", "database_id", "state"]),
                ]),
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
                return new StartupFailed(nameof(SchemaTemplateStore), failure);
            }
        }

        return new StartupReady();
    }

    public static string Digest(IReadOnlyList<CreateCollectionRequest> collections) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(collections, ServerJson.Options)));

    public async ValueTask<PublishSchemaTemplateOutcome> PublishAsync(string projectId, SchemaTemplateRequest request, CancellationToken cancellationToken)
    {
        var validated = SchemaTemplateValidator.Validate(request);
        return validated switch
        {
            SchemaTemplateRequest template => await InsertAsync(projectId, template, cancellationToken),
            SchemaTemplateInvalid invalid => invalid,
        };
    }

    private async ValueTask<PublishSchemaTemplateOutcome> InsertAsync(string projectId, SchemaTemplateRequest template, CancellationToken cancellationToken)
    {
        var digest = Digest(template.Collections);
        var existing = await GetAsync(projectId, template.Name, template.Version, cancellationToken);
        var known = existing switch
        {
            StoredSchemaTemplate stored when string.Equals(stored.Digest, digest, StringComparison.Ordinal) => (PublishSchemaTemplateOutcome?)stored,
            StoredSchemaTemplate => new SchemaTemplateImmutable(template.Name, template.Version),
            SchemaTemplateMissing => null,
            SchemaVersionStorageFailure failure => failure,
        };
        if (known is { } resolved)
        {
            return resolved;
        }

        if (await FindCircleAsync(projectId, template, cancellationToken) is { } refused)
        {
            return refused;
        }

        var payload = JsonSerializer.SerializeToElement(
            new Dictionary<string, object>
            {
                ["project_id"] = projectId,
                ["name"] = template.Name,
                ["version"] = template.Version,
                ["digest"] = digest,
                ["collections"] = template.Collections,
            },
            ServerJson.Options);
        var id = TemplateId(projectId, template.Name, template.Version);
        var inserted = await engine.InsertDocumentAsync(SystemDb, TemplatesCollection, payload, id, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ReadTemplate(doc) is { } stored ? new SchemaPublished(Remember(stored)) : new SchemaVersionStorageFailure("The published template could not be read back."),
            UniqueConstraintFailure => await ResolveRaceAsync(projectId, template, digest, cancellationToken),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            DocumentNotFound missing => new SchemaVersionStorageFailure($"Document '{missing.Id}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            ForeignKeyFailure fk => new SchemaVersionStorageFailure(fk.Detail),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    private async ValueTask<PublishSchemaTemplateOutcome?> FindCircleAsync(string projectId, SchemaTemplateRequest template, CancellationToken cancellationToken)
    {
        if (CollectionOrder.TargetsFirst(template.Collections) is IReadOnlyList<CreateCollectionRequest>)
        {
            return null;
        }

        var earlier = await GetEarlierAsync(projectId, template, cancellationToken);
        return earlier switch
        {
            StoredSchemaTemplate stored => RefuseCircle([.. template.Collections.ExceptBy(stored.Collections.Select(static collection => collection.Name), static collection => collection.Name, StringComparer.Ordinal)]),
            SchemaTemplateMissing => RefuseCircle(template.Collections),
            SchemaVersionStorageFailure failure => failure,
        };
    }

    private static PublishSchemaTemplateOutcome? RefuseCircle(IReadOnlyList<CreateCollectionRequest> added) =>
        CollectionOrder.TargetsFirst(added) switch
        {
            IReadOnlyList<CreateCollectionRequest> => null,
            CollectionCircle circle => new SchemaTemplateInvalid($"This template cannot be applied: {SchemaPlanner.DescribeCircle(circle)}"),
        };

    private async ValueTask<GetSchemaTemplateOutcome> GetEarlierAsync(string projectId, SchemaTemplateRequest template, CancellationToken cancellationToken)
    {
        var request = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children:
            [
                Eq("project_id", projectId),
                Eq("name", template.Name),
                new FilterNode(FilterOperator.Lt, "version", JsonSerializer.SerializeToElement(template.Version, ServerJson.Options)),
            ]),
            Sort: [new SortSpec("version", SortDirection.Desc)],
            Limit: 1,
            IncludeTotal: false);
        var found = await engine.QueryAsync(SystemDb, TemplatesCollection, request, cancellationToken);
        return found switch
        {
            QueryResponse { Items: [var doc, ..] } => ReadTemplate(doc) is { } stored ? stored : new SchemaVersionStorageFailure($"An earlier version of schema template '{template.Name}' is unreadable."),
            QueryResponse => new SchemaTemplateMissing(template.Name, template.Version),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    private async ValueTask<PublishSchemaTemplateOutcome> ResolveRaceAsync(string projectId, SchemaTemplateRequest template, string digest, CancellationToken cancellationToken)
    {
        var existing = await GetAsync(projectId, template.Name, template.Version, cancellationToken);
        return existing switch
        {
            StoredSchemaTemplate stored when string.Equals(stored.Digest, digest, StringComparison.Ordinal) => stored,
            StoredSchemaTemplate => new SchemaTemplateImmutable(template.Name, template.Version),
            SchemaTemplateMissing => new SchemaVersionStorageFailure("The template version conflicted with a concurrent publish. Retry the request."),
            SchemaVersionStorageFailure failure => failure,
        };
    }

    public async ValueTask<GetSchemaTemplateOutcome> GetAsync(string projectId, string name, int version, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidName(name) || version is < 1 or > SchemaTemplateValidator.MaxVersion)
        {
            return new SchemaTemplateMissing(name, version);
        }

        if (_cached.TryGetValue((projectId, name, version), out var cached))
        {
            return cached;
        }

        var found = await engine.GetDocumentAsync(SystemDb, TemplatesCollection, TemplateId(projectId, name, version), cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when ReadTemplate(doc) is { } stored
                && string.Equals(stored.ProjectId, projectId, StringComparison.Ordinal)
                && string.Equals(stored.Name, name, StringComparison.Ordinal)
                && stored.Version == version => Remember(stored),
            StoredDocument => new SchemaVersionStorageFailure($"Schema template '{name}' version {version} is unreadable."),
            DocumentNotFound => new SchemaTemplateMissing(name, version),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<SchemaTemplatePageOutcome> ListAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var request = new QueryRequest(
            Where: Eq("project_id", projectId),
            Sort: [new SortSpec("name"), new SortSpec("version", SortDirection.Desc)],
            Limit: page.Limit,
            Offset: page.Offset,
            IncludeTotal: true);
        var found = await engine.QueryAsync(SystemDb, TemplatesCollection, request, cancellationToken);
        return found switch
        {
            QueryResponse response => new SchemaTemplateList(
                [.. response.Items.Select(ReadTemplate).OfType<StoredSchemaTemplate>().Select(static template => template.ToInfo())],
                CursorPagination.NextCursor(page, response.Items.Count, response.Total)),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<GetSchemaRolloutRecordOutcome> GetRecordAsync(
        string projectId,
        string databaseId,
        string template,
        int version,
        CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, RolloutsCollection, RecordId(projectId, databaseId, template, version), cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when ReadRecord(doc) is { } record => record,
            StoredDocument => new SchemaRecordAbsent(),
            DocumentNotFound => new SchemaRecordAbsent(),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<GetSchemaRolloutRecordOutcome> FindPendingAsync(string projectId, string databaseId, CancellationToken cancellationToken)
    {
        var request = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children:
            [
                Eq("project_id", projectId),
                Eq("database_id", databaseId),
                Eq("state", SchemaRolloutStates.Pending),
            ]),
            Sort: [new SortSpec("updatedAt", SortDirection.Desc)],
            Limit: 1,
            IncludeTotal: false);
        var found = await engine.QueryAsync(SystemDb, RolloutsCollection, request, cancellationToken);
        return found switch
        {
            QueryResponse { Items: [var doc, ..] } when ReadRecord(doc) is { } record => record,
            QueryResponse => new SchemaRecordAbsent(),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    public async ValueTask<SaveSchemaRolloutRecordOutcome> SaveRecordAsync(
        string projectId,
        DatabaseInfo database,
        string template,
        int version,
        string state,
        IReadOnlyList<string> changes,
        string? error,
        int attempts,
        CancellationToken cancellationToken)
    {
        var id = RecordId(projectId, database.Id, template, version);
        var values = new Dictionary<string, object>
        {
            ["project_id"] = projectId,
            ["database_id"] = database.Id,
            ["database"] = database.Name,
            ["template"] = template,
            ["version"] = version,
            ["state"] = state,
            ["changes"] = changes.Take(MaxChanges).ToArray(),
            ["attempts"] = attempts,
        };
        if (error is { Length: > 0 })
        {
            values["error"] = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        }

        var payload = JsonSerializer.SerializeToElement(values, ServerJson.Options);
        var saved = await engine.UpsertDocumentAsync(SystemDb, RolloutsCollection, id, payload, cancellationToken);
        return saved switch
        {
            StoredDocument => new SchemaRolloutRecord(id, projectId, database.Id, database.Name, template, version, state, changes, error, attempts, timeProvider.GetUtcNow()),
            CollectionNotFound nf => new SchemaVersionStorageFailure($"Collection '{nf.Name}' not found."),
            DocumentNotFound missing => new SchemaVersionStorageFailure($"Document '{missing.Id}' not found."),
            EngineValidationFailure v => new SchemaVersionStorageFailure(v.Message),
            UniqueConstraintFailure u => new SchemaVersionStorageFailure(u.Detail),
            ForeignKeyFailure fk => new SchemaVersionStorageFailure(fk.Detail),
            StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
        };
    }

    private StoredSchemaTemplate Remember(StoredSchemaTemplate template)
    {
        if (_cached.Count >= MaxCachedTemplates)
        {
            _cached.Clear();
        }

        _cached[(template.ProjectId, template.Name, template.Version)] = template;
        return template;
    }

    public async ValueTask<RemoveSchemaRecordsOutcome> SupersedePendingAsync(
        string projectId,
        string databaseId,
        string keepId,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.And, Children:
        [
            Eq("project_id", projectId),
            Eq("database_id", databaseId),
            Eq("state", SchemaRolloutStates.Pending),
        ]);
        return await RemoveMatchingAsync(filter, keepId, cancellationToken);
    }

    public async ValueTask<RemoveSchemaRecordsOutcome> DeleteRecordsAsync(string projectId, string databaseId, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.And, Children:
        [
            Eq("project_id", projectId),
            Eq("database_id", databaseId),
        ]);
        return await RemoveMatchingAsync(filter, null, cancellationToken);
    }

    private async ValueTask<RemoveSchemaRecordsOutcome> RemoveMatchingAsync(FilterNode filter, string? keepId, CancellationToken cancellationToken)
    {
        var removed = 0;
        while (true)
        {
            var found = await engine.QueryAsync(
                SystemDb,
                RolloutsCollection,
                new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Limit: RecordPageSize, IncludeTotal: false),
                cancellationToken);
            IReadOnlyList<StoredDocument> items = [];
            switch (found)
            {
                case QueryResponse response:
                    items = response.Items;
                    break;
                case CollectionNotFound:
                    return new SchemaRecordsRemoved(removed);
                case EngineValidationFailure v:
                    return new SchemaVersionStorageFailure(v.Message);
                case StorageFailure s:
                    return new SchemaVersionStorageFailure(s.Detail);
            }

            var targets = items.Where(doc => !string.Equals(doc.Id, keepId, StringComparison.Ordinal)).ToArray();
            foreach (var doc in targets)
            {
                var deleted = await engine.DeleteDocumentAsync(SystemDb, RolloutsCollection, doc.Id, cancellationToken);
                var failure = deleted switch
                {
                    DocumentDeleted => (SchemaVersionStorageFailure?)null,
                    DocumentNotFound => null,
                    CollectionNotFound => null,
                    ForeignKeyFailure fk => new SchemaVersionStorageFailure(fk.Detail),
                    StorageFailure s => new SchemaVersionStorageFailure(s.Detail),
                };
                if (failure is { } failed)
                {
                    return failed;
                }

                removed++;
            }

            if (items.Count < RecordPageSize || targets.Length == 0)
            {
                return new SchemaRecordsRemoved(removed);
            }
        }
    }

    private static StoredSchemaTemplate? ReadTemplate(StoredDocument doc)
    {
        if (Text(doc, "project_id") is not { } projectId
            || Text(doc, "name") is not { } name
            || Whole(doc, "version") is not { } version
            || Text(doc, "digest") is not { } digest
            || !doc.Data.TryGetValue("collections", out var raw)
            || raw.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var collections = raw.Deserialize<List<CreateCollectionRequest>>(ServerJson.Options);
        return collections is null ? null : new StoredSchemaTemplate(projectId, name, version, digest, collections, doc.CreatedAt);
    }

    private static SchemaRolloutRecord? ReadRecord(StoredDocument doc)
    {
        if (Text(doc, "project_id") is not { } projectId
            || Text(doc, "database_id") is not { } databaseId
            || Text(doc, "database") is not { } database
            || Text(doc, "template") is not { } template
            || Whole(doc, "version") is not { } version
            || Text(doc, "state") is not { } state)
        {
            return null;
        }

        var changes = doc.Data.TryGetValue("changes", out var raw) && raw.ValueKind == JsonValueKind.Array
            ? raw.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString() ?? string.Empty).ToArray()
            : [];
        return new SchemaRolloutRecord(doc.Id, projectId, databaseId, database, template, version, state, changes, Text(doc, "error"), Whole(doc, "attempts") ?? 0, doc.UpdatedAt);
    }

    private static string? Text(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Whole(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private static string TemplateId(string projectId, string name, int version) =>
        Hash("schema-template", projectId, name, version.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string RecordId(string projectId, string databaseId, string template, int version) =>
        Hash("schema-rollout", projectId, databaseId, template, version.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string Hash(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts, ServerJson.Options)).AsSpan(0, 16));
}
