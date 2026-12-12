using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly record struct UniqueConflictRow(string Id);

internal readonly record struct UniqueConflictNone;

internal readonly union UniqueConflictLookupOutcome(UniqueConflictRow, UniqueConflictNone, StorageFailure);

internal readonly record struct UniqueRowEvicted(string LoserId, DisplacedRow Displaced);

internal readonly record struct UniqueIncomingLost(long WinnerHlc, string WinnerOrigin);

internal readonly union UniqueResolution(UniqueRowEvicted, UniqueIncomingLost, RemoteOpDeferred, RemoteOpInvalid, StorageFailure);

internal static partial class OpLogApplier
{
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
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        PreparedDocument prepared,
        string createdAt,
        string updatedAt,
        string now,
        int replayDepth,
        CancellationToken cancellationToken)
    {
        var row = BuildSnapshotRow(schema, prepared, createdAt, updatedAt);
        var resolving = false;
        List<DisplacedRow>? displaced = null;
        var uniqueGroupCount = UniqueGroupCount(schema);
        var previous = uniqueGroupCount > 0
            ? await ReadDisplacedAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false)
            : new DisplacedRow(prepared.Id, []);
        if (previous is StorageFailure previousFailure)
        {
            return previousFailure;
        }

        var previousRow = previous switch
        {
            DisplacedRow captured => captured,
            StorageFailure => null!,
        };
        for (var attempt = 0; ; attempt++)
        {
            var written = await SqliteAdapter.ExecuteAsync(conn, tx, row.UpsertSql, row.Parameters, cancellationToken).ConfigureAwait(false);
            var collided = written switch
            {
                SqliteUniqueViolation => attempt < uniqueGroupCount,
                int => false,
                SqliteForeignKeyViolation => false,
                SqliteConstraintViolation => false,
                SqliteBusy => false,
                SqliteStorageFailure => false,
            };
            if (collided)
            {
                if (!resolving)
                {
                    var opened = await SqliteAdapter.ExecuteAsync(conn, tx, "SAVEPOINT ts_unique_resolve;", [], cancellationToken).ConfigureAwait(false);
                    if (MapSavepointFailure(entry, opened) is { } savepointFailure)
                    {
                        return savepointFailure;
                    }

                    resolving = true;
                }

                var resolution = await ResolveUniqueCollisionAsync(conn, tx, schemas, schema, entry, prepared.Id, row, cancellationToken).ConfigureAwait(false);
                var evictedRow = resolution switch
                {
                    UniqueRowEvicted evicted => evicted.Displaced,
                    UniqueIncomingLost => null,
                    RemoteOpDeferred => null,
                    RemoteOpInvalid => null,
                    StorageFailure => null,
                };
                if (evictedRow is { } displacedRow)
                {
                    var marked = await MarkDisplacedUniquesAsync(conn, tx, slot: null, cancellationToken).ConfigureAwait(false);
                    if (MapSavepointFailure(entry, marked) is { } markFailure)
                    {
                        return markFailure;
                    }

                    (displaced ??= []).Add(displacedRow);
                    continue;
                }

                var rolledBack = await FinishResolveAsync(conn, tx, entry, keepChanges: false, cancellationToken).ConfigureAwait(false);
                if (rolledBack is { } rollbackFailure)
                {
                    return rollbackFailure;
                }

                return resolution switch
                {
                    UniqueIncomingLost lost when replayDepth > 0 => new RemoteOpSuperseded(entry.OpId, entry.Seq, lost.WinnerHlc, lost.WinnerOrigin),
                    UniqueIncomingLost lost => await DisplaceIncomingAsync(conn, tx, schemas, schema, entry, previousRow, lost, now, cancellationToken).ConfigureAwait(false),
                    RemoteOpDeferred deferred => deferred,
                    RemoteOpInvalid invalid => invalid,
                    StorageFailure failure => failure,
                    UniqueRowEvicted => Invalid(entry, "Unique conflict resolution ended in an inconsistent state."),
                };
            }

            if (resolving)
            {
                var failure = await FinishResolveAsync(conn, tx, entry, written is int, cancellationToken).ConfigureAwait(false);
                if (failure is { } savepointFailure)
                {
                    return savepointFailure;
                }
            }

            return await CompleteAsync(
                entry,
                written,
                async () => await CompleteAsync(
                    entry,
                    await DocumentEngine.RunWriteStepsAsync(
                        [
                            () => FtsIndex.SyncAsync(conn, tx, schema.Name, prepared.Id, prepared.SearchText, freshInsert: false, cancellationToken),
                            () => OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, prepared.Id, entry.Hlc, entry.OriginNode, deleted: false, cancellationToken),
                        ],
                        0).ConfigureAwait(false),
                    () => FinishWithReleasedAsync(conn, tx, schemas, schema, entry, prepared.Id, previousRow, displaced, replayDepth, now, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    private static async ValueTask<ApplyRemoteOpOutcome> DisplaceIncomingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        DisplacedRow previous,
        UniqueIncomingLost winner,
        string now,
        CancellationToken cancellationToken)
    {
        var marked = await MarkDisplacedUniquesAsync(conn, tx, slot: null, cancellationToken).ConfigureAwait(false);
        if (MapSavepointFailure(entry, marked) is { } markFailure)
        {
            return markFailure;
        }

        if (previous.Exists)
        {
            var opened = await SqliteAdapter.ExecuteAsync(conn, tx, "SAVEPOINT ts_unique_resolve;", [], cancellationToken).ConfigureAwait(false);
            if (MapSavepointFailure(entry, opened) is { } openFailure)
            {
                return openFailure;
            }

            var removed = await EvictLosingRowAsync(
                conn, tx, schemas, schema, winner.WinnerHlc, winner.WinnerOrigin, previous.Id,
                new DocVersionRecord(entry.Hlc, entry.OriginNode), cancellationToken).ConfigureAwait(false);
            var closed = await FinishResolveAsync(conn, tx, entry, removed is int, cancellationToken).ConfigureAwait(false);
            if (closed is { } closeFailure)
            {
                return closeFailure;
            }

            if (MapSavepointFailure(entry, removed) is { } removalFailure)
            {
                return removalFailure;
            }

            if (await ReinstateReleasedAsync(conn, tx, schemas, schema, previous, previous.Id, now, cancellationToken).ConfigureAwait(false) is StorageFailure replayFailure)
            {
                return replayFailure;
            }
        }
        else
        {
            var version = await OpLogWriter.UpsertDocVersionAsync(
                conn, tx, schema.Name, previous.Id, entry.Hlc, entry.OriginNode, deleted: true, cancellationToken).ConfigureAwait(false);
            if (MapSavepointFailure(entry, version) is { } versionFailure)
            {
                return versionFailure;
            }
        }

        var outcome = await RecordSupersededAsync(conn, tx, entry, winner.WinnerHlc, winner.WinnerOrigin, now, cancellationToken).ConfigureAwait(false);
        return outcome is RemoteOpSuperseded superseded ? superseded with { DisplacedDocument = previous.Exists } : outcome;
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> FinishResolveAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        bool keepChanges,
        CancellationToken cancellationToken)
    {
        var sql = keepChanges
            ? "RELEASE SAVEPOINT ts_unique_resolve;"
            : "ROLLBACK TO SAVEPOINT ts_unique_resolve; RELEASE SAVEPOINT ts_unique_resolve;";
        var closed = await SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken).ConfigureAwait(false);
        return MapSavepointFailure(entry, closed);
    }

    private static ApplyRemoteOpOutcome? MapSavepointFailure(OpLogEntry entry, SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => Invalid(entry, u.Detail),
        SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
        SqliteConstraintViolation c => Invalid(entry, c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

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
            var colValues = prepared.ColumnValues;
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                var pName = $"@c{i}";
                columns.Add(Identifiers.Quote(Identifiers.FieldColumn(field.Name)));
                values.Add(pName);
                var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
                parameters.Add((pName, val));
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

    private static async ValueTask<UniqueResolution> ResolveUniqueCollisionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        SnapshotRow row,
        CancellationToken cancellationToken)
    {
        var conflict = await FindUniqueConflictAsync(conn, tx, schema, row, cancellationToken).ConfigureAwait(false);
        return conflict switch
        {
            UniqueConflictRow existing => await ArbitrateAsync(conn, tx, schemas, schema, entry, incomingId, existing.Id, cancellationToken).ConfigureAwait(false),
            UniqueConflictNone => Invalid(entry, "Unique constraint violated but no conflicting row could be resolved."),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<UniqueResolution> ArbitrateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        string existingId,
        CancellationToken cancellationToken)
    {
        var version = await ReadDocVersionAsync(conn, tx, entry.Collection, existingId, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord record => await DecideAsync(conn, tx, schemas, schema, entry, incomingId, existingId, record, cancellationToken).ConfigureAwait(false),
            DocVersionMissing => await DecideAsync(conn, tx, schemas, schema, entry, incomingId, existingId, new DocVersionRecord(0, string.Empty), cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<UniqueResolution> DecideAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string incomingId,
        string existingId,
        DocVersionRecord current,
        CancellationToken cancellationToken)
    {
        if (!IncomingBeats(entry.Hlc, entry.OriginNode, incomingId, current.Hlc, current.OriginNode, existingId))
        {
            return new UniqueIncomingLost(current.Hlc, current.OriginNode);
        }

        var displacedRead = await ReadDisplacedAsync(conn, tx, schema, existingId, cancellationToken).ConfigureAwait(false);
        return displacedRead switch
        {
            DisplacedRow displaced => await EvictAndReportAsync(conn, tx, schemas, schema, entry, existingId, current, displaced, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<UniqueResolution> EvictAndReportAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        OpLogEntry entry,
        string existingId,
        DocVersionRecord current,
        DisplacedRow displaced,
        CancellationToken cancellationToken)
    {
        var evicted = await EvictLosingRowAsync(conn, tx, schemas, schema, entry.Hlc, entry.OriginNode, existingId, current, cancellationToken).ConfigureAwait(false);
        return evicted switch
        {
            int => new UniqueRowEvicted(existingId, displaced),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, $"Evicting unique loser '{existingId}' is blocked by a restricting reference: {fk.Detail}"),
            SqliteUniqueViolation u => Invalid(entry, u.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    internal static async ValueTask<SqliteWriteOutcome> EvictLosingRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        long winnerHlc,
        string winnerOrigin,
        string loserId,
        DocVersionRecord loserVersion,
        CancellationToken cancellationToken,
        List<string>? removedChildren = null)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        return await DocumentEngine.RunWriteStepsAsync(
            [
                () => CleanCascadedChildrenAsync(conn, tx, schemas, schema.Name, loserId, winnerHlc, winnerOrigin, cancellationToken, removedChildren),
                () => FtsIndex.RemoveAsync(conn, tx, schema.Name, loserId, cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE id = @id;", [("@id", loserId)], cancellationToken),
                () => OpLogWriter.UpsertDocVersionAsync(conn, tx, schema.Name, loserId, loserVersion.Hlc, loserVersion.OriginNode, deleted: true, cancellationToken),
            ],
            0).ConfigureAwait(false);
    }

    internal static int UniqueGroupCount(CollectionDefinition schema) => UniqueFieldGroups(schema).Count;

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
                async () => await CompleteAsync(
                    entry,
                    await SqliteAdapter.ExecuteAsync(
                        conn,
                        tx,
                        ReplicationSchema.UpsertPendingDatabaseDeleteSql,
                        [
                            ("@key", payload.DatabaseKey),
                            ("@opId", entry.OpId),
                            ("@hlc", entry.Hlc),
                            ("@origin", entry.OriginNode),
                            ("@reason", "Awaiting local deletion."),
                            ("@attempts", 0),
                            ("@at", now),
                        ],
                        cancellationToken).ConfigureAwait(false),
                    () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false),
        };
    }
}
