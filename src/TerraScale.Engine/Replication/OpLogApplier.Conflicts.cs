using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly record struct UniqueConflictRow(string Id);

internal readonly record struct UniqueConflictNone;

internal readonly union UniqueConflictLookupOutcome(UniqueConflictRow, UniqueConflictNone, StorageFailure);

internal static partial class OpLogApplier
{
    private const int MaxUniqueEvictionsPerOp = 8;

    private sealed record SnapshotRow(
        string Table,
        IReadOnlyList<string> Columns,
        IReadOnlyList<string> Values,
        IReadOnlyList<(string Name, object? Value)> Parameters)
    {
        public string UpsertSql =>
            $"INSERT INTO {Table} ({string.Join(", ", Columns)}) VALUES ({string.Join(", ", Values)}) " +
            $"ON CONFLICT(id) DO UPDATE SET {string.Join(", ", Columns.Skip(1).Select(static c => $"{c} = excluded.{c}"))};";
    }

    public static bool IncomingBeats(long incomingHlc, string incomingOrigin, string incomingId, long existingHlc, string existingOrigin, string existingId)
    {
        if (incomingHlc != existingHlc)
        {
            return incomingHlc > existingHlc;
        }

        var origin = StringComparer.Ordinal.Compare(incomingOrigin, existingOrigin);
        return origin != 0 ? origin > 0 : StringComparer.Ordinal.Compare(incomingId, existingId) > 0;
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
        var row = BuildSnapshotRow(schema, prepared, createdAt, updatedAt);
        for (var attempt = 0; ; attempt++)
        {
            var written = await SqliteAdapter.ExecuteAsync(conn, tx, row.UpsertSql, row.Parameters, cancellationToken).ConfigureAwait(false);
            if (written is SqliteUniqueViolation && attempt < MaxUniqueEvictionsPerOp)
            {
                var resolved = await ResolveUniqueCollisionAsync(conn, tx, schema, entry, prepared.Id, row, now, cancellationToken).ConfigureAwait(false);
                if (resolved is { } terminal)
                {
                    return terminal;
                }

                continue;
            }

            return await CompleteAsync(
                entry,
                written,
                async () => await CompleteAsync(
                    entry,
                    await DocumentEngine.RunWriteStepsAsync(
                        [
                            () => DocumentEngine.SyncFtsAsync(conn, tx, schema.Name, prepared.Id, prepared.SearchText, cancellationToken),
                            () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, prepared.Id, entry.Hlc, entry.OriginNode, deleted: false, cancellationToken),
                        ],
                        0).ConfigureAwait(false),
                    () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    private static SnapshotRow BuildSnapshotRow(CollectionDefinition schema, PreparedDocument prepared, string createdAt, string updatedAt)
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

        return new SnapshotRow(table, columns, values, parameters);
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> ResolveUniqueCollisionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        SnapshotRow row,
        string now,
        CancellationToken cancellationToken)
    {
        var conflict = await FindUniqueConflictAsync(conn, tx, schema, row, cancellationToken).ConfigureAwait(false);
        return conflict switch
        {
            UniqueConflictRow existing => await ArbitrateAsync(conn, tx, schema, entry, incomingId, existing.Id, now, cancellationToken).ConfigureAwait(false),
            UniqueConflictNone => Invalid(entry, "Unique constraint violated but no conflicting row could be resolved."),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> ArbitrateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        string existingId,
        string now,
        CancellationToken cancellationToken)
    {
        var version = await ReadDocVersionAsync(conn, tx, entry.Collection, existingId, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord record => await DecideAsync(conn, tx, schema, entry, incomingId, existingId, record, now, cancellationToken).ConfigureAwait(false),
            DocVersionMissing => await DecideAsync(conn, tx, schema, entry, incomingId, existingId, new DocVersionRecord(0, string.Empty), now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => (ApplyRemoteOpOutcome?)f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> DecideAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        string existingId,
        DocVersionRecord current,
        string now,
        CancellationToken cancellationToken)
    {
        if (!IncomingBeats(entry.Hlc, entry.OriginNode, incomingId, current.Hlc, current.OriginNode, existingId))
        {
            return await RecordSupersededAsync(conn, tx, entry, current.Hlc, current.OriginNode, now, cancellationToken).ConfigureAwait(false);
        }

        var evicted = await EvictLosingRowAsync(conn, tx, schema, entry, existingId, cancellationToken).ConfigureAwait(false);
        return evicted switch
        {
            int => null,
            SqliteForeignKeyViolation => await RecordSupersededAsync(conn, tx, entry, current.Hlc, current.OriginNode, now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => Invalid(entry, u.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<SqliteWriteOutcome> EvictLosingRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OpLogEntry entry,
        string loserId,
        CancellationToken cancellationToken)
    {
        await SqliteAdapter.ExecuteAsync(conn, tx, "SAVEPOINT ts_unique_evict;", [], cancellationToken).ConfigureAwait(false);
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));
        var removed = await DocumentEngine.RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE id = @id;", [("@id", loserId)], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {fts} WHERE doc_id = @id;", [("@id", loserId)], cancellationToken),
                () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, loserId, entry.Hlc, entry.OriginNode, deleted: true, cancellationToken),
            ],
            0).ConfigureAwait(false);
        var closing = removed is int ? "RELEASE SAVEPOINT ts_unique_evict;" : "ROLLBACK TO SAVEPOINT ts_unique_evict; RELEASE SAVEPOINT ts_unique_evict;";
        await SqliteAdapter.ExecuteAsync(conn, tx, closing, [], cancellationToken).ConfigureAwait(false);
        return removed;
    }

    private static async ValueTask<UniqueConflictLookupOutcome> FindUniqueConflictAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        SnapshotRow row,
        CancellationToken cancellationToken)
    {
        var predicates = BuildUniquePredicates(schema);
        if (predicates.Count == 0)
        {
            return new UniqueConflictNone();
        }

        var sql =
            $"WITH x({string.Join(", ", row.Columns)}) AS (VALUES ({string.Join(", ", row.Values)})) " +
            $"SELECT e.id FROM {row.Table} e, x WHERE e.id <> x.id AND ({string.Join(" OR ", predicates)}) ORDER BY e.id ASC LIMIT 1;";
        var rows = await SqliteAdapter.QueryAsync(conn, tx, sql, row.Parameters, static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> found when found.Count > 0 => new UniqueConflictRow(found[0]),
            IReadOnlyList<string> => new UniqueConflictNone(),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static List<string> BuildUniquePredicates(CollectionDefinition schema)
    {
        var predicates = new List<string>();
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Unique && BuildTuplePredicate(schema, [schema.Fields[i].Name]) is { } single)
            {
                predicates.Add(single);
            }
        }

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            if (schema.Indexes[i] is { Unique: true, Fields.Count: > 0 } index && BuildTuplePredicate(schema, index.Fields) is { } tuple)
            {
                predicates.Add(tuple);
            }
        }

        return predicates;
    }

