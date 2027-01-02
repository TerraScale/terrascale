using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly record struct DeleteUndone(int Restored, int Skipped, IReadOnlyCollection<string> Collections, bool Waiting = false)
{
    public static DeleteUndone None => new(0, 0, []);
}

internal readonly union DeleteUndoOutcome(DeleteUndone, StorageFailure);

public static class DeleteUndoCounters
{
    private static long _restored;
    private static long _skipped;

    public static long RestoredChildren => Interlocked.Read(ref _restored);

    public static long SkippedChildren => Interlocked.Read(ref _skipped);

    internal static void Add(DeleteUndone undone)
    {
        if (undone.Restored > 0) { Interlocked.Add(ref _restored, undone.Restored); }
        if (undone.Skipped > 0) { Interlocked.Add(ref _skipped, undone.Skipped); }
    }
}

internal static partial class OpLogApplier
{
    private const int MaxUndoDepth = 16;

    private const int EffectChunk = 256;

    public const string ForgetAllDeleteEffectsSql = "DELETE FROM _ts_delete_effects;";

    public const string ForgetCollectionDeleteEffectsSql = "DELETE FROM _ts_delete_effects WHERE parent_collection = @collection OR child_collection = @collection;";

    public const string ForgetDeleteEffectsSql = """
        DELETE FROM _ts_delete_effects
        WHERE (parent_collection = @collection AND parent_id = @docId)
           OR (child_collection = @collection AND child_id = @docId);
        """;

    private const string InsertEffectsSql = """
        INSERT INTO _ts_delete_effects (
            parent_collection, parent_id, delete_hlc, delete_origin, child_collection, child_id, field,
            depth, ref_id, snapshot, child_hlc, child_origin, mark_hlc, mark_origin, stamp)
        SELECT @parentCollection, @parentId, @deleteHlc, @deleteOrigin,
               j.value ->> 'c', j.value ->> 'i', j.value ->> 'f', j.value ->> 'd', j.value ->> 'r', j.value ->> 's',
               j.value ->> 'h', j.value ->> 'o', j.value ->> 'mh', j.value ->> 'mo', j.value ->> 't'
        FROM json_each(@rows) j
        WHERE true
        ON CONFLICT DO NOTHING;
        """;

    private const string ReadHeaderSql = """
        SELECT stamp FROM _ts_delete_effects
        WHERE parent_collection = @collection AND parent_id = @docId AND delete_hlc = @hlc AND delete_origin = @origin
          AND child_collection = '' AND child_id = '' AND field = ''
        LIMIT 1;
        """;

    private const string ReadEffectsSql = """
        SELECT child_collection, child_id, field, ref_id, snapshot, child_hlc, child_origin, mark_hlc, mark_origin, stamp
        FROM _ts_delete_effects
        WHERE parent_collection = @collection AND parent_id = @docId AND delete_hlc = @hlc AND delete_origin = @origin
          AND child_collection <> ''
        ORDER BY depth, child_collection, child_id, field;
        """;

    private const string ForgetParentEffectsSql = """
        DELETE FROM _ts_delete_effects WHERE parent_collection = @collection AND parent_id = @docId;
        """;

    private const string NoteTurnedAwaySql = """
        UPDATE _ts_delete_effects SET snapshot = @snapshot, child_hlc = @hlc, child_origin = @origin
        WHERE (parent_collection, parent_id, delete_hlc, delete_origin) IN (
                SELECT d.collection, d.doc_id, d.hlc, d.origin_node FROM _ts_oplog d
                WHERE d.origin_node = @markOrigin AND d.hlc = @markHlc AND d.kind = 'doc_delete' AND d.doc_id IS NOT NULL)
          AND child_collection = @collection AND child_id = @docId AND field = ''
          AND mark_hlc = @markHlc AND mark_origin = @markOrigin
          AND (child_hlc < @hlc OR (child_hlc = @hlc AND child_origin < @origin));
        """;

