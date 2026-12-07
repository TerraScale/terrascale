using System.Buffers;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal sealed record DisplacedGroup(IReadOnlyList<string> Fields, IReadOnlyList<object?> Values);

internal sealed record DisplacedRow(string Id, IReadOnlyList<DisplacedGroup> Groups);

internal readonly union DisplacedReadOutcome(DisplacedRow, StorageFailure);

internal readonly record struct RowsReinstated(int Count);

internal readonly union ReinstateOutcome(RowsReinstated, StorageFailure);

internal static partial class OpLogApplier
{
    private const int MaxReinstateDepth = 4;

    private const int MaxReinstateCandidates = 16;

    private static readonly SearchValues<char> JsonPathChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.");

    private static async ValueTask<DisplacedReadOutcome> ReadDisplacedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string rowId,
        CancellationToken cancellationToken)
    {
        var groups = UniqueFieldGroups(schema);
        var expressions = new List<string>();
        for (var g = 0; g < groups.Count; g++)
        {
            for (var f = 0; f < groups[g].Count; f++)
            {
                var resolved = SchemaCompiler.ResolveFieldExpression(schema, groups[g][f], "e");
                expressions.Add(resolved switch
                {
                    FieldExpression expression => expression.Sql,
                    FieldPathError => "NULL",
                });
            }
        }

        if (expressions.Count == 0)
        {
            return new DisplacedRow(rowId, []);
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var width = expressions.Count;
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {string.Join(", ", expressions)} FROM {table} e WHERE e.id = @id LIMIT 1;",
            [("@id", rowId)],
            reader => ReadValues(reader, width),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<object?[]> found when found.Count > 0 => new DisplacedRow(rowId, ToGroups(groups, found[0])),
            IReadOnlyList<object?[]> => new DisplacedRow(rowId, []),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> FinishUpsertAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        List<DisplacedRow>? displaced,
        bool evicted,
        int replayDepth,
        string now,
        CancellationToken cancellationToken)
    {
        var reinstated = 0;
        if (displaced is { Count: > 0 } rows && replayDepth < MaxReinstateDepth)
        {
            switch (await ReinstateDisplacedAsync(conn, tx, schemas, schema, incomingId, rows, replayDepth + 1, now, cancellationToken).ConfigureAwait(false))
            {
                case StorageFailure failure:
                    return failure;
                case RowsReinstated replayed:
                    reinstated = replayed.Count;
                    break;
            }
        }

        var changedOtherRows = evicted || reinstated > 0;
        return replayDepth > 0
            ? new RemoteOpApplied(entry.OpId, entry.Seq, entry.Hlc) { ChangedOtherRows = changedOtherRows }
            : MarkOtherRowsChanged(await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false), changedOtherRows);
    }

    private static ApplyRemoteOpOutcome MarkOtherRowsChanged(ApplyRemoteOpOutcome outcome, bool changed) =>
        changed && outcome is RemoteOpApplied applied ? applied with { ChangedOtherRows = true } : outcome;

    private static async ValueTask<ReinstateOutcome> ReinstateDisplacedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string incomingId,
        List<DisplacedRow> displaced,
        int replayDepth,
        string now,
        CancellationToken cancellationToken)
    {
        var reinstated = 0;
        for (var i = 0; i < displaced.Count; i++)
        {
            var row = displaced[i];
            if (row.Groups.Count == 0)
            {
                continue;
            }

            var candidates = await FindDisplacedCandidatesAsync(conn, tx, schema, incomingId, row, cancellationToken).ConfigureAwait(false);
            var replayed = candidates switch
            {
                IReadOnlyList<OpLogEntry> found => await ReplayCandidatesAsync(conn, tx, schemas, schema, found, replayDepth, now, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            switch (replayed)
            {
                case StorageFailure failed:
                    return failed;
                case RowsReinstated rows:
                    reinstated += rows.Count;
                    break;
            }
        }

        return new RowsReinstated(reinstated);
    }

    private static async ValueTask<ReinstateOutcome> ReplayCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IReadOnlyList<OpLogEntry> candidates,
        int replayDepth,
        string now,
        CancellationToken cancellationToken)
    {
        var reinstated = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var parsed = EngineJson.ParseDocumentSnapshot(candidate.Payload);
            var outcome = parsed switch
            {
                JsonParseFailed f => Invalid(candidate, f.Message),
                DocumentSnapshotPayload snapshot when !string.Equals(snapshot.Id, candidate.DocId, StringComparison.Ordinal) =>
                    Invalid(candidate, "Snapshot id does not match op document id."),
                DocumentSnapshotPayload snapshot => await WriteSnapshotAsync(conn, tx, schemas, schema, candidate, snapshot, now, replayDepth, cancellationToken).ConfigureAwait(false),
            };
            if (outcome is RemoteOpApplied)
            {
                var restored = await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    "UPDATE _ts_oplog SET superseded = 0 WHERE seq = @seq;",
                    [("@seq", candidate.Seq)],
                    cancellationToken).ConfigureAwait(false);
                if (restored is not int)
                {
                    return new StorageFailure($"Reinstated op '{candidate.OpId}' could not be un-superseded.");
                }

                reinstated++;
            }

            var failure = outcome switch
            {
                RemoteOpApplied => (StorageFailure?)null,
                RemoteOpDuplicate => null,
                RemoteOpSuperseded => null,
                RemoteOpDeferred => null,
                RemoteOpInvalid => null,
                StorageFailure f => f,
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return new RowsReinstated(reinstated);
    }

    private static async ValueTask<SqliteQueryOutcome<OpLogEntry>> FindDisplacedCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string incomingId,
        DisplacedRow row,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var parameters = new List<(string Name, object? Value)>
        {
            ("@collection", schema.Name),
            ("@displaced", row.Id),
            ("@incoming", incomingId),
            ("@insert", OpLogKinds.DocumentInsert),
            ("@update", OpLogKinds.DocumentUpdate),
            ("@upsert", OpLogKinds.DocumentUpsert),
            ("@drop", OpLogKinds.CollectionDrop),
            ("@limit", MaxReinstateCandidates),
        };
        var predicates = new List<string>(row.Groups.Count);
        for (var g = 0; g < row.Groups.Count; g++)
        {
            var group = row.Groups[g];
            var parts = new List<string>(group.Fields.Count);
            for (var f = 0; f < group.Fields.Count; f++)
            {
                var name = $"@g{g}_{f}";
                var path = group.Fields[f] is "createdAt" or "updatedAt" ? $"$.{group.Fields[f]}" : $"$.data.{group.Fields[f]}";
                parts.Add($"json_extract(o.payload, '{path}') = {name}");
                parameters.Add((name, group.Values[f]));
            }

            predicates.Add($"({string.Join(" AND ", parts)})");
        }

        var sql = $"""
            SELECT o.seq, o.op_id, o.origin_node, o.hlc, o.kind, o.collection, o.doc_id, o.payload, o.created_at
            FROM _ts_oplog o
            WHERE o.collection = @collection
              AND o.kind IN (@insert, @update, @upsert)
              AND o.doc_id IS NOT NULL
              AND o.doc_id <> @displaced
              AND o.doc_id <> @incoming
              AND json_valid(o.payload)
              AND ({string.Join(" OR ", predicates)})
              AND o.hlc > COALESCE((SELECT MAX(d.hlc) FROM _ts_oplog d WHERE d.collection = o.collection AND d.kind = @drop), 0)
              AND NOT EXISTS (SELECT 1 FROM {table} t WHERE t.id = o.doc_id)
              AND NOT EXISTS (
                  SELECT 1 FROM _ts_oplog n
                  WHERE n.collection = o.collection AND n.doc_id = o.doc_id
                    AND (n.hlc > o.hlc OR (n.hlc = o.hlc AND n.origin_node > o.origin_node)))
              AND NOT EXISTS (
                  SELECT 1 FROM _ts_doc_versions v
                  WHERE v.collection = o.collection AND v.doc_id = o.doc_id
                    AND (v.hlc > o.hlc OR (v.hlc = o.hlc AND v.origin_node > o.origin_node)))
            ORDER BY o.hlc DESC, o.origin_node DESC
            LIMIT @limit;
            """;
        return await SqliteAdapter.QueryAsync(
            conn,
            tx,
            sql,
            parameters,
            static reader => new OpLogEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8)),
            cancellationToken).ConfigureAwait(false);
    }

    private static List<IReadOnlyList<string>> UniqueFieldGroups(CollectionDefinition schema)
    {
        var groups = new List<IReadOnlyList<string>>();
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Unique && IsJsonPathSafe([schema.Fields[i].Name]))
            {
                groups.Add([schema.Fields[i].Name]);
            }
        }

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            if (schema.Indexes[i] is { Unique: true, Fields.Count: > 0 } index && IsJsonPathSafe(index.Fields))
            {
                groups.Add(index.Fields);
            }
        }

        return groups;
    }

    private static bool IsJsonPathSafe(IReadOnlyList<string> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (field.Length == 0
                || string.Equals(field, "id", StringComparison.Ordinal)
                || field.AsSpan().IndexOfAnyExcept(JsonPathChars) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static object?[] ReadValues(SqliteDataReader reader, int width)
    {
        var values = new object?[width];
        for (var i = 0; i < width; i++)
        {
            values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }

        return values;
    }

    private static List<DisplacedGroup> ToGroups(List<IReadOnlyList<string>> groups, object?[] values)
    {
        var result = new List<DisplacedGroup>(groups.Count);
        var offset = 0;
        for (var g = 0; g < groups.Count; g++)
        {
            var fields = groups[g];
            var slice = new object?[fields.Count];
            var complete = true;
            for (var f = 0; f < fields.Count; f++)
            {
                slice[f] = values[offset + f];
                complete &= slice[f] is not null;
            }

            offset += fields.Count;
            if (complete)
            {
                result.Add(new DisplacedGroup(fields, slice));
            }
        }

        return result;
    }
}