    private static string? BuildTuplePredicate(CollectionDefinition schema, IReadOnlyList<string> fields)
    {
        var parts = new List<string>(fields.Count);
        for (var i = 0; i < fields.Count; i++)
        {
            if (string.Equals(fields[i], "id", StringComparison.Ordinal))
            {
                return null;
            }

            var left = SchemaCompiler.ResolveFieldExpression(schema, fields[i], "e");
            var right = SchemaCompiler.ResolveFieldExpression(schema, fields[i], "x");
            var part = left switch
            {
                FieldExpression l => right switch
                {
                    FieldExpression r => $"{l.Sql} = {r.Sql}",
                    FieldPathError => null,
                },
                FieldPathError => null,
            };
            if (part is null)
            {
                return null;
            }

            parts.Add(part);
        }

        return $"({string.Join(" AND ", parts)})";
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDatabaseDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(entry.Collection, OpLogKinds.DatabaseDeleteCollection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Database delete ops must target the database catalog collection.");
        }

        var parsed = EngineJson.ParseDatabaseDelete(entry.Payload);
        return parsed switch
        {
            JsonParseFailed f => Invalid(entry, f.Message),
            DatabaseDeletePayload payload when string.Equals(payload.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal) =>
                Invalid(entry, "The system database cannot be deleted."),
            DatabaseDeletePayload payload => await CompleteAsync(
                entry,
                await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    ReplicationSchema.UpsertTombstoneSql,
                    [("@key", payload.DatabaseKey), ("@hlc", entry.Hlc), ("@origin", entry.OriginNode), ("@at", now)],
                    cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }
}