    private const string NoteTurnedAwayBelowOrphanSql = """
        UPDATE _ts_delete_effects SET snapshot = @snapshot, child_hlc = @hlc, child_origin = @origin
        WHERE child_collection = @collection AND child_id = @docId AND field = '' AND child_id <> ''
          AND mark_hlc = @markHlc AND mark_origin = @markOrigin
          AND (child_hlc < @hlc OR (child_hlc = @hlc AND child_origin < @origin))
          AND EXISTS (
                SELECT 1 FROM _ts_oplog m
                WHERE m.origin_node = @markOrigin AND m.hlc = @markHlc AND m.doc_id IS NOT NULL
                  AND ((m.collection = _ts_delete_effects.parent_collection AND m.doc_id = _ts_delete_effects.parent_id)
                    OR EXISTS (
                        SELECT 1 FROM _ts_delete_effects e
                        WHERE e.parent_collection = m.collection AND e.parent_id = m.doc_id AND e.delete_hlc = m.hlc AND e.delete_origin = m.origin_node
                          AND e.child_collection = _ts_delete_effects.parent_collection AND e.child_id = _ts_delete_effects.parent_id AND e.field = ''
                          AND e.child_collection <> '')));
        """;

    private const string FollowNewerMarkSql = """
        UPDATE OR IGNORE _ts_delete_effects SET delete_hlc = @hlc, delete_origin = @origin
        WHERE parent_collection = @collection AND parent_id = @docId
          AND (delete_hlc, delete_origin) IN (
                SELECT v.hlc, v.origin_node FROM _ts_doc_versions v
                JOIN _ts_delete_effects h ON h.parent_collection = v.collection AND h.parent_id = v.doc_id AND h.delete_hlc = v.hlc AND h.delete_origin = v.origin_node
                WHERE v.collection = @collection AND v.doc_id = @docId AND v.deleted = 1 AND (v.hlc, v.origin_node) < (@hlc, @origin)
                  AND h.child_collection = '' AND h.child_id = '' AND h.field = '' AND h.stamp = json_extract(@payload, '$.createdAt'));
        """;

    private const string NoteOrphanSql = """
        INSERT INTO _ts_delete_effects (
            parent_collection, parent_id, delete_hlc, delete_origin, child_collection, child_id, field,
            depth, ref_id, snapshot, child_hlc, child_origin, mark_hlc, mark_origin, stamp)
        SELECT h.parent_collection, h.parent_id, h.delete_hlc, h.delete_origin, @childCollection, @childId, @field,
               1, @refId, @snapshot, @hlc, @origin, @markHlc, @markOrigin, @stamp
        FROM _ts_delete_effects h
        WHERE h.parent_collection = @collection AND h.parent_id = @docId AND h.delete_hlc = @deleteHlc AND h.delete_origin = @deleteOrigin
          AND h.child_collection = '' AND h.child_id = '' AND h.field = ''
        ON CONFLICT DO UPDATE SET
            mark_hlc = excluded.mark_hlc,
            mark_origin = excluded.mark_origin,
            snapshot = CASE WHEN (excluded.child_hlc, excluded.child_origin) > (child_hlc, child_origin) THEN excluded.snapshot ELSE snapshot END,
            stamp = CASE WHEN (excluded.child_hlc, excluded.child_origin) > (child_hlc, child_origin) THEN excluded.stamp ELSE stamp END,
            child_origin = CASE WHEN (excluded.child_hlc, excluded.child_origin) > (child_hlc, child_origin) THEN excluded.child_origin ELSE child_origin END,
            child_hlc = MAX(child_hlc, excluded.child_hlc);
        """;

    private readonly record struct EffectRow(
        string ChildCollection, string ChildId, string Field, string? RefId, string? Snapshot,
        long ChildHlc, string ChildOrigin, long MarkHlc, string MarkOrigin, string? Stamp);

    internal sealed class DeleteEffects(string parentCollection, string parentId, long deleteHlc, string deleteOrigin)
    {
        private readonly List<EffectRow> _rows = [];
        private readonly List<int> _depths = [];

        public int Count => _rows.Count;

        public List<(string Name, object? Value)> Parameters() =>
            [("@parentCollection", parentCollection), ("@parentId", parentId), ("@deleteHlc", deleteHlc), ("@deleteOrigin", deleteOrigin)];

        public List<(string Name, object? Value)> Parameters(DeleteChildEdge edge, string parent, int depth)
        {
            var parameters = Parameters();
            parameters.Add(("@childCollection", edge.Child.Name));
            parameters.Add(("@field", edge.Field));
            parameters.Add(("@parent", parent));
            parameters.Add(("@depth", depth));
            return parameters;
        }

        public void Cascade(string childCollection, string childId, int depth, string snapshot, long hlc, string origin)
        {
            var (markHlc, markOrigin) = Later(hlc, origin, deleteHlc, deleteOrigin);
            Add(new EffectRow(childCollection, childId, string.Empty, null, snapshot, hlc, origin, markHlc, markOrigin, null), depth);
        }


