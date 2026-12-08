using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly record struct DocVersionRecord(long Hlc, string OriginNode, bool Deleted = false);

internal readonly record struct DocVersionMissing;

internal readonly union DocVersionLookupOutcome(DocVersionRecord, DocVersionMissing, StorageFailure);

internal readonly record struct CollectionDropRecord(long Hlc, string OriginNode);

internal readonly record struct CollectionNeverDropped;

internal readonly union CollectionDropLookupOutcome(CollectionDropRecord, CollectionNeverDropped, StorageFailure);

internal readonly union OpPresenceOutcome(bool, StorageFailure);

internal static partial class OpLogApplier
{
    public static bool IsKnownKind(string? kind) =>
        kind is OpLogKinds.CollectionCreate
            or OpLogKinds.CollectionAddField
            or OpLogKinds.CollectionAddRelation
            or OpLogKinds.IndexCreate
            or OpLogKinds.IndexDrop
            or OpLogKinds.CollectionDrop
            or OpLogKinds.CollectionDropField
            or OpLogKinds.CollectionDropRelation
            or OpLogKinds.DocumentInsert
            or OpLogKinds.DocumentUpdate
            or OpLogKinds.DocumentUpsert
            or OpLogKinds.DocumentDelete
            or OpLogKinds.DatabaseDelete;

