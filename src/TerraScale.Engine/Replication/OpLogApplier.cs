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

internal readonly union OpPresenceOutcome(bool, StorageFailure);

internal readonly union ExistingOpIdsOutcome(HashSet<string>, StorageFailure);

internal static partial class OpLogApplier
{
    private static readonly string InsertOpLogOnlySql = $"""
        INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin)
        VALUES (@opId, @origin, @hlc, @kind, @collection, @docId, {OpLogPayload.Insert("@kind", "@payload")}, @createdAt, @epochHlc, @epochOrigin)
        RETURNING seq;
        """;

    public static bool IsKnownKind(string? kind) =>
        kind is OpLogKinds.Queue or OpLogKinds.CollectionCreate
            or OpLogKinds.CollectionAddField
            or OpLogKinds.CollectionDescriptionSet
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
        if (string.IsNullOrWhiteSpace(entry.OpId)) { return new RemoteOpInvalid(string.Empty, "Op id is required."); }
        if (string.IsNullOrWhiteSpace(entry.OriginNode)) { return new RemoteOpInvalid(entry.OpId, "Origin node is required."); }
        if (entry.Hlc < 0) { return new RemoteOpInvalid(entry.OpId, "HLC must be non-negative."); }
        if (!IsKnownKind(entry.Kind)) { return new RemoteOpInvalid(entry.OpId, $"Unknown op kind '{entry.Kind}'."); }
        if (!Identifiers.IsValidName(entry.Collection)) { return new RemoteOpInvalid(entry.OpId, "Collection name is invalid."); }
        if (entry.Payload is null || entry.CreatedAt is null) { return new RemoteOpInvalid(entry.OpId, "Payload and createdAt are required."); }
        return ValidateEpoch(entry);
    }

    public static ValueTask<ApplyRemoteOpOutcome> StageNewAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledSchemaCatalog catalog, OpLogEntry entry,
        CollectionHistoryCache? histories, string now, string nodeId, CancellationToken cancellationToken, bool compactStorage = false) =>
        StageNewAsync(conn, tx, catalog, entry, histories, now, nodeId, watermarks: null, cancellationToken, compactStorage);

    public static async ValueTask<ApplyRemoteOpOutcome> StageNewAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledSchemaCatalog catalog, OpLogEntry entry,
        CollectionHistoryCache? histories, string now, string nodeId, WatermarkAccumulator? watermarks, CancellationToken cancellationToken, bool compactStorage = false)
    {
        if (entry.Kind == OpLogKinds.Queue) { return await StageQueueAsync(conn, tx, entry, now, nodeId, watermarks, compactStorage, cancellationToken).ConfigureAwait(false); }
        var history = await ReadHistoryAsync(conn, tx, entry.Collection, histories, cancellationToken).ConfigureAwait(false);
        return history switch
        {
            CollectionHistory read => await StageKindAsync(conn, tx, catalog, entry, read, now, watermarks, compactStorage, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageKindAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledSchemaCatalog catalog, OpLogEntry entry,
        CollectionHistory history, string now, WatermarkAccumulator? watermarks, bool compactStorage, CancellationToken cancellationToken)
    {
        var schemas = catalog.Schemas;
        if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            return await StageDocumentWriteAsync(conn, tx, catalog, entry, history, now, watermarks, compactStorage, cancellationToken).ConfigureAwait(false);
        }
        if (entry.Kind == OpLogKinds.DocumentDelete)
        {
            return await StageDocumentDeleteAsync(conn, tx, catalog, entry, history, now, cancellationToken).ConfigureAwait(false);
        }
        if (entry.Kind == OpLogKinds.DatabaseDelete)
        {
            return await StageDatabaseDeleteAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        return entry.Kind switch
        {
            OpLogKinds.CollectionCreate => EngineJson.ParseSchema(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDefinition def => await StageCollectionCreateAsync(conn, tx, schemas, entry, history, def, now, compactStorage, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.CollectionAddField => EngineJson.ParseCollectionAddField(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionAddFieldPayload payload => await StageAddFieldAsync(conn, tx, schemas, entry, history, payload, now, compactStorage, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.CollectionDescriptionSet => EngineJson.ParseCollectionDescription(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDescriptionPayload payload => await StageDescriptionAsync(conn, tx, schemas, entry, history, payload, now, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.CollectionAddRelation => EngineJson.ParseCollectionAddRelation(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionAddRelationPayload payload => await StageAddRelationAsync(conn, tx, schemas, entry, history, payload, now, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.IndexCreate => EngineJson.ParseIndexCreate(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                IndexCreatePayload payload => await StageIndexCreateAsync(conn, tx, schemas, entry, history, payload, now, compactStorage, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.IndexDrop => EngineJson.ParseIndexDrop(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                IndexDropPayload payload => await StageIndexDropAsync(conn, tx, schemas, entry, history, payload, now, compactStorage, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.CollectionDrop => EngineJson.ParseCollectionDrop(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropPayload payload => await StageCollectionDropAsync(conn, tx, schemas, entry, history, payload, now, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.CollectionDropField => EngineJson.ParseCollectionDropField(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropFieldPayload payload => await StageDropFieldAsync(conn, tx, schemas, entry, history, payload, now, cancellationToken).ConfigureAwait(false),
            },
            OpLogKinds.CollectionDropRelation => EngineJson.ParseCollectionDropRelation(entry.Payload) switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropRelationPayload payload => await StageDropRelationAsync(conn, tx, schemas, entry, history, payload, now, cancellationToken).ConfigureAwait(false),
            },
            _ => await StageDocumentWriteAsync(conn, tx, catalog, entry, history, now, watermarks, compactStorage, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageAddFieldAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry, CollectionHistory history, CollectionAddFieldPayload payload, string now, bool compactStorage, CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal)) { return Invalid(entry, "Payload collection does not match op collection."); }
        if (!schemas.TryGetValue(entry.Collection, out var schema)) { return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false); }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation) { return staleIncarnation; }
        if (schema.Fields.Any(f => string.Equals(f.Name, payload.Field.Name, StringComparison.Ordinal))) { return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false); }
        if (schema.Mode == CollectionMode.Schemaless) { return Invalid(entry, "Cannot add typed SQL columns to a Schemaless collection."); }
        if (payload.Field.Required && payload.Field.DefaultValue is null) { return Invalid(entry, "New Required fields on an existing collection must provide a defaultValue."); }
        if (payload.Field.Type == FieldType.Ref && payload.Field.DefaultValue is not null) { return Invalid(entry, "Ref fields added to an existing collection cannot declare a defaultValue."); }
        if (FindMissingReference(schema.Name, [payload.Field], schemas) is { } missing) { return new RemoteOpDeferred(entry.OpId, $"Referenced collection '{missing}' does not exist yet."); }

        var validated = DocumentEngine.ValidateAddField(schemas, schema, payload.Field);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyAddFieldDdlAsync(conn, tx, updated, payload.Field, now, cancellationToken, compactStorage).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageAddRelationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionHistory history,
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
            return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false);
        }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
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
            new CreateCollectionRequest(schema.Name, schema.Mode, schema.Fields, schema.Indexes, nextRelations, schema.Description, schema.SearchUndeclared),
            schemas);
        return validated switch
        {
            SchemaValidationError err when IsUnknownSchemaFieldError(err.Message) => new RemoteOpDeferred(entry.OpId, err.Message),
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCollectionMetadataAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageIndexCreateAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry, CollectionHistory history, IndexCreatePayload payload, string now, bool compactStorage, CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal)) { return Invalid(entry, "Payload collection does not match op collection."); }
        if (!schemas.TryGetValue(entry.Collection, out var schema)) { return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false); }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation) { return staleIncarnation; }

        return await StageIndexCreateVersionedAsync(conn, tx, schemas, schema, entry, payload, now, compactStorage, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageIndexDropAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry, CollectionHistory history, IndexDropPayload payload, string now, bool compactStorage, CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal)) { return Invalid(entry, "Payload collection does not match op collection."); }
        if (!schemas.TryGetValue(entry.Collection, out var schema)) { return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false); }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation) { return staleIncarnation; }

        return await StageIndexDropVersionedAsync(conn, tx, schema, entry, payload, now, compactStorage, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDocumentWriteAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledSchemaCatalog catalog, OpLogEntry entry,
        CollectionHistory history, string now, WatermarkAccumulator? watermarks, bool compactStorage, CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || !Identifiers.IsValidDocumentId(docId)) { return Invalid(entry, "Document op requires a valid document id."); }
        if (!catalog.TryGetCollection(entry.Collection, out var compiled)) { return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false); }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation) { return staleIncarnation; }
        if (!TryParseSnapshotPayload(entry.Payload, out var doc, out var id, out var createdAt, out var updatedAt, out var data, out var error)) { return Invalid(entry, error); }

        using (doc)
        {
            if (!string.Equals(id, docId, StringComparison.Ordinal)) { return Invalid(entry, "Snapshot id does not match op document id."); }

            return await StageVersionedAsync(
                conn, tx, entry, docId,
                async previous => await UndoAfterWriteAsync(
                    conn, tx, catalog.Schemas, entry, docId, previous, createdAt, now,
                    await WriteElementSettlingOrphansAsync(conn, tx, catalog.Schemas, compiled, entry, id, createdAt, updatedAt, data, now, previous is null, watermarks, compactStorage, cancellationToken).ConfigureAwait(false),
                    cancellationToken).ConfigureAwait(false),
                now, cancellationToken,
                mark => OutlivesParentDeleteAsync(conn, tx, compiled.Schema, entry, docId, mark, data, cancellationToken)).ConfigureAwait(false);
        }
    }

    internal static bool TryParseSnapshotPayload(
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
        OpLogEntry entry, string id, string createdAt, string updatedAt, JsonElement data, string now, bool isNewDoc, WatermarkAccumulator? watermarks, bool compactStorage, CancellationToken cancellationToken)
    {
        var written = await WriteSnapshotElementAsync(conn, tx, schemas, compiled.Schema, compiled, entry, id, createdAt, updatedAt, data, now, 0, isNewDoc, watermarks, compactStorage, cancellationToken).ConfigureAwait(false);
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
            DocumentSnapshotPayload retry => await WriteSettlingOrphansAsync(conn, tx, schemas, compiled.Schema, entry, retry, now, compactStorage, cancellationToken).ConfigureAwait(false),
            ParentResurrected parent => WithResurrection(
                await WriteSettlingOrphansAsync(conn, tx, schemas, compiled.Schema, entry, parent.Child, now, compactStorage, cancellationToken).ConfigureAwait(false),
                parent.Undone),
            ApplyRemoteOpOutcome outcome when outcome is RemoteOpDeferred => written,
            ApplyRemoteOpOutcome outcome => outcome,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDocumentDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        OpLogEntry entry,
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || !Identifiers.IsValidDocumentId(docId))
        {
            return Invalid(entry, "Document op requires a valid document id.");
        }
        if (!catalog.TryGetCollection(entry.Collection, out var compiled))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false);
        }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }

        return EngineJson.ParseDocumentDelete(entry.Payload) switch
        {
            JsonParseFailed f => Invalid(entry, f.Message),
            DocumentDeletePayload payload when !string.Equals(payload.Id, docId, StringComparison.Ordinal) =>
                Invalid(entry, "Delete payload id does not match op document id."),
            DocumentDeletePayload => await StageVersionedAsync(
                conn, tx, entry, docId, _ => DeleteDocumentAsync(conn, tx, catalog, compiled, entry, docId, now, cancellationToken), now, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageVersionedAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, string docId, Func<DocVersionRecord?, ValueTask<ApplyRemoteOpOutcome>> applyWinner, string now, CancellationToken cancellationToken,
        Func<DocVersionRecord, ValueTask<OpPresenceOutcome>>? outlivesMark = null)
    {
        var version = await ReadDocVersionAsync(conn, tx, entry.Collection, docId, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord { Deleted: true } mark when !IncomingWins(entry, mark) && outlivesMark is not null =>
                await outlivesMark(mark).ConfigureAwait(false) switch
                {
                    true => await KeepTurnedAwayAsync(conn, tx, entry, mark, await applyWinner(mark).ConfigureAwait(false), cancellationToken).ConfigureAwait(false),
                    false => await SupersedeVersionedAsync(conn, tx, entry, mark, now, cancellationToken).ConfigureAwait(false),
                    StorageFailure failure => failure,
                },
            DocVersionRecord existing when !IncomingWins(entry, existing) =>
                await SupersedeVersionedAsync(conn, tx, entry, existing, now, cancellationToken).ConfigureAwait(false),
            DocVersionRecord existing => await applyWinner(existing).ConfigureAwait(false),
            DocVersionMissing => await applyWinner(null).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> SupersedeVersionedAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, DocVersionRecord existing, string now, CancellationToken cancellationToken)
    {
        if (existing.Deleted && await NoteTurnedAwayAsync(conn, tx, entry, existing, cancellationToken).ConfigureAwait(false) is { } failure)
        {
            return failure;
        }

        return await RecordSupersededAsync(conn, tx, entry, existing.Hlc, existing.OriginNode, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> KeepTurnedAwayAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, DocVersionRecord mark, ApplyRemoteOpOutcome outcome, CancellationToken cancellationToken) =>
        outcome is RemoteOpSuperseded && await NoteTurnedAwayAsync(conn, tx, entry, mark, cancellationToken).ConfigureAwait(false) is { } failure ? failure : outcome;

    internal static bool IncomingWins(OpLogEntry entry, DocVersionRecord existing) =>
        entry.Hlc > existing.Hlc || (entry.Hlc == existing.Hlc && StringComparer.Ordinal.Compare(entry.OriginNode, existing.OriginNode) > 0);

    private static async ValueTask<ApplyRemoteOpOutcome> WriteSnapshotAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, CollectionDefinition schema,
        OpLogEntry entry, DocumentSnapshotPayload snapshot, string now, int replayDepth, CancellationToken cancellationToken, bool compactStorage = false) =>
        EngineJson.ParseElement(EngineJson.SerializeObject(snapshot.Data)) switch
        {
            JsonElement data => await WriteSnapshotElementAsync(conn, tx, schemas, schema, null, entry, snapshot.Id, snapshot.CreatedAt, snapshot.UpdatedAt, data, now, replayDepth, isNewDoc: false, watermarks: null, compactStorage, cancellationToken).ConfigureAwait(false),
            JsonParseFailed f => Invalid(entry, f.Message),
        };

    private static async ValueTask<ApplyRemoteOpOutcome> WriteSnapshotElementAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, CollectionDefinition schema, CompiledCollection? compiled,
        OpLogEntry entry, string id, string rawCreatedAt, string rawUpdatedAt, JsonElement data, string now, int replayDepth, bool isNewDoc, WatermarkAccumulator? watermarks, bool compactStorage, CancellationToken cancellationToken)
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
            DocumentValidationError err when IsUnknownSchemaFieldError(err.Message) && HasUnknownValidSchemaField(schema, data) =>
                new RemoteOpDeferred(entry.OpId, err.Message),
            DocumentValidationError err => Invalid(entry, err.Message),
            PreparedDocument doc => await UpsertSnapshotAsync(conn, tx, schemas, schema, compiled, entry, doc, createdAt, updatedAt, now, replayDepth, isNewDoc, watermarks, compactStorage, cancellationToken).ConfigureAwait(false),
        };
    }

    internal static bool IsUnknownSchemaFieldError(string message) =>
        message.Contains("Unknown field '", StringComparison.Ordinal)
        && message.Contains("' on strict Schema collection '", StringComparison.Ordinal);

    private static bool HasUnknownValidSchemaField(CollectionDefinition schema, JsonElement data)
    {
        if (schema.Mode != CollectionMode.Schema || data.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        foreach (var prop in data.EnumerateObject())
        {
            if (prop.Name is "id" or "createdAt" or "updatedAt")
            {
                continue;
            }
            if (!schema.Fields.Any(f => string.Equals(f.Name, prop.Name, StringComparison.Ordinal)))
            {
                return Identifiers.IsValidName(prop.Name);
            }
        }
        return false;
    }

    private static async ValueTask<ApplyRemoteOpOutcome> DeleteDocumentAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        OpLogEntry entry,
        string docId,
        string now,
        CancellationToken cancellationToken)
    {
        var schema = compiled.Schema;
        if (await ArbitrateRestrictAsync(conn, tx, catalog, schema, entry, docId, now, cancellationToken).ConfigureAwait(false) is { } arbitrated)
        {
            return arbitrated;
        }

        var captured = compiled.HasUniqueGroups
            ? await ReadDisplacedAsync(conn, tx, schema, docId, cancellationToken).ConfigureAwait(false)
            : new DisplacedRow(docId, []);
        if (captured is StorageFailure captureFailure)
        {
            return captureFailure;
        }

        var deleted = await DocumentEngine.RunWriteStepsAsync(
            [
                () => DeleteReplicatedRowAsync(conn, tx, catalog.DeleteChildren, schema.Name, docId, entry.Hlc, entry.OriginNode, cancellationToken),
                () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, docId, entry.Hlc, entry.OriginNode, deleted: true, cancellationToken),
            ],
            0).ConfigureAwait(false);
        return await CompleteAsync(
            entry,
            deleted,
            async () => (captured is DisplacedRow { Groups.Count: > 0 } previous
                ? await ReinstateReleasedAsync(conn, tx, catalog.Schemas, schema, previous, docId, now, cancellationToken).ConfigureAwait(false)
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
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        var stale = await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false);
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
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };

    private static ValueTask<ApplyRemoteOpOutcome> RecordAppliedAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, string now, CancellationToken cancellationToken) =>
        RecordAppliedAsync(conn, tx, entry, now, watermarks: null, cancellationToken);

    private static async ValueTask<ApplyRemoteOpOutcome> RecordAppliedAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, string now, WatermarkAccumulator? watermarks, CancellationToken cancellationToken)
    {
        if (watermarks is not null && !string.Equals(entry.Kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal))
        {
            var inserted = await SqliteAdapter.ScalarAsync(
                conn, tx, InsertOpLogOnlySql,
                [
                    ("@opId", entry.OpId), ("@origin", entry.OriginNode), ("@hlc", entry.Hlc),
                    ("@kind", entry.Kind), ("@collection", entry.Collection), ("@docId", entry.DocId),
                    ("@payload", entry.Payload), ("@createdAt", entry.CreatedAt),
                    ("@epochHlc", entry.Epoch?.Hlc), ("@epochOrigin", entry.Epoch?.OriginNode),
                ],
                cancellationToken).ConfigureAwait(false);
            if (inserted is SqliteScalarValue { Value: long seq })
            {
                watermarks.Record(entry.OriginNode, seq, entry.Hlc);
                return new RemoteOpApplied(entry.OpId, seq, entry.Hlc);
            }
            return inserted switch
            {
                SqliteScalarValue => new StorageFailure("Op log insert did not return a sequence number."),
                SqliteUniqueViolation => new RemoteOpDuplicate(entry.OpId),
                SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
                SqliteConstraintViolation c => Invalid(entry, c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }

        var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return appended switch
        {
            OpLogEntry recorded => new RemoteOpApplied(entry.OpId, recorded.Seq, entry.Hlc),
            SqliteUniqueViolation => new RemoteOpDuplicate(entry.OpId),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public static async ValueTask<OpPresenceOutcome> OpExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string opId,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn, tx, "SELECT 1 FROM _ts_oplog WHERE op_id = @opId LIMIT 1;", [("@opId", opId)], static reader => reader.GetInt64(0), cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<long> found => found.Count > 0,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public static async ValueTask<ExistingOpIdsOutcome> ReadExistingOpIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<OpLogEntry> entries,
        int start,
        int end,
        CancellationToken cancellationToken)
    {
        const int chunkLimit = 400;
        var seen = new HashSet<string>(end - start, StringComparer.Ordinal);
        var candidates = new List<string>(end - start);
        for (var i = start; i < end; i++)
        {
            if (entries[i] is { OpId.Length: > 0 } entry && seen.Add(entry.OpId))
            {
                candidates.Add(entry.OpId);
            }
        }

        var existing = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset < candidates.Count; offset += chunkLimit)
        {
            var count = Math.Min(chunkLimit, candidates.Count - offset);
            var parameters = new List<(string Name, object? Value)>(count);
            var names = new string[count];
            for (var i = 0; i < count; i++)
            {
                names[i] = $"@op{i}";
                parameters.Add((names[i], candidates[offset + i]));
            }

            var found = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                $"SELECT op_id FROM _ts_oplog WHERE op_id IN ({string.Join(", ", names)});",
                parameters,
                static reader => reader.GetString(0),
                cancellationToken).ConfigureAwait(false);
            switch (found)
            {
                case IReadOnlyList<string> rows:
                    existing.UnionWith(rows);
                    break;
                case SqliteBusy b:
                    return StorageFailure.Busy(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
            }
        }

        return existing;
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
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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

    internal static bool TryNormalizeTimestamp(string raw, out string normalized)
    {
        if (IsCanonicalIsoUtcTimestamp(raw.AsSpan()))
        {
            normalized = raw;
            return true;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            normalized = QueryCompiler.FormatTimestamp(parsed);
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    private static bool IsCanonicalIsoUtcTimestamp(ReadOnlySpan<char> s)
    {
        if (s.Length != 28 || s[4] != '-' || s[7] != '-' || s[10] != 'T' || s[13] != ':' || s[16] != ':' || s[19] != '.' || s[27] != 'Z')
        {
            return false;
        }

        if (!TryParseDigits4(s, 0, out var year) || year < 1
            || !TryParseDigits2(s, 5, out var month) || month is < 1 or > 12
            || !TryParseDigits2(s, 8, out var day) || day < 1 || (day > 28 && day > DateTime.DaysInMonth(year, month))
            || !TryParseDigits2(s, 11, out var hour) || hour > 23
            || !TryParseDigits2(s, 14, out var minute) || minute > 59
            || !TryParseDigits2(s, 17, out var second) || second > 59)
        {
            return false;
        }

        for (var i = 20; i < 27; i++)
        {
            if ((uint)(s[i] - '0') > 9u) { return false; }
        }

        return true;
    }

    private static bool TryParseDigits2(ReadOnlySpan<char> s, int offset, out int value)
    {
        var d0 = (uint)(s[offset] - '0');
        var d1 = (uint)(s[offset + 1] - '0');
        if (d0 > 9u || d1 > 9u) { value = 0; return false; }
        value = (int)((d0 * 10u) + d1);
        return true;
    }

    private static bool TryParseDigits4(ReadOnlySpan<char> s, int offset, out int value)
    {
        var d0 = (uint)(s[offset] - '0');
        var d1 = (uint)(s[offset + 1] - '0');
        var d2 = (uint)(s[offset + 2] - '0');
        var d3 = (uint)(s[offset + 3] - '0');
        if (d0 > 9u || d1 > 9u || d2 > 9u || d3 > 9u) { value = 0; return false; }
        value = (int)((d0 * 1000u) + (d1 * 100u) + (d2 * 10u) + d3);
        return true;
    }

    private static RemoteOpInvalid Invalid(OpLogEntry entry, string reason) => new(entry.OpId, reason);
}