        private void Add(EffectRow row, int depth)
        {
            _rows.Add(row);
            _depths.Add(depth);
        }

        public async ValueTask<SqliteWriteOutcome> SaveAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken cancellationToken)
        {
            var saved = 0;
            for (var start = 0; start < _rows.Count; start += EffectChunk)
            {
                var written = await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    InsertEffectsSql,
                    [
                        ("@parentCollection", parentCollection), ("@parentId", parentId), ("@deleteHlc", deleteHlc), ("@deleteOrigin", deleteOrigin),
                        ("@rows", Serialize(start, Math.Min(_rows.Count, start + EffectChunk))),
                    ],
                    cancellationToken).ConfigureAwait(false);
                if (written is not int count) { return written; }
                saved += count;
            }

            return saved;
        }

        private string Serialize(int start, int end)
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>(256 * (end - start));
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                for (var i = start; i < end; i++)
                {
                    var row = _rows[i];
                    writer.WriteStartObject();
                    writer.WriteString("c", row.ChildCollection);
                    writer.WriteString("i", row.ChildId);
                    writer.WriteString("f", row.Field);
                    writer.WriteNumber("d", _depths[i]);
                    if (row.RefId is { } refId) { writer.WriteString("r", refId); } else { writer.WriteNull("r"); }
                    if (row.Snapshot is { } snapshot) { writer.WriteString("s", snapshot); } else { writer.WriteNull("s"); }
                    writer.WriteNumber("h", row.ChildHlc);
                    writer.WriteString("o", row.ChildOrigin);
                    writer.WriteNumber("mh", row.MarkHlc);
                    writer.WriteString("mo", row.MarkOrigin);
                    if (row.Stamp is { } stamp) { writer.WriteString("t", stamp); } else { writer.WriteNull("t"); }
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    private static (long Hlc, string Origin) Later(long hlc, string origin, long otherHlc, string otherOrigin) =>
        hlc > otherHlc || (hlc == otherHlc && StringComparer.Ordinal.Compare(origin, otherOrigin) > 0) ? (hlc, origin) : (otherHlc, otherOrigin);

    internal static async ValueTask<SqliteWriteOutcome> CaptureBulkSetNullAsync(
        SqliteConnection conn, SqliteTransaction tx, CompiledCollection compiled, IReadOnlyList<string> ids, long firstHlc, string origin, CancellationToken cancellationToken)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(48 * ids.Count + 2);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var i = 0; i < ids.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("i", ids[i]);
                writer.WriteNumber("h", firstHlc + i);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        List<(string Name, object? Value)> parameters =
            [("@parentCollection", compiled.Schema.Name), ("@deleteOrigin", origin), ("@parents", System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan))];
        var header = await SqliteAdapter.ExecuteAsync(conn, tx, DeleteEffectSql.HeaderBulk(compiled.QuotedTable), parameters, cancellationToken).ConfigureAwait(false);
        if (header is not int)
        {
            return header;
        }

        foreach (var edge in compiled.DeleteChildren)
        {
            List<(string Name, object? Value)> edgeParameters = [.. parameters, ("@childCollection", edge.Child.Name), ("@field", edge.Field)];
            var captured = await SqliteAdapter.ExecuteAsync(conn, tx, edge.CaptureSetNullBulkSql, edgeParameters, cancellationToken).ConfigureAwait(false);
            if (captured is not int)
            {
                return captured;
            }
        }

        return 0;
    }

    private static async ValueTask<SqliteQueryOutcome<(string Id, string Snapshot, long Hlc, string Origin)>> ReadCascadeChildrenAsync(
        SqliteConnection conn, SqliteTransaction tx, DeleteChildEdge edge, string parentId, CancellationToken cancellationToken)
    {
        var schema = edge.Child;
        return await SqliteAdapter.QueryAsync(
            conn,
            tx,
            edge.SnapshotSql,
            [("@parent", parentId), ("@childCollection", schema.Name)],
            reader =>
            {
                var doc = DocumentCodec.ReadRow(schema, reader, SqliteRaw.GetHandle(conn));
                var hlcOrdinal = reader.FieldCount - 2;
                var snapshot = EngineJson.SerializeDocumentSnapshotUtf8(doc.Id, QueryCompiler.FormatTimestamp(doc.CreatedAt), QueryCompiler.FormatTimestamp(doc.UpdatedAt), doc.Data);
                return (
                    doc.Id,
                    System.Text.Encoding.UTF8.GetString(snapshot.Utf8Json),
                    reader.IsDBNull(hlcOrdinal) ? 0L : reader.GetInt64(hlcOrdinal),
                    reader.IsDBNull(hlcOrdinal + 1) ? string.Empty : reader.GetString(hlcOrdinal + 1));
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<StorageFailure?> NoteTurnedAwayAsync(
        SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, DocVersionRecord mark, CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId || entry.Kind is not (OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete))
        {
            return null;
        }

        List<(string Name, object? Value)> parameters =
            [
                ("@snapshot", entry.Kind == OpLogKinds.DocumentDelete ? null : entry.Payload), ("@hlc", entry.Hlc), ("@origin", entry.OriginNode),
                ("@collection", entry.Collection), ("@docId", docId), ("@markHlc", mark.Hlc), ("@markOrigin", mark.OriginNode),
            ];
        var noted = await SqliteAdapter.ExecuteAsync(conn, tx, NoteTurnedAwaySql, parameters, cancellationToken).ConfigureAwait(false);
        if (noted is 0)
        {
            noted = await SqliteAdapter.ExecuteAsync(conn, tx, NoteTurnedAwayBelowOrphanSql, parameters, cancellationToken).ConfigureAwait(false);
        }

        return EffectFailure(noted, $"Turned-away op '{entry.OpId}' could not be kept for a later undo.");
    }

    private static async ValueTask<StorageFailure?> NoteOrphanAsync(
        SqliteConnection conn, SqliteTransaction tx, string parentCollection, string parentId, DocVersionRecord parent,
        OpLogEntry entry, string field, string? refId, string? snapshot, DocVersionRecord mark, string? stamp, CancellationToken cancellationToken)
    {
        if (entry.DocId is not { } docId)
        {
            return null;
        }

        var noted = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            NoteOrphanSql,
            [
                ("@childCollection", entry.Collection), ("@childId", docId), ("@field", field), ("@refId", refId), ("@snapshot", snapshot),
                ("@hlc", entry.Hlc), ("@origin", entry.OriginNode), ("@markHlc", mark.Hlc), ("@markOrigin", mark.OriginNode), ("@stamp", stamp),
                ("@collection", parentCollection), ("@docId", parentId), ("@deleteHlc", parent.Hlc), ("@deleteOrigin", parent.OriginNode),
            ],
            cancellationToken).ConfigureAwait(false);
        return EffectFailure(noted, $"Orphaned op '{entry.OpId}' could not be kept for a later undo.");
    }

    private static StorageFailure? EffectFailure(SqliteWriteOutcome outcome, string detail) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure($"{detail} {u.Detail}"),
        SqliteForeignKeyViolation fk => new StorageFailure($"{detail} {fk.Detail}"),
        SqliteConstraintViolation c => new StorageFailure($"{detail} {c.Detail}"),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure($"{detail} {f.Detail}"),
    };

    private static async ValueTask<ApplyRemoteOpOutcome> UndoAfterWriteAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, OpLogEntry entry, string docId,
        DocVersionRecord? previous, string createdAt, string now, ApplyRemoteOpOutcome written, CancellationToken cancellationToken)
    {
        if (written is not RemoteOpApplied applied || previous is not { Deleted: true } tombstone)
        {
            return written;
        }

        var undone = await UndoOverruledDeleteAsync(conn, tx, schemas, entry.Collection, docId, tombstone, createdAt, 0, now, cancellationToken).ConfigureAwait(false);
        return undone switch
        {
            DeleteUndone { Restored: 0, Skipped: 0 } => applied,
            DeleteUndone done => applied with { ChangedOtherRows = applied.ChangedOtherRows || done.Restored > 0, Undone = done },
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<DeleteUndoOutcome> UndoOverruledDeleteAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, string collection, string docId,
        DocVersionRecord tombstone, string? createdAt, int depth, string now, CancellationToken cancellationToken)
    {
        List<(string Name, object? Value)> key =
            [("@collection", collection), ("@docId", docId), ("@hlc", tombstone.Hlc), ("@origin", tombstone.OriginNode)];
        var header = await SqliteAdapter.QueryAsync(conn, tx, ReadHeaderSql, key, static reader => reader.IsDBNull(0) ? string.Empty : reader.GetString(0), cancellationToken).ConfigureAwait(false);
        if (header is SqliteBusy busy) { return StorageFailure.Busy(busy.Detail); }
        if (header is SqliteStorageFailure headerFailure) { return new StorageFailure(headerFailure.Detail); }
        if (header is not IReadOnlyList<string> { Count: > 0 } headers)
        {
            var cleared = await SqliteAdapter.ExecuteAsync(conn, tx, ForgetParentEffectsSql, [("@collection", collection), ("@docId", docId)], cancellationToken).ConfigureAwait(false);
            return EffectFailure(cleared, $"Delete records of '{collection}/{docId}' could not be cleared.") is { } clearFailure ? clearFailure : DeleteUndone.None;
        }

        var result = DeleteUndone.None;
        if (createdAt is null || SameInstant(headers[0], createdAt))
        {
            var rows = await SqliteAdapter.QueryAsync(conn, tx, ReadEffectsSql, key, static reader => new EffectRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5), reader.GetString(6), reader.GetInt64(7), reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)), cancellationToken).ConfigureAwait(false);
            if (rows is SqliteBusy rowsBusy) { return StorageFailure.Busy(rowsBusy.Detail); }
            if (rows is SqliteStorageFailure rowsFailure) { return new StorageFailure(rowsFailure.Detail); }
            if (rows is IReadOnlyList<EffectRow> effects)
            {
                var restored = await RestoreEffectsAsync(conn, tx, schemas, effects, depth, now, cancellationToken).ConfigureAwait(false);
                if (restored is StorageFailure restoreFailure) { return restoreFailure; }
                if (restored is DeleteUndone done) { result = done; }
            }
        }

        var forgotten = await SqliteAdapter.ExecuteAsync(conn, tx, ForgetParentEffectsSql, [("@collection", collection), ("@docId", docId)], cancellationToken).ConfigureAwait(false);
        return EffectFailure(forgotten, $"Delete records of '{collection}/{docId}' could not be cleared.") is { } forgetFailure ? forgetFailure : result;
    }

    private static async ValueTask<DeleteUndoOutcome> RestoreEffectsAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, IReadOnlyList<EffectRow> effects,
        int depth, string now, CancellationToken cancellationToken)
    {
        var restored = 0;
        var skipped = 0;
        var collections = new HashSet<string>(StringComparer.Ordinal);
        var refresh = new FtsIndex.PendingRefresh();
        var pending = effects;
        while (pending.Count > 0)
        {
            var waiting = new List<EffectRow>();
            var moved = false;
            for (var i = 0; i < pending.Count; i++)
            {
                var row = pending[i];
                var step = await RestoreEffectAsync(conn, tx, schemas, row, depth, now, refresh, cancellationToken).ConfigureAwait(false);
                switch (step)
                {
                    case DeleteUndone { Waiting: true }:
                        waiting.Add(row);
                        break;
                    case DeleteUndone done:
                        restored += done.Restored;
                        skipped += done.Skipped;
                        moved |= done.Restored > 0;
                        if (done.Restored > 0) { collections.Add(row.ChildCollection); }
                        collections.UnionWith(done.Collections);
                        break;
                    case StorageFailure failure:
                        return failure;
                }
            }

            if (!moved)
            {
                skipped += waiting.Count;
                break;
            }

            pending = waiting;
        }

        var reindexed = await refresh.ApplyAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        if (EffectFailure(reindexed, "Restored references could not be searched again.") is { } reindexFailure) { return reindexFailure; }
        return new DeleteUndone(restored, skipped, collections);
    }

    private static async ValueTask<DeleteUndoOutcome> RestoreEffectAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, EffectRow row,
        int depth, string now, FtsIndex.PendingRefresh refresh, CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(row.ChildCollection, out var schema))
        {
            return new DeleteUndone(0, 1, []);
        }

        var current = await ReadDocVersionAsync(conn, tx, row.ChildCollection, row.ChildId, cancellationToken).ConfigureAwait(false);
        if (current is StorageFailure readFailure) { return readFailure; }
        var version = current switch { DocVersionRecord found => found, DocVersionMissing => (DocVersionRecord?)null, StorageFailure => null };
        if (version is not { } marked || marked.Hlc != row.MarkHlc || !string.Equals(marked.OriginNode, row.MarkOrigin, StringComparison.Ordinal))
        {
            return DeleteUndone.None;
        }

        return row.Field.Length == 0
            ? await RestoreCascadedAsync(conn, tx, schemas, schema, row, marked, depth, now, cancellationToken).ConfigureAwait(false)
            : await RestoreRefAsync(conn, tx, schema, row, marked, refresh, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<DeleteUndoOutcome> RestoreCascadedAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas, CollectionDefinition schema,
        EffectRow row, DocVersionRecord marked, int depth, string now, CancellationToken cancellationToken)
    {
        if (!marked.Deleted)
        {
            return DeleteUndone.None;
        }

        if (row.Snapshot is not { } payload)
        {
            var version = await OpLogWriter.UpsertDocVersionAsync(conn, tx, row.ChildCollection, row.ChildId, row.ChildHlc, row.ChildOrigin, deleted: true, cancellationToken).ConfigureAwait(false);
            return EffectFailure(version, $"Undo of '{row.ChildCollection}/{row.ChildId}' could not set its version.") is { } versionFailure
                ? versionFailure
                : DeleteUndone.None;
        }

        if (EngineJson.ParseDocumentSnapshot(payload) is not DocumentSnapshotPayload parsed)
        {
            return new DeleteUndone(0, 1, []);
        }

        var snapshot = WithoutDroppedFields(schema, parsed);

        var replay = new OpLogEntry(0, $"undo:{row.ChildCollection}/{row.ChildId}:{row.ChildHlc.ToString(CultureInfo.InvariantCulture)}", row.ChildOrigin, row.ChildHlc, OpLogKinds.DocumentUpsert, row.ChildCollection, row.ChildId, payload, now);
        var written = await WriteSnapshotAsync(conn, tx, schemas, schema, replay, snapshot, now, 1, cancellationToken).ConfigureAwait(false);
        if (written is StorageFailure writeFailure) { return writeFailure; }
        if (written is RemoteOpDeferred)
        {
            return new DeleteUndone(0, 0, [], Waiting: true);
        }

        if (written is not RemoteOpApplied)
        {
            return new DeleteUndone(0, 1, []);
        }

        if (depth >= MaxUndoDepth)
        {
            return new DeleteUndone(1, 0, []);
        }

        var nested = await UndoOverruledDeleteAsync(conn, tx, schemas, row.ChildCollection, row.ChildId, marked, null, depth + 1, now, cancellationToken).ConfigureAwait(false);
        return nested switch
        {
            DeleteUndone done => new DeleteUndone(done.Restored + 1, done.Skipped, done.Collections),
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<DeleteUndoOutcome> RestoreRefAsync(
        SqliteConnection conn, SqliteTransaction tx, CollectionDefinition schema, EffectRow row, DocVersionRecord marked,
        FtsIndex.PendingRefresh refresh, CancellationToken cancellationToken)
    {
        if (marked.Deleted || row.RefId is not { } refId || row.Stamp is not { } updatedAt
            || schema.Fields.FirstOrDefault(f => string.Equals(f.Name, row.Field, StringComparison.Ordinal)) is not { } field)
        {
            return DeleteUndone.None;
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var column = Identifiers.Quote(Identifiers.FieldColumn(field.Name));
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"UPDATE {table} SET {column} = @ref, _updated_at = @updatedAt WHERE id = @id AND {column} IS NULL RETURNING rowid;",
            [("@ref", refId), ("@updatedAt", updatedAt), ("@id", row.ChildId)],
            static reader => reader.GetInt64(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<long> { Count: 0 } => DeleteUndone.None,
            IReadOnlyList<long> found => Restored(refresh, schema, field, found),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static DeleteUndone Restored(FtsIndex.PendingRefresh refresh, CollectionDefinition schema, FieldDefinition field, IReadOnlyList<long> rowids)
    {
        if (DeleteChildEdge.RefreshesSearch(field)) { refresh.Track(schema, rowids); }
        return new DeleteUndone(1, 0, []);
    }

    private static DocumentSnapshotPayload WithoutDroppedFields(CollectionDefinition schema, DocumentSnapshotPayload snapshot)
    {
        if (schema.Mode != CollectionMode.Schema || snapshot.Data.Keys.All(key => schema.Fields.Any(f => string.Equals(f.Name, key, StringComparison.Ordinal))))
        {
            return snapshot;
        }

        var kept = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in snapshot.Data)
        {
            if (schema.Fields.Any(f => string.Equals(f.Name, key, StringComparison.Ordinal)))
            {
                kept[key] = value;
            }
        }

        return snapshot with { Data = kept };
    }

    private static bool SameInstant(string stored, string incoming) =>
        stored.Length > 0
        && DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var left)
        && DateTimeOffset.TryParse(incoming, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var right)
        && left.UtcTicks == right.UtcTicks;
}
