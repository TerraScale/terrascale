using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private const int MaxRestrictChildren = 1000;

    private const string MarkedByOtherDocumentSql = """
        SELECT EXISTS (
                SELECT 1 FROM _ts_oplog m
                WHERE m.origin_node = @markOrigin AND m.hlc = @markHlc AND m.doc_id IS NOT NULL AND (m.collection, m.doc_id) <> (@collection, @docId))
           AND NOT EXISTS (
                SELECT 1 FROM _ts_oplog o
                WHERE o.collection = @collection AND o.doc_id = @docId AND (o.hlc, o.origin_node) > (@hlc, @origin));
        """;

    private const string RemovedByDeleteSql = """
        SELECT EXISTS (
                SELECT 1 FROM _ts_oplog d
                WHERE d.origin_node = @markOrigin AND d.hlc = @markHlc AND d.kind = 'doc_delete' AND d.collection = @collection AND d.doc_id = @docId)
            OR EXISTS (
                SELECT 1 FROM _ts_doc_versions v
                WHERE v.collection = @collection AND v.doc_id = @docId AND v.deleted = 1 AND v.hlc = @markHlc AND v.origin_node = @markOrigin)
            OR EXISTS (
                SELECT 1 FROM _ts_oplog d
                JOIN _ts_delete_effects e ON e.parent_collection = d.collection AND e.parent_id = d.doc_id AND e.delete_hlc = d.hlc AND e.delete_origin = d.origin_node
                JOIN _ts_doc_versions v ON v.collection = e.child_collection AND v.doc_id = e.child_id
                WHERE d.origin_node = @markOrigin AND d.hlc = @markHlc AND d.kind = 'doc_delete'
                  AND e.child_collection = @collection AND e.child_id = @docId AND e.field = ''
                  AND (v.hlc, v.origin_node) > (@markHlc, @markOrigin));
        """;

    private readonly record struct OrphanChild(string Id, long Hlc, string OriginNode);

    private static async ValueTask<ApplyRemoteOpOutcome> WriteSettlingOrphansAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        DocumentSnapshotPayload snapshot,
        string now,
        bool compactStorage,
        CancellationToken cancellationToken)
    {
        var current = snapshot;
        var resurrected = false;
        DeleteUndone? undone = null;
        for (var attempt = 0; attempt <= schema.Fields.Count; attempt++)
        {
            var written = await WriteSnapshotAsync(conn, tx, schemas, schema, entry, current, now, 0, cancellationToken, compactStorage).ConfigureAwait(false);
            if (written is not RemoteOpDeferred)
            {
                return resurrected ? WithResurrection(written, undone) : written;
            }

            var settled = await SettleOrphanAsync(conn, tx, schemas, schema, entry, current, now, cancellationToken).ConfigureAwait(false);
            switch (settled)
            {
                case DocumentSnapshotPayload retry:
                    current = retry;
                    continue;
                case ParentResurrected parent:
                    current = parent.Child;
                    resurrected = true;
                    undone = parent.Undone;
                    continue;
                case ApplyRemoteOpOutcome outcome when outcome is RemoteOpDeferred:
                    return written;
                case ApplyRemoteOpOutcome outcome:
                    return outcome;
            }
        }

        return new RemoteOpDeferred(entry.OpId, "Foreign key references could not be settled.");
    }

    private readonly record struct ParentResurrected(DocumentSnapshotPayload Child, DeleteUndone? Undone);

    private readonly union OrphanSettlement(DocumentSnapshotPayload, ParentResurrected, ApplyRemoteOpOutcome);

    private static async ValueTask<OrphanSettlement> SettleOrphanAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        DocumentSnapshotPayload snapshot,
        string now,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field is not { Type: FieldType.Ref, RefCollection: { } target }
                || !schemas.TryGetValue(target, out var parentSchema)
                || !snapshot.Data.TryGetValue(field.Name, out var value)
                || value.ValueKind != JsonValueKind.String
                || value.GetString() is not { } parentId)
            {
                continue;
            }

            var present = await RowExistsAsync(conn, tx, target, parentId, cancellationToken).ConfigureAwait(false);
            switch (present)
            {
                case StorageFailure f:
                    return (ApplyRemoteOpOutcome)f;
                case bool exists when exists:
                    continue;
                case bool:
                    break;
            }

            var version = await ReadDocVersionAsync(conn, tx, target, parentId, cancellationToken).ConfigureAwait(false);
            switch (version)
            {
                case StorageFailure f:
                    return (ApplyRemoteOpOutcome)f;
                case DocVersionMissing:
                    continue;
                case DocVersionRecord { Deleted: false }:
                    continue;
                case DocVersionRecord parent:
                    return await SettleDeletedParentAsync(conn, tx, schemas, parentSchema, field, entry, snapshot, parentId, parent, now, cancellationToken).ConfigureAwait(false);
            }
        }

        return (ApplyRemoteOpOutcome)new RemoteOpDeferred(entry.OpId, "Referenced document does not exist yet.");
    }

    private static async ValueTask<OrphanSettlement> SettleDeletedParentAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition parentSchema,
        FieldDefinition field,
        OpLogEntry entry,
        DocumentSnapshotPayload snapshot,
        string parentId,
        DocVersionRecord parent,
        string now,
        CancellationToken cancellationToken)
    {
        if (field.OnDelete == OnDeleteAction.SetNull)
        {
            var stamp = TryNormalizeTimestamp(snapshot.UpdatedAt, out var normalized) ? normalized : snapshot.UpdatedAt;
            var keptRef = await NoteOrphanAsync(
                conn, tx, parentSchema.Name, parentId, parent, entry, field.Name, parentId, null,
                new DocVersionRecord(entry.Hlc, entry.OriginNode), stamp, cancellationToken).ConfigureAwait(false);
            return keptRef is { } refFailure ? (ApplyRemoteOpOutcome)refFailure : WithNulledField(snapshot, field.Name);
        }

        if (field.OnDelete == OnDeleteAction.Restrict && IncomingWins(entry, parent))
        {
            return await ResurrectParentAsync(conn, tx, schemas, parentSchema, entry, parent, parentId, snapshot, now, cancellationToken).ConfigureAwait(false);
        }

        if (field.OnDelete == OnDeleteAction.Restrict
            && await EnsureDeletedParentHeaderAsync(conn, tx, parentSchema.Name, parentId, parent, cancellationToken).ConfigureAwait(false) is { } headerFailure)
        {
            return (ApplyRemoteOpOutcome)headerFailure;
        }

        if (field.OnDelete is OnDeleteAction.Cascade or OnDeleteAction.Restrict)
        {
            var (markHlc, markOrigin) = Later(entry.Hlc, entry.OriginNode, parent.Hlc, parent.OriginNode);
            var payload = System.Text.Encoding.UTF8.GetString(
                EngineJson.SerializeDocumentSnapshotUtf8(snapshot.Id, snapshot.CreatedAt, snapshot.UpdatedAt, snapshot.Data).Utf8Json);
            var kept = await NoteOrphanAsync(
                conn, tx, parentSchema.Name, parentId, parent, entry, string.Empty, null, payload,
                new DocVersionRecord(markHlc, markOrigin), null, cancellationToken).ConfigureAwait(false);
            if (kept is { } keptFailure)
            {
                return (ApplyRemoteOpOutcome)keptFailure;
            }
        }

        return await SupersedeOrphanAsync(conn, tx, schemas, entry, parent, now, cancellationToken).ConfigureAwait(false);
    }

    private static DocumentSnapshotPayload WithNulledField(DocumentSnapshotPayload snapshot, string fieldName)
    {
        var data = new Dictionary<string, JsonElement>(snapshot.Data, StringComparer.Ordinal)
        {
            [fieldName] = EngineJson.ToElement(null),
        };
        var previous = QueryCompiler.ParseTimestamp(snapshot.UpdatedAt);
        var next = DateTimeOffset.FromUnixTimeMilliseconds(previous.ToUnixTimeMilliseconds() + 1);
        return snapshot with { Data = data, UpdatedAt = QueryCompiler.FormatTimestamp(next) };
    }

    private static async ValueTask<OrphanSettlement> SupersedeOrphanAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        DocVersionRecord parent,
        string now,
        CancellationToken cancellationToken)
    {
        var parentNewer = !IncomingWins(entry, parent);
        var hlc = parentNewer ? parent.Hlc : entry.Hlc;
        var origin = parentNewer ? parent.OriginNode : entry.OriginNode;
        var removed = false;
        if (entry.DocId is { } docId)
        {
            var present = await RowExistsAsync(conn, tx, entry.Collection, docId, cancellationToken).ConfigureAwait(false);
            if (present is StorageFailure readFailure)
            {
                return (ApplyRemoteOpOutcome)readFailure;
            }

            removed = present is true;
            if (removed)
            {
                var deleted = await DeleteReplicatedRowAsync(conn, tx, DeleteChildEdge.Build(schemas), entry.Collection, docId, hlc, origin, cancellationToken).ConfigureAwait(false);
                if (MapSavepointFailure(entry, deleted) is { } deleteFailure)
                {
                    return deleteFailure;
                }
            }
            else
            {
                var followed = await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    FollowNewerMarkSql,
                    [("@collection", entry.Collection), ("@docId", docId), ("@hlc", hlc), ("@origin", origin), ("@payload", entry.Payload)],
                    cancellationToken).ConfigureAwait(false);
                if (EffectFailure(followed, $"Delete records of '{entry.Collection}/{docId}' could not follow its newer mark.") is { } followFailure)
                {
                    return (ApplyRemoteOpOutcome)followFailure;
                }
            }

            var marked = await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                MarkCascadedVersionSql,
                [("@collection", entry.Collection), ("@docId", docId), ("@hlc", hlc), ("@origin", origin)],
                cancellationToken).ConfigureAwait(false);
            if (marked is not int)
            {
                return (ApplyRemoteOpOutcome)new StorageFailure($"Orphaned op '{entry.OpId}' could not record its tombstone.");
            }
        }

        var outcome = await RecordSupersededAsync(conn, tx, entry, parent.Hlc, parent.OriginNode, now, cancellationToken).ConfigureAwait(false);
        return outcome is RemoteOpSuperseded superseded ? superseded with { DisplacedDocument = removed } : outcome;
    }

    private static async ValueTask<OpPresenceOutcome> OutlivesParentDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        string docId,
        DocVersionRecord mark,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        var marked = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            MarkedByOtherDocumentSql,
            [
                ("@markHlc", mark.Hlc), ("@markOrigin", mark.OriginNode), ("@collection", entry.Collection), ("@docId", docId),
                ("@hlc", entry.Hlc), ("@origin", entry.OriginNode),
            ],
            static reader => reader.GetInt64(0) != 0,
            cancellationToken).ConfigureAwait(false);
        switch (marked)
        {
            case SqliteBusy b:
                return StorageFailure.Busy(b.Detail);
            case SqliteStorageFailure f:
                return new StorageFailure(f.Detail);
            case IReadOnlyList<bool> found when found.Count == 0 || !found[0]:
                return false;
            case IReadOnlyList<bool>:
                break;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i] is not { Type: FieldType.Ref, RefCollection: { } target } field
                || !data.TryGetProperty(field.Name, out var value)
                || value.ValueKind != JsonValueKind.String
                || value.GetString() is not { } parentId)
            {
                continue;
            }

            var removed = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                RemovedByDeleteSql,
                [("@markHlc", mark.Hlc), ("@markOrigin", mark.OriginNode), ("@collection", target), ("@docId", parentId)],
                static reader => reader.GetInt64(0) != 0,
                cancellationToken).ConfigureAwait(false);
            switch (removed)
            {
                case SqliteBusy b:
                    return StorageFailure.Busy(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
                case IReadOnlyList<bool> found when found.Count > 0 && found[0]:
                    return false;
                case IReadOnlyList<bool>:
                    continue;
            }
        }

        return true;
    }

    private static async ValueTask<OrphanSettlement> ResurrectParentAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition parentSchema,
        OpLogEntry entry,
        DocVersionRecord parent,
        string parentId,
        DocumentSnapshotPayload childSnapshot,
        string now,
        CancellationToken cancellationToken)
    {
        var latest = await ReadLatestParentWriteAsync(conn, tx, parentSchema.Name, parentId, cancellationToken).ConfigureAwait(false);
        var candidate = latest switch
        {
            IReadOnlyList<OpLogEntry> found when found.Count > 0 => found[0],
            IReadOnlyList<OpLogEntry> => null,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (candidate is null || EngineJson.ParseDocumentSnapshot(candidate.Payload) is not DocumentSnapshotPayload parentSnapshot)
        {
            return latest switch
            {
                SqliteBusy b => (ApplyRemoteOpOutcome)new StorageFailure(b.Detail),
                SqliteStorageFailure f => (ApplyRemoteOpOutcome)new StorageFailure(f.Detail),
                IReadOnlyList<OpLogEntry> => (ApplyRemoteOpOutcome)new RemoteOpDeferred(entry.OpId, "Deleted parent has no snapshot to restore."),
            };
        }

        var restored = await WriteSnapshotAsync(conn, tx, schemas, parentSchema, candidate, parentSnapshot, now, 1, cancellationToken).ConfigureAwait(false);
        return restored switch
        {
            RemoteOpApplied => await UndoAndSupersedeParentDeletesAsync(conn, tx, schemas, parentSchema, parentId, parent, parentSnapshot.CreatedAt, childSnapshot, now, cancellationToken).ConfigureAwait(false),
            RemoteOpSuperseded => await SupersedeOrphanAsync(conn, tx, schemas, entry, parent, now, cancellationToken).ConfigureAwait(false),
            RemoteOpInvalid => await SupersedeOrphanAsync(conn, tx, schemas, entry, parent, now, cancellationToken).ConfigureAwait(false),
            RemoteOpDuplicate => await SupersedeOrphanAsync(conn, tx, schemas, entry, parent, now, cancellationToken).ConfigureAwait(false),
            RemoteOpDeferred deferred => (ApplyRemoteOpOutcome)new RemoteOpDeferred(entry.OpId, deferred.Reason),
            StorageFailure failure => (ApplyRemoteOpOutcome)failure,
        };
    }

    private static async ValueTask<SqliteQueryOutcome<OpLogEntry>> ReadLatestParentWriteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string docId,
        CancellationToken cancellationToken)
    {
        var history = await ReadHistoryAsync(conn, tx, collection, null, cancellationToken).ConfigureAwait(false);
        return history switch
        {
            CollectionHistory read => await SqliteAdapter.QueryAsync(
                conn,
                tx,
                $"""
                SELECT o.seq, o.op_id, o.origin_node, o.hlc, o.kind, o.collection, o.doc_id, {OpLogPayload.ReadAliased}, o.created_at, o.epoch_hlc, o.epoch_origin
                FROM _ts_oplog o
                WHERE o.collection = @collection AND o.doc_id = @docId AND o.kind IN (@insert, @update, @upsert)
                  AND {InCurrentIncarnationSql("o")}
                ORDER BY o.hlc DESC, o.origin_node DESC LIMIT 1;
                """,
                [
                    .. IncarnationParameters(read),
                    ("@collection", collection),
                    ("@docId", docId),
                    ("@insert", OpLogKinds.DocumentInsert),
                    ("@update", OpLogKinds.DocumentUpdate),
                    ("@upsert", OpLogKinds.DocumentUpsert),
                ],
                static reader => ReadStoredEntry(reader),
                cancellationToken).ConfigureAwait(false),
            StorageFailure f => new SqliteStorageFailure(f.Detail),
        };
    }

    private static async ValueTask<OrphanSettlement> UndoAndSupersedeParentDeletesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition parentSchema,
        string parentId,
        DocVersionRecord tombstone,
        string createdAt,
        DocumentSnapshotPayload childSnapshot,
        string now,
        CancellationToken cancellationToken)
    {
        var undo = await UndoOverruledDeleteAsync(conn, tx, schemas, parentSchema.Name, parentId, tombstone, createdAt, 0, now, cancellationToken).ConfigureAwait(false);
        if (undo is StorageFailure undoFailure)
        {
            return (ApplyRemoteOpOutcome)undoFailure;
        }

        var undone = undo is DeleteUndone done ? done : DeleteUndone.None;
        var superseded = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_oplog SET superseded = 1 WHERE collection = @collection AND doc_id = @docId AND kind = @delete;",
            [("@collection", parentSchema.Name), ("@docId", parentId), ("@delete", OpLogKinds.DocumentDelete)],
            cancellationToken).ConfigureAwait(false);
        return superseded is int
            ? new ParentResurrected(childSnapshot, undone)
            : (ApplyRemoteOpOutcome)new StorageFailure("Restored parent delete op could not be superseded.");
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> ArbitrateRestrictAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledSchemaCatalog catalog,
        CollectionDefinition parentSchema,
        OpLogEntry entry,
        string parentId,
        string now,
        CancellationToken cancellationToken)
    {
        var losers = new List<(string Collection, string Id)>();
        var loserEdges = new List<(CollectionDefinition Child, string Field)>();
        foreach (var child in catalog.Schemas.Values)
        {
            for (var f = 0; f < child.Fields.Count; f++)
            {
                var field = child.Fields[f];
                if (field is not { Type: FieldType.Ref, OnDelete: OnDeleteAction.Restrict }
                    || !string.Equals(field.RefCollection, parentSchema.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                var children = await ReadRestrictChildrenAsync(conn, tx, child.Name, field.Name, parentId, cancellationToken).ConfigureAwait(false);
                switch (children)
                {
                    case SqliteBusy b:
                        return new StorageFailure(b.Detail);
                    case SqliteStorageFailure s:
                        return new StorageFailure(s.Detail);
                    case IReadOnlyList<OrphanChild> rows:
                        for (var i = 0; i < rows.Count; i++)
                        {
                            if (IncomingWins(entry, new DocVersionRecord(rows[i].Hlc, rows[i].OriginNode)))
                            {
                                if (i == 0)
                                {
                                    loserEdges.Add((child, field.Name));
                                }

                                losers.Add((child.Name, rows[i].Id));
                                continue;
                            }

                            return await RecordSupersededAsync(conn, tx, entry, rows[i].Hlc, rows[i].OriginNode, now, cancellationToken).ConfigureAwait(false);
                        }

                        break;
                }
            }
        }

        if (loserEdges.Count > 0
            && await CaptureRestrictLosersAsync(conn, tx, parentSchema, parentId, entry, loserEdges, cancellationToken).ConfigureAwait(false) is { } captureFailure)
        {
            return captureFailure;
        }

        for (var i = 0; i < losers.Count; i++)
        {
            var (collection, id) = losers[i];
            var removed = await DocumentEngine.RunWriteStepsAsync(
                [
                    () => DeleteReplicatedRowAsync(conn, tx, catalog.DeleteChildren, collection, id, entry.Hlc, entry.OriginNode, cancellationToken),
                    () => SqliteAdapter.ExecuteAsync(
                        conn,
                        tx,
                        MarkCascadedVersionSql,
                        [("@collection", collection), ("@docId", id), ("@hlc", entry.Hlc), ("@origin", entry.OriginNode)],
                        cancellationToken),
                ],
                0).ConfigureAwait(false);
            if (removed is not int)
            {
                return await CompleteAsync(entry, removed, () => ValueTask.FromResult<ApplyRemoteOpOutcome>(new RemoteOpDeferred(entry.OpId, "Restrict child removal failed."))).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async ValueTask<SqliteQueryOutcome<OrphanChild>> ReadRestrictChildrenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string childCollection,
        string fieldName,
        string parentId,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(childCollection));
        var column = Identifiers.Quote(Identifiers.FieldColumn(fieldName));
        return await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"""
            SELECT c.id, COALESCE(v.hlc, 0), COALESCE(v.origin_node, '')
            FROM {table} c
            LEFT JOIN _ts_doc_versions v ON v.collection = @collection AND v.doc_id = c.id
            WHERE c.{column} = @parent
            ORDER BY COALESCE(v.hlc, 0) DESC
            LIMIT @limit;
            """,
            [("@collection", childCollection), ("@parent", parentId), ("@limit", MaxRestrictChildren)],
            static reader => new OrphanChild(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)),
            cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<OpPresenceOutcome> RowExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        string id,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(collection));
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT 1 FROM {table} WHERE id = @id LIMIT 1;",
            [("@id", id)],
            static reader => reader.GetInt64(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<long> found => found.Count > 0,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
