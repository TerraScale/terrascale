using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly record struct DocVersionRecord(long Hlc, string OriginNode);

internal readonly record struct DocVersionMissing;

internal readonly union DocVersionLookupOutcome(DocVersionRecord, DocVersionMissing, StorageFailure);

internal readonly record struct CollectionDropRecord(long Hlc, string OriginNode);

internal readonly record struct CollectionNeverDropped;

internal readonly union CollectionDropLookupOutcome(CollectionDropRecord, CollectionNeverDropped, StorageFailure);

internal readonly union OpPresenceOutcome(bool, StorageFailure);

internal static class OpLogApplier
{
    public static bool IsKnownKind(string? kind) =>
        kind is OpLogKinds.CollectionCreate
            or OpLogKinds.CollectionAddField
            or OpLogKinds.CollectionAddRelation
            or OpLogKinds.IndexCreate
            or OpLogKinds.IndexDrop
            or OpLogKinds.CollectionDrop
            or OpLogKinds.DocumentInsert
            or OpLogKinds.DocumentUpdate
            or OpLogKinds.DocumentUpsert
            or OpLogKinds.DocumentDelete;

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

    public static async ValueTask<ApplyRemoteOpOutcome> StageAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var presence = await OpExistsAsync(conn, tx, entry.OpId, cancellationToken).ConfigureAwait(false);
        return presence switch
        {
            bool exists when exists => new RemoteOpDuplicate(entry.OpId),
            bool => await StageNewAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageNewAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var loaded = await DocumentEngine.LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas => await StageKindAsync(conn, tx, schemas, entry, now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageKindAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        if (entry.Kind == OpLogKinds.CollectionCreate)
        {
            var parsed = EngineJson.ParseSchema(entry.Payload);
            return parsed switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDefinition def => await StageCollectionCreateAsync(conn, tx, schemas, entry, def, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionAddField)
        {
            var parsed = EngineJson.ParseCollectionAddField(entry.Payload);
            return parsed switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionAddFieldPayload payload => await StageAddFieldAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionAddRelation)
        {
            var parsed = EngineJson.ParseCollectionAddRelation(entry.Payload);
            return parsed switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionAddRelationPayload payload => await StageAddRelationAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.IndexCreate)
        {
            var parsed = EngineJson.ParseIndexCreate(entry.Payload);
            return parsed switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                IndexCreatePayload payload => await StageIndexCreateAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.IndexDrop)
        {
            var parsed = EngineJson.ParseIndexDrop(entry.Payload);
            return parsed switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                IndexDropPayload payload => await StageIndexDropAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.CollectionDrop)
        {
            var parsed = EngineJson.ParseCollectionDrop(entry.Payload);
            return parsed switch
            {
                JsonParseFailed f => Invalid(entry, f.Message),
                CollectionDropPayload payload => await StageCollectionDropAsync(conn, tx, schemas, entry, payload, now, cancellationToken).ConfigureAwait(false),
            };
        }
        if (entry.Kind == OpLogKinds.DocumentDelete)
        {
            return await StageDocumentDeleteAsync(conn, tx, schemas, entry, now, cancellationToken).ConfigureAwait(false);
        }
        return await StageDocumentWriteAsync(conn, tx, schemas, entry, now, cancellationToken).ConfigureAwait(false);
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
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (FindMissingReference(def.Name, def.Fields, schemas) is { } missing)
        {
            return new RemoteOpDeferred(entry.OpId, $"Referenced collection '{missing}' does not exist yet.");
        }

        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(def.Name, def.Mode, def.Fields, def.Indexes, def.Relations),
            schemas);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition schema => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCreateCollectionDdlAsync(conn, tx, schema, now, cancellationToken).ConfigureAwait(false),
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

        var ddl = await DocumentEngine.ApplyDropCollectionDdlAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return await CompleteAsync(entry, ddl, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDocumentWriteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || !Identifiers.IsValidDocumentId(docId))
        {
            return Invalid(entry, "Document op requires a valid document id.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        var parsed = EngineJson.ParseDocumentSnapshot(entry.Payload);
        return parsed switch
        {
            JsonParseFailed f => Invalid(entry, f.Message),
            DocumentSnapshotPayload snapshot when !string.Equals(snapshot.Id, docId, StringComparison.Ordinal) =>
                Invalid(entry, "Snapshot id does not match op document id."),
            DocumentSnapshotPayload snapshot => await StageVersionedAsync(
                conn,
                tx,
                entry,
                docId,
                () => WriteSnapshotAsync(conn, tx, schema, entry, snapshot, now, cancellationToken),
                now,
                cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDocumentDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || !Identifiers.IsValidDocumentId(docId))
        {
            return Invalid(entry, "Document op requires a valid document id.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        var parsed = EngineJson.ParseDocumentDelete(entry.Payload);
        return parsed switch
        {
            JsonParseFailed f => Invalid(entry, f.Message),
            DocumentDeletePayload payload when !string.Equals(payload.Id, docId, StringComparison.Ordinal) =>
                Invalid(entry, "Delete payload id does not match op document id."),
            DocumentDeletePayload => await StageVersionedAsync(
                conn,
                tx,
                entry,
                docId,
                () => DeleteDocumentAsync(conn, tx, schema, entry, docId, now, cancellationToken),
                now,
                cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageVersionedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string docId,
        Func<ValueTask<ApplyRemoteOpOutcome>> applyWinner,
        string now,
        CancellationToken cancellationToken)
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
        entry.Hlc > existing.Hlc ||
        (entry.Hlc == existing.Hlc && StringComparer.Ordinal.Compare(entry.OriginNode, existing.OriginNode) > 0);

    private static async ValueTask<ApplyRemoteOpOutcome> WriteSnapshotAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        DocumentSnapshotPayload snapshot,
        string now,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeTimestamp(snapshot.CreatedAt, out var createdAt) || !TryNormalizeTimestamp(snapshot.UpdatedAt, out var updatedAt))
        {
            return Invalid(entry, "Snapshot timestamps must be ISO-8601 date-time strings.");
        }

        var element = EngineJson.ParseElement(EngineJson.SerializeObject(snapshot.Data));
        var prepared = element switch
        {
            JsonElement data => DocumentCodec.PrepareForWrite(schema, snapshot.Id, data, isPartialUpdate: false, existingData: null),
            JsonParseFailed f => (PrepareDocumentOutcome)new DocumentValidationError(f.Message),
        };
        return prepared switch
        {
            DocumentValidationError err => Invalid(entry, err.Message),
            PreparedDocument doc => await UpsertSnapshotAsync(conn, tx, schema, entry, doc, createdAt, updatedAt, now, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> UpsertSnapshotAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        PreparedDocument prepared,
        string createdAt,
        string updatedAt,
        string now,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var columns = new List<string> { "id", "_created_at", "_updated_at" };
        var values = new List<string> { "@id", "@created", "@updated" };
        var parameters = new List<(string Name, object? Value)>
        {
            ("@id", prepared.Id),
            ("@created", createdAt),
            ("@updated", updatedAt),
        };

        if (schema.Mode == CollectionMode.Schemaless)
        {
            columns.Add("_data");
            values.Add("@data");
            parameters.Add(("@data", prepared.FullDataJson));
        }
        else
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                var pName = $"@c{i}";
                columns.Add(Identifiers.Quote(Identifiers.FieldColumn(field.Name)));
                values.Add(pName);
                parameters.Add((pName, prepared.Columns.GetValueOrDefault(field.Name)));
            }
            if (schema.Mode == CollectionMode.Hybrid)
            {
                columns.Add("_extra");
                values.Add("@extra");
                parameters.Add(("@extra", prepared.ExtraJson));
            }
        }

        var updates = columns.Skip(1).Select(static c => $"{c} = excluded.{c}");
        var sql = $"INSERT INTO {table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", values)}) " +
                  $"ON CONFLICT(id) DO UPDATE SET {string.Join(", ", updates)};";

        var written = await DocumentEngine.RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, sql, parameters, cancellationToken),
                () => DocumentEngine.SyncFtsAsync(conn, tx, schema.Name, prepared.Id, prepared.SearchText, cancellationToken),
                () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, prepared.Id, entry.Hlc, entry.OriginNode, deleted: false, cancellationToken),
            ],
            0).ConfigureAwait(false);
        return await CompleteAsync(entry, written, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> DeleteDocumentAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        string docId,
        string now,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));
        var deleted = await DocumentEngine.RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE id = @id;", [("@id", docId)], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {fts} WHERE doc_id = @id;", [("@id", docId)], cancellationToken),
                () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, docId, entry.Hlc, entry.OriginNode, deleted: true, cancellationToken),
            ],
            0).ConfigureAwait(false);
        return await CompleteAsync(entry, deleted, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageMissingCollectionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var drop = await FindLatestDropAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return drop switch
        {
            CollectionDropRecord dropped => await RecordSupersededAsync(conn, tx, entry, dropped.Hlc, dropped.OriginNode, now, cancellationToken).ConfigureAwait(false),
            CollectionNeverDropped => new RemoteOpDeferred(entry.OpId, $"Collection '{entry.Collection}' does not exist yet."),
            StorageFailure f => f,
        };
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
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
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
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        long existingHlc,
        string existingOrigin,
        string now,
        CancellationToken cancellationToken)
    {
        var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return appended switch
        {
            OpLogEntry recorded => new RemoteOpSuperseded(entry.OpId, recorded.Seq, existingHlc, existingOrigin),
            SqliteUniqueViolation => new RemoteOpDuplicate(entry.OpId),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<OpPresenceOutcome> OpExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string opId,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT 1 FROM _ts_oplog WHERE op_id = @opId LIMIT 1;",
            [("@opId", opId)],
            static reader => reader.GetInt64(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<long> found => found.Count > 0,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DocVersionLookupOutcome> ReadDocVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string docId,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT hlc, origin_node FROM _ts_doc_versions WHERE collection = @collection AND doc_id = @docId LIMIT 1;",
            [("@collection", collection), ("@docId", docId)],
            static reader => new DocVersionRecord(reader.GetInt64(0), reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<DocVersionRecord> found when found.Count > 0 => found[0],
            IReadOnlyList<DocVersionRecord> => new DocVersionMissing(),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<CollectionDropLookupOutcome> FindLatestDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT hlc, origin_node FROM _ts_oplog WHERE collection = @collection AND kind = @kind ORDER BY hlc DESC, origin_node DESC LIMIT 1;",
            [("@collection", collection), ("@kind", OpLogKinds.CollectionDrop)],
            static reader => new CollectionDropRecord(reader.GetInt64(0), reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<CollectionDropRecord> found when found.Count > 0 => found[0],
            IReadOnlyList<CollectionDropRecord> => new CollectionNeverDropped(),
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
