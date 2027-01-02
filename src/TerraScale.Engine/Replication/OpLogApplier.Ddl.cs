using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    internal static bool MissingCreateTarget(OpLogEntry entry, Dictionary<string, CollectionDefinition> schemas) =>
        entry.Kind == OpLogKinds.CollectionCreate
        && EngineJson.ParseSchema(entry.Payload) is CollectionDefinition def
        && (FindMissingReference(def.Name, def.Fields, schemas) is not null
            || def.Relations?.Any(r => r is not null && !string.Equals(r.TargetCollection, def.Name, StringComparison.Ordinal) && !schemas.ContainsKey(r.TargetCollection)) == true);

    private static async ValueTask<ApplyRemoteOpOutcome> StageCollectionCreateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionHistory history,
        CollectionDefinition def,
        string now,
        bool compactStorage,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(def.Name, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Collection definition name does not match op collection.");
        }
        if (entry.Epoch is { } written && await EpochGateAsync(conn, tx, entry, written, history, now, cancellationToken).ConfigureAwait(false) is { } gated)
        {
            return gated;
        }
        if (schemas.ContainsKey(def.Name))
        {
            return await ResolveExistingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await DroppedAfterAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } dropped)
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
            new CreateCollectionRequest(def.Name, def.Mode, def.Fields, def.Indexes, def.Relations, def.Description, def.SearchUndeclared),
            schemas);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition schema => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCreateCollectionDdlAsync(conn, tx, schema, now, entry.Hlc, entry.OriginNode, cancellationToken, compactStorage).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageCollectionDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionHistory history,
        CollectionDropPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if ((entry.Epoch is not null || entry.Payload.Contains(EpochedMarker, StringComparison.Ordinal))
            && await StageEpochDropAsync(conn, tx, schemas, entry, history, now, cancellationToken).ConfigureAwait(false) is { } staged)
        {
            return staged;
        }
        if (!schemas.ContainsKey(entry.Collection))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await RecreatedAfterAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } recreated)
        {
            return recreated;
        }

        var ddl = await DocumentEngine.ApplyDropCollectionDdlAsync(conn, tx, schemas, entry.Collection, cancellationToken).ConfigureAwait(false);
        return await CompleteAsync(entry, ddl, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> DroppedAfterAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        if (entry.Epoch is { } written)
        {
            return await EpochlessDropAfterAsync(conn, tx, entry, written, history, create: true, now, cancellationToken).ConfigureAwait(false);
        }

        var latest = history.AnyDrop;
        return latest != CollectionEpoch.None && !IncomingWins(entry, new DocVersionRecord(latest.Hlc, latest.OriginNode))
            ? await RecordSupersededAsync(conn, tx, entry, latest.Hlc, latest.OriginNode, now, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private const string CreatedSinceDropSql = """
        SELECT EXISTS (SELECT 1 FROM _ts_oplog WHERE collection = @collection AND kind = @create
                AND (hlc, origin_node) > (@dropHlc, @dropOrigin) AND (hlc, origin_node) < (@hlc, @origin))
            OR EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE collection = @collection AND kind = @create
                AND (hlc, origin_node) > (@dropHlc, @dropOrigin) AND (hlc, origin_node) < (@hlc, @origin))
            OR EXISTS (SELECT 1 FROM _ts_dead_letters WHERE collection = @collection AND kind = @create
                AND (hlc, origin_node) > (@dropHlc, @dropOrigin) AND (hlc, origin_node) < (@hlc, @origin));
        """;

    private static async ValueTask<ApplyRemoteOpOutcome?> StaleIncarnationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        var latest = history.AnyDrop;
        if (latest == CollectionEpoch.None)
        {
            return null;
        }

        return IncomingWins(entry, new DocVersionRecord(latest.Hlc, latest.OriginNode))
            ? await SupersededByEarlierDropAsync(conn, tx, entry, new CollectionDropRecord(latest.Hlc, latest.OriginNode), now, cancellationToken).ConfigureAwait(false)
            : await RecordSupersededAsync(conn, tx, entry, latest.Hlc, latest.OriginNode, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> SupersededByEarlierDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionDropRecord dropped,
        string now,
        CancellationToken cancellationToken)
    {
        var created = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            CreatedSinceDropSql,
            [
                ("@collection", entry.Collection),
                ("@create", OpLogKinds.CollectionCreate),
                ("@dropHlc", dropped.Hlc),
                ("@dropOrigin", dropped.OriginNode),
                ("@hlc", entry.Hlc),
                ("@origin", entry.OriginNode),
            ],
            cancellationToken).ConfigureAwait(false);
        return created switch
        {
            SqliteScalarValue { Value: long flag } when flag != 0 => null,
            SqliteScalarValue => MarkEarlierDrop(await RecordSupersededAsync(conn, tx, entry, dropped.Hlc, dropped.OriginNode, now, cancellationToken).ConfigureAwait(false)),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static ApplyRemoteOpOutcome MarkEarlierDrop(ApplyRemoteOpOutcome outcome) => outcome switch
    {
        RemoteOpSuperseded superseded => superseded with { ByEarlierDrop = true },
        RemoteOpApplied applied => applied,
        RemoteOpDuplicate duplicate => duplicate,
        RemoteOpDeferred deferred => deferred,
        RemoteOpInvalid invalid => invalid,
        StorageFailure failure => failure,
    };

    private static async ValueTask<ApplyRemoteOpOutcome?> RecreatedAfterAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var version = await ReadCollectionVersionAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord created when created.Hlc > 0 && !IncomingWins(entry, created) =>
                await RecordSupersededAsync(conn, tx, entry, created.Hlc, created.OriginNode, now, cancellationToken).ConfigureAwait(false),
            DocVersionRecord => null,
            DocVersionMissing => null,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> ResolveExistingCollectionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var version = await ReadCollectionVersionAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord current when current.Hlc > 0 && !IncomingWins(entry, current) =>
                await RecordSupersededAsync(conn, tx, entry, current.Hlc, current.OriginNode, now, cancellationToken).ConfigureAwait(false),
            DocVersionRecord => await StampCollectionVersionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            DocVersionMissing => await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StampCollectionVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var stamped = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET hlc = @hlc, origin_node = @origin WHERE name = @name;",
            [("@hlc", entry.Hlc), ("@origin", entry.OriginNode), ("@name", entry.Collection)],
            cancellationToken).ConfigureAwait(false);
        return await CompleteAsync(entry, stamped, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<DocVersionLookupOutcome> ReadCollectionVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT hlc, origin_node FROM _ts_collections WHERE name = @name LIMIT 1;",
            [("@name", collection)],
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

    private static async ValueTask<ApplyRemoteOpOutcome> StageDropFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionHistory history,
        CollectionDropFieldPayload payload,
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
        if (!schema.Fields.Any(f => string.Equals(f.Name, payload.FieldName, StringComparison.Ordinal)))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        var validated = DocumentEngine.ValidateDropField(schemas, schema, payload.FieldName);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyDropFieldDdlAsync(conn, tx, schema, updated, payload.FieldName, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDropRelationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionHistory history,
        CollectionDropRelationPayload payload,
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

        var validated = DocumentEngine.ValidateDropRelation(schema, payload.RelationName);
        return validated switch
        {
            SchemaValidationError => await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCollectionMetadataAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageIndexCreateVersionedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        IndexCreatePayload payload,
        string now,
        bool compactStorage,
        CancellationToken cancellationToken)
    {
        var version = await ReadIndexVersionAsync(conn, tx, entry, payload.Index.Name, cancellationToken).ConfigureAwait(false);
        if (version is StorageFailure versionFailure)
        {
            return versionFailure;
        }
        if (version is DocVersionRecord existing && !IncomingWins(entry, existing))
        {
            return await RecordSupersededAsync(conn, tx, entry, existing.Hlc, existing.OriginNode, now, cancellationToken).ConfigureAwait(false);
        }

        var existingIndex = schema.Indexes.FirstOrDefault(i => string.Equals(i.Name, payload.Index.Name, StringComparison.Ordinal));
        if (existingIndex is not null && SameIndexDefinition(existingIndex, payload.Index))
        {
            var stamped = await UpsertIndexVersionAsync(conn, tx, entry, payload.Index.Name, dropped: false, cancellationToken).ConfigureAwait(false);
            return await CompleteAsync(entry, stamped, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
        }

        List<IndexDefinition> nextIndexes = existingIndex is null
            ? [.. schema.Indexes, payload.Index]
            : [.. schema.Indexes.Where(i => !string.Equals(i.Name, payload.Index.Name, StringComparison.Ordinal)), payload.Index];
        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, schema.Fields, nextIndexes, schema.Relations, schema.Description, schema.SearchUndeclared),
            schemas);
        if (validated is SchemaValidationError err)
        {
            return IsUnknownSchemaFieldError(err.Message) ? new RemoteOpDeferred(entry.OpId, err.Message) : Invalid(entry, err.Message);
        }

        var updated = validated switch
        {
            CollectionDefinition def => def,
            SchemaValidationError => schema,
        };
        if (existingIndex is not null)
        {
            var withoutOld = schema with { Indexes = schema.Indexes.Where(i => !string.Equals(i.Name, payload.Index.Name, StringComparison.Ordinal)).ToArray() };
            var droppedOld = await DocumentEngine.ApplyDropIndexDdlAsync(conn, tx, withoutOld, payload.Index.Name, now, cancellationToken, compactStorage).ConfigureAwait(false);
            if (droppedOld is not int)
            {
                return await CompleteAsync(entry, droppedOld, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
            }
        }

        return await CompleteSchemaAsync(
            entry,
            await DocumentEngine.ApplyCreateIndexDdlAsync(conn, tx, updated, payload.Index, now, cancellationToken, compactStorage).ConfigureAwait(false),
            async () => await CompleteAsync(
                entry,
                await UpsertIndexVersionAsync(conn, tx, entry, payload.Index.Name, dropped: false, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageIndexDropVersionedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        IndexDropPayload payload,
        string now,
        bool compactStorage,
        CancellationToken cancellationToken)
    {
        var version = await ReadIndexVersionAsync(conn, tx, entry, payload.IndexName, cancellationToken).ConfigureAwait(false);
        if (version is StorageFailure versionFailure)
        {
            return versionFailure;
        }
        if (version is DocVersionRecord existing && !IncomingWins(entry, existing))
        {
            return await RecordSupersededAsync(conn, tx, entry, existing.Hlc, existing.OriginNode, now, cancellationToken).ConfigureAwait(false);
        }

        var remaining = schema.Indexes.Where(i => !string.Equals(i.Name, payload.IndexName, StringComparison.Ordinal)).ToArray();
        if (remaining.Length == schema.Indexes.Count)
        {
            var stamped = await UpsertIndexVersionAsync(conn, tx, entry, payload.IndexName, dropped: true, cancellationToken).ConfigureAwait(false);
            return await CompleteAsync(entry, stamped, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
        }

        var updated = schema with { Indexes = remaining };
        var ddl = await DocumentEngine.ApplyDropIndexDdlAsync(conn, tx, updated, payload.IndexName, now, cancellationToken, compactStorage).ConfigureAwait(false);
        return await CompleteAsync(
            entry,
            ddl,
            async () => await CompleteAsync(
                entry,
                await UpsertIndexVersionAsync(conn, tx, entry, payload.IndexName, dropped: true, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static bool SameIndexDefinition(IndexDefinition left, IndexDefinition right) =>
        left.Unique == right.Unique
        && left.Fields.Count == right.Fields.Count
        && left.Fields.SequenceEqual(right.Fields, StringComparer.Ordinal);

    private static async ValueTask<DocVersionLookupOutcome> ReadIndexVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string indexName,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            ReplicationSchema.SelectIndexVersionSql,
            [
                ("@collection", entry.Collection),
                ("@epochHlc", entry.Epoch?.Hlc ?? 0L),
                ("@epochOrigin", entry.Epoch?.OriginNode ?? string.Empty),
                ("@indexName", indexName),
            ],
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

    private static ValueTask<SqliteWriteOutcome> UpsertIndexVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string indexName,
        bool dropped,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            ReplicationSchema.UpsertIndexVersionSql,
            [
                ("@collection", entry.Collection),
                ("@epochHlc", entry.Epoch?.Hlc ?? 0L),
                ("@epochOrigin", entry.Epoch?.OriginNode ?? string.Empty),
                ("@indexName", indexName),
                ("@hlc", entry.Hlc),
                ("@origin", entry.OriginNode),
                ("@dropped", dropped ? 1L : 0L),
            ],
            cancellationToken);
}
