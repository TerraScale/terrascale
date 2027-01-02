using System.Buffers;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal sealed record DisplacedGroup(IReadOnlyList<string> Fields, IReadOnlyList<object?> Values);

internal sealed record DisplacedRow(string Id, IReadOnlyList<DisplacedGroup> Groups, bool Exists = false);

internal readonly union DisplacedReadOutcome(DisplacedRow, StorageFailure);

internal readonly record struct RowsReinstated(int Count);

internal readonly union ReinstateOutcome(RowsReinstated, StorageFailure);

internal sealed class ReplayTally
{
    public List<string> Reinstated { get; } = [];

    public bool ChangedOtherRows { get; set; }
}

internal static partial class OpLogApplier
{
    private const int MaxReinstateDepth = 4;

    private const int MaxReinstatePasses = 16;

    internal const int MaxReinstateCandidates = 16;

    private readonly record struct DisplacedCandidates(List<OpLogEntry> Entries, bool Saturated);

    private readonly union DisplacedCandidatesOutcome(DisplacedCandidates, StorageFailure);

    internal static List<IReadOnlyList<string>> GetUniqueFieldGroups(CollectionDefinition schema) => UniqueFieldGroups(schema);

    internal static string BuildNotBeatenByLiveSql(CollectionDefinition schema, string table)
    {
        var groups = UniqueFieldGroups(schema);
        if (groups.Count == 0)
        {
            return string.Empty;
        }

        var clauses = new List<string>(groups.Count);
        for (var g = 0; g < groups.Count; g++)
        {
            var fields = groups[g];
            var parts = new List<string>(fields.Count);
            var ok = true;
            for (var f = 0; f < fields.Count; f++)
            {
                var expr = SchemaCompiler.ResolveFieldExpression(schema, fields[f], "lt", wrapJson: true) switch
                {
                    FieldExpression expression => expression.Sql,
                    FieldPathError => null,
                };
                if (expr is null)
                {
                    ok = false;
                    break;
                }

                var path = fields[f] is "createdAt" or "updatedAt" ? $"$.{fields[f]}" : $"$.data.{fields[f]}";
                parts.Add($"{expr} = json_extract({OpLogPayload.ReadAliased}, '{path}')");
            }

            if (!ok || parts.Count == 0)
            {
                continue;
            }

            clauses.Add(
                $"AND NOT EXISTS (SELECT 1 FROM {table} lt LEFT JOIN _ts_doc_versions ltv ON ltv.collection = @collection AND ltv.doc_id = lt.id " +
                $"WHERE {string.Join(" AND ", parts)} " +
                "AND (COALESCE(ltv.hlc, 0) > o.hlc OR (COALESCE(ltv.hlc, 0) = o.hlc AND (COALESCE(ltv.origin_node, '') > o.origin_node OR (COALESCE(ltv.origin_node, '') = o.origin_node AND lt.id > o.doc_id)))))");
        }

        return clauses.Count == 0 ? string.Empty : string.Concat(clauses.Select(static c => "\n  " + c));
    }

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
                var resolved = SchemaCompiler.ResolveFieldExpression(schema, groups[g][f], "e", wrapJson: true);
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
            IReadOnlyList<object?[]> found when found.Count > 0 => new DisplacedRow(rowId, ToGroups(groups, found[0]), Exists: true),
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
            var outcome = await ReinstateDisplacedAsync(conn, tx, schemas, schema, incomingId, rows, replayDepth + 1, now, cancellationToken).ConfigureAwait(false);
            var (count, failure) = outcome switch
            {
                RowsReinstated replayed => (replayed.Count, (StorageFailure?)null),
                StorageFailure f => (0, f),
            };
            if (failure is { } failed)
            {
                return failed;
            }

            reinstated = count;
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

            for (var pass = 0; pass < MaxReinstatePasses; pass++)
            {
                var candidatesOutcome = await FindDisplacedCandidatesAsync(conn, tx, schema, incomingId, row, cancellationToken).ConfigureAwait(false);
                if (candidatesOutcome is StorageFailure readFailed)
                {
                    return readFailed;
                }

                var foundCandidates = candidatesOutcome switch
                {
                    DisplacedCandidates found => found,
                    StorageFailure => new DisplacedCandidates([], false),
                };
                if (foundCandidates.Entries.Count == 0)
                {
                    break;
                }

                var replayed = await ReplayCandidatesAsync(conn, tx, schemas, schema, foundCandidates.Entries, replayDepth, now, cancellationToken).ConfigureAwait(false);
                if (replayed is StorageFailure failed)
                {
                    return failed;
                }

                var added = replayed switch
                {
                    RowsReinstated rows => rows.Count,
                    StorageFailure => 0,
                };

                reinstated += added;
                if (!foundCandidates.Saturated || added == 0)
                {
                    break;
                }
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
        CancellationToken cancellationToken,
        ReplayTally? tally = null)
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
            if (outcome is RemoteOpApplied applied)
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
                if (tally is not null && candidate.DocId is { } replayedId)
                {
                    tally.Reinstated.Add(replayedId);
                    tally.ChangedOtherRows |= applied.ChangedOtherRows;
                }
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