    public static RemoteOpInvalid? Validate(OpLogEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.OpId))
        {
            return new RemoteOpInvalid(string.Empty, "Op id is required.");
        }
        if (string.IsNullOrWhiteSpace(entry.OriginNode))
        {
            return new RemoteOpInvalid(entry.OpId, "Origin node is required.");
        }
        if (entry.Hlc < 0)
        {
            return new RemoteOpInvalid(entry.OpId, "HLC must be non-negative.");
        }
        if (!IsKnownKind(entry.Kind))
        {
            return new RemoteOpInvalid(entry.OpId, $"Unknown op kind '{entry.Kind}'.");
        }
        if (!Identifiers.IsValidName(entry.Collection))
        {
            return new RemoteOpInvalid(entry.OpId, "Collection name is invalid.");
        }
        if (entry.Payload is null || entry.CreatedAt is null)
        {
            return new RemoteOpInvalid(entry.OpId, "Payload and createdAt are required.");
        }
        return null;
    }

    public static async ValueTask<ApplyRemoteOpOutcome> StageNewAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var schemas = catalog.Schemas;
        if (entry.Kind == OpLogKinds.CollectionCreate)
        {
            return EngineJson.ParseSchema(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDefinition def => await StageCollectionCreateAsync(conn, tx, schemas, entry, def, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionAddField)
        {
            return EngineJson.ParseCollectionAddField(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionAddFieldPayload payload => await StageAddFieldAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionAddRelation)
        {
            return EngineJson.ParseCollectionAddRelation(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionAddRelationPayload payload => await StageAddRelationAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.IndexCreate)
        {
            return EngineJson.ParseIndexCreate(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                IndexCreatePayload payload => await StageIndexCreateAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.IndexDrop)
        {
            return EngineJson.ParseIndexDrop(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                IndexDropPayload payload => await StageIndexDropAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionDrop)
        {
            return EngineJson.ParseCollectionDrop(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropPayload payload => await StageCollectionDropAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionDropField)
        {
            return EngineJson.ParseCollectionDropField(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropFieldPayload payload => await StageDropFieldAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionDropRelation)
        {
            return EngineJson.ParseCollectionDropRelation(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropRelationPayload payload => await StageDropRelationAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.DatabaseDelete)
        {
            return await StageDatabaseDeleteAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (entry.Kind == OpLogKinds.DocumentDelete)
        {
            return await StageDocumentDeleteAsync(conn, tx, schemas, entry, now, cancellationToken).ConfigureAwait(false);
        }
        return await StageDocumentWriteAsync(conn, tx, catalog, entry, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageCollectionCreateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionDefinition def,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(def.Name, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Collection definition name does not match op collection.");
        }
        if (schemas.ContainsKey(def.Name))
        {
            return await ResolveExistingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await DroppedAfterAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } dropped)
        {
            return dropped;
        }
        if (FindMissingReference(def.Name, def.Fields, schemas) is { } missing)
        {
            return new RemoteOpDeferred(entry.OpId, $"Referenced collection '{missing}' does not exist yet.");
        }
        if (def.Relations?.FirstOrDefault(r => r is not null && !string.Equals(r.TargetCollection, def.Name, StringComparison.Ordinal) && !schemas.ContainsKey(r.TargetCollection)) is { } pending)
        {
            return new RemoteOpDeferred(entry.OpId, $"Relation target collection '{pending.TargetCollection}' does not exist yet.");
        }

        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(def.Name, def.Mode, def.Fields, def.Indexes, def.Relations),
            schemas);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition schema => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCreateCollectionDdlAsync(conn, tx, schema, now, entry.Hlc, entry.OriginNode, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageAddFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionAddFieldPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }
        if (schema.Fields.Any(f => string.Equals(f.Name, payload.Field.Name, StringComparison.Ordinal)))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return Invalid(entry, "Cannot add typed SQL columns to a Schemaless collection.");
        }
        if (payload.Field.Required && payload.Field.DefaultValue is null)
        {
            return Invalid(entry, "New Required fields on an existing collection must provide a defaultValue.");
        }
        if (payload.Field.Type == FieldType.Ref && payload.Field.DefaultValue is not null)
        {
            return Invalid(entry, "Ref fields added to an existing collection cannot declare a defaultValue.");
        }
        if (FindMissingReference(schema.Name, [payload.Field], schemas) is { } missing)
        {
            return new RemoteOpDeferred(entry.OpId, $"Referenced collection '{missing}' does not exist yet.");
        }

        List<FieldDefinition> nextFields = [.. schema.Fields, payload.Field];
        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, nextFields, schema.Indexes, schema.Relations),
            schemas);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyAddFieldDdlAsync(conn, tx, updated, payload.Field, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageAddRelationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionAddRelationPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }
        if (schema.Relations.Any(r => string.Equals(r.Name, payload.Relation.Name, StringComparison.Ordinal)))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (!string.Equals(payload.Relation.TargetCollection, schema.Name, StringComparison.Ordinal) &&
            !schemas.ContainsKey(payload.Relation.TargetCollection))
        {
            return new RemoteOpDeferred(entry.OpId, $"Relation target collection '{payload.Relation.TargetCollection}' does not exist yet.");
        }

        List<RelationDefinition> nextRelations = [.. schema.Relations, payload.Relation];
        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, schema.Fields, schema.Indexes, nextRelations),
            schemas);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyAddRelationDdlAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageIndexCreateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        IndexCreatePayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }
        if (schema.Indexes.Any(i => string.Equals(i.Name, payload.Index.Name, StringComparison.Ordinal)))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        List<IndexDefinition> nextIndexes = [.. schema.Indexes, payload.Index];
        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, schema.Fields, nextIndexes, schema.Relations),
            schemas);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCreateIndexDdlAsync(conn, tx, updated, payload.Index, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageIndexDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        IndexDropPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        if (await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }
        var remaining = schema.Indexes.Where(i => !string.Equals(i.Name, payload.IndexName, StringComparison.Ordinal)).ToArray();
        if (remaining.Length == schema.Indexes.Count)
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        var updated = schema with { Indexes = remaining };
        var ddl = await DocumentEngine.ApplyDropIndexDdlAsync(conn, tx, updated, payload.IndexName, now, cancellationToken).ConfigureAwait(false);
        return await CompleteAsync(entry, ddl, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageCollectionDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionDropPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.ContainsKey(entry.Collection))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await RecreatedAfterAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } recreated)
        {
            return recreated;
        }

        var ddl = await DocumentEngine.ApplyDropCollectionDdlAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return await CompleteAsync(entry, ddl, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDocumentWriteAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledSchemaCatalog catalog, OpLogEntry entry, string now, CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || !Identifiers.IsValidDocumentId(docId))
        {
            return Invalid(entry, "Document op requires a valid document id.");
        }
        if (!catalog.TryGetCollection(entry.Collection, out var compiled))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }
        if (!TryParseSnapshotPayload(entry.Payload, out var doc, out var id, out var createdAt, out var updatedAt, out var data, out var error))
        {
            return Invalid(entry, error);
        }

        using (doc)
        {
            if (!string.Equals(id, docId, StringComparison.Ordinal))
            {
                return Invalid(entry, "Snapshot id does not match op document id.");
            }

            return await StageVersionedAsync(
                conn, tx, entry, docId,
                () => WriteElementSettlingOrphansAsync(conn, tx, catalog.Schemas, compiled, entry, id, createdAt, updatedAt, data, now, cancellationToken),
                now, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool TryParseSnapshotPayload(
        string json, out JsonDocument? doc, out string id, out string createdAt, out string updatedAt, out JsonElement data, out string error)
    {
        doc = null;
        id = createdAt = updatedAt = error = string.Empty;
        data = default;
        try
        {
            doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                && root.TryGetProperty("createdAt", out var createdEl) && createdEl.ValueKind == JsonValueKind.String
                && root.TryGetProperty("updatedAt", out var updatedEl) && updatedEl.ValueKind == JsonValueKind.String
                && root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            {
                id = idEl.GetString()!;
                createdAt = createdEl.GetString()!;
                updatedAt = updatedEl.GetString()!;
                data = dataEl;
                return true;
            }

            doc.Dispose();
            doc = null;
            error = "DocumentSnapshotPayload JSON was null or incomplete.";
            return false;
        }
        catch (JsonException ex)
        {
            doc?.Dispose();
            doc = null;
            error = ex.Message;
            return false;
        }
    }

    private static async ValueTask<ApplyRemoteOpOutcome> WriteElementSettlingOrphansAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, CompiledCollection compiled,
        OpLogEntry entry, string id, string createdAt, string updatedAt, JsonElement data, string now, CancellationToken cancellationToken)
    {
        var written = await WriteSnapshotElementAsync(conn, tx, schemas, compiled.Schema, compiled, entry, id, createdAt, updatedAt, data, now, 0, cancellationToken).ConfigureAwait(false);
        if (written is not RemoteOpDeferred)
        {
            return written;
        }

        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in data.EnumerateObject())
        {
            map[prop.Name] = prop.Value.Clone();
        }

        var settled = await SettleOrphanAsync(conn, tx, schemas, compiled.Schema, entry, new DocumentSnapshotPayload(id, createdAt, updatedAt, map), now, cancellationToken).ConfigureAwait(false);
        return settled switch
        {
            DocumentSnapshotPayload retry => await WriteSettlingOrphansAsync(conn, tx, schemas, compiled.Schema, entry, retry, now, cancellationToken).ConfigureAwait(false),
            ParentResurrected parent => MarkOtherRowsChanged(
                await WriteSettlingOrphansAsync(conn, tx, schemas, compiled.Schema, entry, parent.Child, now, cancellationToken).ConfigureAwait(false),
                true),
            ApplyRemoteOpOutcome outcome when outcome is RemoteOpDeferred => written,
            ApplyRemoteOpOutcome outcome => outcome,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDocumentDeleteAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, OpLogEntry entry, string now, CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || !Identifiers.IsValidDocumentId(docId))
        {
            return Invalid(entry, "Document op requires a valid document id.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }

        return EngineJson.ParseDocumentDelete(entry.Payload) switch
        {
            JsonParseFailed f => Invalid(entry, f.Message),
            DocumentDeletePayload payload when !string.Equals(payload.Id, docId, StringComparison.Ordinal) =>
                Invalid(entry, "Delete payload id does not match op document id."),
            DocumentDeletePayload => await StageVersionedAsync(
                conn, tx, entry, docId, () => DeleteDocumentAsync(conn, tx, schemas, schema, entry, docId, now, cancellationToken), now, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageVersionedAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, string docId, Func<ValueTask<ApplyRemoteOpOutcome>> applyWinner, string now, CancellationToken cancellationToken)
    {
        var version = await ReadDocVersionAsync(conn, tx, entry.Collection, docId, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord existing when !IncomingWins(entry, existing) =>
                await RecordSupersededAsync(conn, tx, entry, existing.Hlc, existing.OriginNode, now, cancellationToken).ConfigureAwait(false),
            DocVersionRecord => await applyWinner().ConfigureAwait(false),
            DocVersionMissing => await applyWinner().ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static bool IncomingWins(OpLogEntry entry, DocVersionRecord existing) =>
        entry.Hlc > existing.Hlc || (entry.Hlc == existing.Hlc && StringComparer.Ordinal.Compare(entry.OriginNode, existing.OriginNode) > 0);

    private static async ValueTask<ApplyRemoteOpOutcome> WriteSnapshotAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, CollectionDefinition schema,
        OpLogEntry entry, DocumentSnapshotPayload snapshot, string now, int replayDepth, CancellationToken cancellationToken) =>
        EngineJson.ParseElement(EngineJson.SerializeObject(snapshot.Data)) switch
        {
            JsonElement data => await WriteSnapshotElementAsync(conn, tx, schemas, schema, null, entry, snapshot.Id, snapshot.CreatedAt, snapshot.UpdatedAt, data, now, replayDepth, cancellationToken).ConfigureAwait(false),
            JsonParseFailed f => Invalid(entry, f.Message),
        };

    private static async ValueTask<ApplyRemoteOpOutcome> WriteSnapshotElementAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, CollectionDefinition schema, CompiledCollection? compiled,
        OpLogEntry entry, string id, string rawCreatedAt, string rawUpdatedAt, JsonElement data, string now, int replayDepth, CancellationToken cancellationToken)
    {
        if (!TryNormalizeTimestamp(rawCreatedAt, out var createdAt) || !TryNormalizeTimestamp(rawUpdatedAt, out var updatedAt))
        {
            return Invalid(entry, "Snapshot timestamps must be ISO-8601 date-time strings.");
        }

        var prepared = compiled is not null
            ? DocumentCodec.PrepareForWrite(compiled, id, data, isPartialUpdate: false, existingData: null, timeProvider: null)
            : DocumentCodec.PrepareForWrite(schema, id, data, isPartialUpdate: false, existingData: null);
        return prepared switch
        {
            DocumentValidationError err => Invalid(entry, err.Message),
            PreparedDocument doc => await UpsertSnapshotAsync(conn, tx, schemas, schema, entry, doc, createdAt, updatedAt, now, replayDepth, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> DeleteDocumentAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string docId,
        string now,
        CancellationToken cancellationToken)
    {
        if (await ArbitrateRestrictAsync(conn, tx, schemas, schema, entry, docId, now, cancellationToken).ConfigureAwait(false) is { } arbitrated)
        {
            return arbitrated;
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var captured = HasUniqueGroups(schema)
            ? await ReadDisplacedAsync(conn, tx, schema, docId, cancellationToken).ConfigureAwait(false)
            : new DisplacedRow(docId, []);
        if (captured is StorageFailure captureFailure)
        {
            return captureFailure;
        }

        var deleted = await DocumentEngine.RunWriteStepsAsync(
            [
                () => CleanCascadedChildrenAsync(conn, tx, schemas, schema.Name, docId, entry.Hlc, entry.OriginNode, cancellationToken),
                () => FtsIndex.RemoveAsync(conn, tx, schema.Name, docId, cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE id = @id;", [("@id", docId)], cancellationToken),
                () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, docId, entry.Hlc, entry.OriginNode, deleted: true, cancellationToken),
            ],
            0).ConfigureAwait(false);
        return await CompleteAsync(
            entry,
            deleted,
            async () => (captured is DisplacedRow { Groups.Count: > 0 } previous
                ? await ReinstateReleasedAsync(conn, tx, schemas, schema, previous, docId, now, cancellationToken).ConfigureAwait(false)
                : new RowsReinstated(0)) switch
            {
                StorageFailure failure => failure,
                RowsReinstated rows => MarkOtherRowsChanged(await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false), rows.Count > 0),
            }).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageMissingCollectionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var stale = await StaleIncarnationAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return stale ?? new RemoteOpDeferred(entry.OpId, $"Collection '{entry.Collection}' does not exist yet.");
    }

    private static async ValueTask<ApplyRemoteOpOutcome> CompleteAsync(
        OpLogEntry entry,
        SqliteWriteOutcome step,
        Func<ValueTask<ApplyRemoteOpOutcome>> next) => step switch
        {
            int => await next().ConfigureAwait(false),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteUniqueViolation u => Invalid(entry, u.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };

    private static async ValueTask<ApplyRemoteOpOutcome> CompleteSchemaAsync(
        OpLogEntry entry,
        DocumentEngine.SchemaDdlOutcome step,
        Func<ValueTask<ApplyRemoteOpOutcome>> next) => step switch
        {
            int => await next().ConfigureAwait(false),
            SchemaValidationError err => Invalid(entry, err.Message),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteUniqueViolation u => Invalid(entry, u.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };

    private static async ValueTask<ApplyRemoteOpOutcome> RecordAppliedAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, string now, CancellationToken cancellationToken)
    {
        var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return appended switch
        {
            OpLogEntry recorded => new RemoteOpApplied(entry.OpId, recorded.Seq, entry.Hlc),
            SqliteUniqueViolation => new RemoteOpDuplicate(entry.OpId),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> RecordSupersededAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, long existingHlc, string existingOrigin, string now, CancellationToken cancellationToken)
    {
        var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return appended switch
        {
            OpLogEntry recorded => await MarkSupersededAsync(conn, tx, entry.OpId, recorded.Seq, existingHlc, existingOrigin, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation => new RemoteOpDuplicate(entry.OpId),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> MarkSupersededAsync(
        SqliteConnection conn, SqliteTransaction tx, string opId, long seq, long existingHlc, string existingOrigin, CancellationToken cancellationToken)
    {
        var marked = await SqliteAdapter.ExecuteAsync(conn, tx, ReplicationSchema.MarkSupersededSql, [("@seq", seq)], cancellationToken).ConfigureAwait(false);
        return marked switch
        {
            int => new RemoteOpSuperseded(opId, seq, existingHlc, existingOrigin),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public static async ValueTask<OpPresenceOutcome> OpExistsAsync(
        SqliteConnection conn, SqliteTransaction tx, string opId, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn, tx, "SELECT 1 FROM _ts_oplog WHERE op_id = @opId LIMIT 1;", [("@opId", opId)], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<long> found => found.Count > 0,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DocVersionLookupOutcome> ReadDocVersionAsync(
        SqliteConnection conn, SqliteTransaction tx, string collection, string docId, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn, tx,
            "SELECT hlc, origin_node, deleted FROM _ts_doc_versions WHERE collection = @collection AND doc_id = @docId LIMIT 1;",
            [("@collection", collection), ("@docId", docId)],
            static reader => new DocVersionRecord(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) != 0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<DocVersionRecord> found when found.Count > 0 => found[0],
            IReadOnlyList<DocVersionRecord> => new DocVersionMissing(),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static string? FindMissingReference(
        string collectionName,
        IReadOnlyList<FieldDefinition>? fields,
        Dictionary<string, CollectionDefinition> schemas)
    {
        if (fields is null)
        {
            return null;
        }
        for (var i = 0; i < fields.Count; i++)
        {
            if (fields[i] is { Type: FieldType.Ref, RefCollection: { } target } &&
                !string.Equals(target, collectionName, StringComparison.Ordinal) &&
                !schemas.ContainsKey(target))
            {
                return target;
            }
        }
        return null;
    }

    private static bool TryNormalizeTimestamp(string raw, out string normalized)
    {
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            normalized = QueryCompiler.FormatTimestamp(parsed);
            return true;
        }
        normalized = string.Empty;
        return false;
    }

    private static RemoteOpInvalid Invalid(OpLogEntry entry, string reason) => new(entry.OpId, reason);
}