    private static async ValueTask<DisplacedCandidatesOutcome> FindDisplacedCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string incomingId,
        DisplacedRow row,
        CancellationToken cancellationToken)
    {
        var history = await ReadHistoryAsync(conn, tx, schema.Name, null, cancellationToken).ConfigureAwait(false);
        return history switch
        {
            CollectionHistory read => await FindDisplacedCandidatesWithinAsync(conn, tx, schema, incomingId, row, read, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<DisplacedCandidatesOutcome> FindDisplacedCandidatesWithinAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string incomingId,
        DisplacedRow row,
        CollectionHistory history,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var notBeaten = BuildNotBeatenByLiveSql(schema, table);
        var seen = new HashSet<long>();
        var merged = new List<OpLogEntry>();
        var saturated = false;
        var incParams = IncarnationParameters(history);
        for (var g = 0; g < row.Groups.Count; g++)
        {
            var group = row.Groups[g];
            var parameters = new List<(string Name, object? Value)>(incParams.Length + 7 + group.Fields.Count);
            parameters.AddRange(incParams);
            parameters.Add(("@collection", schema.Name));
            parameters.Add(("@displaced", row.Id));
            parameters.Add(("@incoming", incomingId));
            parameters.Add(("@insert", OpLogKinds.DocumentInsert));
            parameters.Add(("@update", OpLogKinds.DocumentUpdate));
            parameters.Add(("@upsert", OpLogKinds.DocumentUpsert));
            parameters.Add(("@limit", MaxReinstateCandidates));
            var parts = new List<string>(group.Fields.Count);
            for (var f = 0; f < group.Fields.Count; f++)
            {
                var name = $"@g{f}";
                var path = group.Fields[f] is "createdAt" or "updatedAt" ? $"$.{group.Fields[f]}" : $"$.data.{group.Fields[f]}";
                parts.Add($"json_extract({OpLogPayload.ReadAliased}, '{path}') = {name}");
                parameters.Add((name, group.Values[f]));
            }

            var sql = $"""
                SELECT o.seq, o.op_id, o.origin_node, o.hlc, o.kind, o.collection, o.doc_id, {OpLogPayload.ReadAliased}, o.created_at, o.epoch_hlc, o.epoch_origin
                FROM _ts_oplog o
                WHERE o.collection = @collection
                  AND o.kind IN (@insert, @update, @upsert)
                  AND o.doc_id IS NOT NULL
                  AND o.doc_id <> @displaced
                  AND o.doc_id <> @incoming
                  AND json_valid({OpLogPayload.ReadAliased})
                  AND ({string.Join(" AND ", parts)})
                  AND {InCurrentIncarnationSql("o")}
                  AND NOT EXISTS (SELECT 1 FROM {table} t WHERE t.id = o.doc_id)
                  AND NOT EXISTS (
                      SELECT 1 FROM _ts_oplog n
                      WHERE n.collection = o.collection AND n.doc_id = o.doc_id
                        AND (n.hlc, n.origin_node) > (o.hlc, o.origin_node)
                        AND {InCurrentIncarnationSql("n")})
                  AND NOT EXISTS (
                      SELECT 1 FROM _ts_doc_versions v
                      WHERE v.collection = o.collection AND v.doc_id = o.doc_id
                        AND (v.hlc > o.hlc OR (v.hlc = o.hlc AND v.origin_node > o.origin_node))){notBeaten}
                ORDER BY o.hlc DESC, o.origin_node DESC, o.doc_id DESC
                LIMIT @limit;
                """;
            var listed = await SqliteAdapter.QueryAsync(
                conn,
                tx,
                sql,
                parameters,
                static reader => ReadStoredEntry(reader),
                cancellationToken).ConfigureAwait(false);
            if (listed is not IReadOnlyList<OpLogEntry> rows)
            {
                return MapQueryFailure(listed);
            }

            if (rows.Count >= MaxReinstateCandidates)
            {
                saturated = true;
            }

            for (var r = 0; r < rows.Count; r++)
            {
                if (seen.Add(rows[r].Seq))
                {
                    merged.Add(rows[r]);
                }
            }
        }

        if (merged.Count > 1)
        {
            merged.Sort(static (left, right) => left.Hlc != right.Hlc
                ? right.Hlc.CompareTo(left.Hlc)
                : !string.Equals(left.OriginNode, right.OriginNode, StringComparison.Ordinal)
                    ? string.CompareOrdinal(right.OriginNode, left.OriginNode)
                    : string.CompareOrdinal(right.DocId, left.DocId));
        }

        return new DisplacedCandidates(merged, saturated);
    }

    private static StorageFailure MapQueryFailure(SqliteQueryOutcome<OpLogEntry> outcome) => outcome switch
    {
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
        IReadOnlyList<OpLogEntry> => new StorageFailure("Unexpected query outcome."),
    };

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
