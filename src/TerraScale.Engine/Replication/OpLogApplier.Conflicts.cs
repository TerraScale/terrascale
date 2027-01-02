using System.Runtime.CompilerServices;
using System.Text;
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

internal sealed class CompiledUpsertPlan(
    string namedUpsertSql,
    string positionalUpsertSql,
    string positionalUpsertReturningRowidSql,
    int uniqueGroupCount)
{
    public string NamedUpsertSql { get; } = namedUpsertSql;
    public string PositionalUpsertSql { get; } = positionalUpsertSql;
    public string PositionalUpsertReturningRowidSql { get; } = positionalUpsertReturningRowidSql;
    public int UniqueGroupCount { get; } = uniqueGroupCount;
}

internal sealed class WatermarkAccumulator
{
    private const string UpsertWatermarkSql = """
        INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at)
        VALUES (@origin, @seq, @hlc, @now)
        ON CONFLICT(origin_node) DO UPDATE SET
            max_seq = MAX(max_seq, excluded.max_seq),
            max_hlc = MAX(max_hlc, excluded.max_hlc),
            updated_at = excluded.updated_at;
        """;

    private string? _firstOrigin;
    private long _firstMaxSeq;
    private long _firstMaxHlc;
    private Dictionary<string, (long MaxSeq, long MaxHlc)>? _others;

    public string? FirstOrigin => _firstOrigin;
    public long FirstMaxSeq => _firstMaxSeq;
    public long FirstMaxHlc => _firstMaxHlc;
    public Dictionary<string, (long MaxSeq, long MaxHlc)>? Others => _others;

    public void Record(string originNode, long seq, long hlc)
    {
        if (_firstOrigin is null) { _firstOrigin = originNode; _firstMaxSeq = seq; _firstMaxHlc = hlc; return; }
        if (ReferenceEquals(_firstOrigin, originNode) || string.Equals(_firstOrigin, originNode, StringComparison.Ordinal))
        {
            if (seq > _firstMaxSeq) { _firstMaxSeq = seq; }
            if (hlc > _firstMaxHlc) { _firstMaxHlc = hlc; }
            return;
        }
        _others ??= new Dictionary<string, (long MaxSeq, long MaxHlc)>(2, StringComparer.Ordinal);
        _others[originNode] = _others.TryGetValue(originNode, out var existing)
            ? (Math.Max(existing.MaxSeq, seq), Math.Max(existing.MaxHlc, hlc))
            : (seq, hlc);
    }

    public async ValueTask<SqliteWriteOutcome> FlushAsync(SqliteConnection conn, SqliteTransaction tx, string now, CancellationToken cancellationToken)
    {
        if (_firstOrigin is null) { return 0; }
        var firstOutcome = await SqliteAdapter.ExecuteAsync(
            conn, tx, UpsertWatermarkSql,
            [("@origin", _firstOrigin), ("@seq", _firstMaxSeq), ("@hlc", _firstMaxHlc), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        if (firstOutcome is not int || _others is null) { return firstOutcome is int ? 1 : firstOutcome; }
        foreach (var (origin, (maxSeq, maxHlc)) in _others)
        {
            var outcome = await SqliteAdapter.ExecuteAsync(
                conn, tx, UpsertWatermarkSql,
                [("@origin", origin), ("@seq", maxSeq), ("@hlc", maxHlc), ("@now", now)],
                cancellationToken).ConfigureAwait(false);
            if (outcome is not int) { return outcome; }
        }
        return 1 + _others.Count;
    }

    public void ApplyToHotSlot(DbLeaseSlot slot)
    {
        if (_firstOrigin is null) { return; }
        if (_firstMaxSeq > 0 || _firstMaxHlc > 0) { slot.UpdateOriginWatermark(_firstOrigin, _firstMaxSeq, _firstMaxHlc); }
        if (_others is null) { return; }
        foreach (var (origin, (maxSeq, maxHlc)) in _others)
        {
            if (maxSeq > 0 || maxHlc > 0) { slot.UpdateOriginWatermark(origin, maxSeq, maxHlc); }
        }
    }
}

internal static partial class OpLogApplier
{
    private static readonly ConditionalWeakTable<CompiledCollection, CompiledUpsertPlan> UpsertPlanCache = new();

    private static readonly string[] ColumnParamNames = BuildColumnParamNames();

    private sealed record SnapshotRow(
        string Table,
        IReadOnlyList<string> Columns,
        IReadOnlyList<string> Values,
        IReadOnlyList<(string Name, object? Value)> Parameters);

    private static string[] BuildColumnParamNames()
    {
        var names = new string[64];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = $"@c{i}";
        }

        return names;
    }

    private static string ColumnParamName(int index) =>
        (uint)index < (uint)ColumnParamNames.Length ? ColumnParamNames[index] : $"@c{index}";

    internal static CompiledUpsertPlan GetUpsertPlan(CompiledCollection compiled) =>
        UpsertPlanCache.GetValue(compiled, static c => BuildUpsertPlan(c));

    private static CompiledUpsertPlan BuildUpsertPlan(CompiledCollection compiled)
    {
        var schema = compiled.Schema;
        var namedSql = BuildUpsertSql(schema, compiled.QuotedTable, compiled.QuotedFieldColumns, positional: false, returningRowid: false);
        var positionalSql = BuildUpsertSql(schema, compiled.QuotedTable, compiled.QuotedFieldColumns, positional: true, returningRowid: false);
        var positionalRowidSql = compiled.HasSearchableFields
            ? BuildUpsertSql(schema, compiled.QuotedTable, compiled.QuotedFieldColumns, positional: true, returningRowid: true)
            : positionalSql;
        var uniqueCount = compiled.HasUniqueGroups ? UniqueFieldGroups(schema).Count : 0;
        return new CompiledUpsertPlan(namedSql, positionalSql, positionalRowidSql, uniqueCount);
    }

    private static string BuildNamedUpsertSql(CollectionDefinition schema) =>
        BuildUpsertSql(schema, Identifiers.Quote(Identifiers.CollectionTable(schema.Name)), null, positional: false, returningRowid: false);

    private static string BuildUpsertSql(
        CollectionDefinition schema,
        string quotedTable,
        string[]? quotedFieldColumns,
        bool positional,
        bool returningRowid)
    {
        var cols = new StringBuilder(128).Append("id, _created_at, _updated_at");
        var vals = new StringBuilder(64).Append(positional ? "?1, ?2, ?3" : "@id, @created, @updated");
        var sets = new StringBuilder(128).Append("_created_at = excluded._created_at, _updated_at = excluded._updated_at");
        var nextParam = 4;

        if (schema.Mode == CollectionMode.Schemaless)
        {
            cols.Append(", _data");
            vals.Append(positional ? ", ?4" : ", @data");
            sets.Append(", _data = excluded._data");
        }
        else
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var col = quotedFieldColumns is not null
                    ? quotedFieldColumns[i]
                    : Identifiers.Quote(Identifiers.FieldColumn(schema.Fields[i].Name));
                cols.Append(", ").Append(col);
                if (positional)
                {
                    vals.Append(", ?").Append(nextParam++);
                }
                else
                {
                    vals.Append(", ").Append(ColumnParamName(i));
                }

                sets.Append(", ").Append(col).Append(" = excluded.").Append(col);
            }

            if (schema.Mode == CollectionMode.Hybrid)
            {
                cols.Append(", _extra");
                if (positional)
                {
                    vals.Append(", ?").Append(nextParam);
                }
                else
                {
                    vals.Append(", @extra");
                }

                sets.Append(", _extra = excluded._extra");
            }
        }

        var suffix = returningRowid ? " RETURNING rowid;" : ";";
        return $"INSERT INTO {quotedTable} ({cols}) VALUES ({vals}) ON CONFLICT(id) DO UPDATE SET {sets}{suffix}";
    }

    private static bool HasSearchableFields(CollectionDefinition schema)
    {
        if (schema.Mode != CollectionMode.Schema && schema.SearchUndeclared != false)
        {
            return true;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Searchable)
            {
                return true;
            }
        }

        return false;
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
        CompiledCollection? compiled,
        OpLogEntry entry,
        PreparedDocument prepared,
        string createdAt,
        string updatedAt,
        string now,
        int replayDepth,
        bool isNewDoc,
        WatermarkAccumulator? watermarks,
        bool compactStorage,
        CancellationToken cancellationToken)
    {
        var plan = compiled is not null ? GetUpsertPlan(compiled) : null;
        var upsertSql = plan is not null ? plan.NamedUpsertSql : BuildNamedUpsertSql(schema);
        var uniqueGroupCount = plan is not null ? plan.UniqueGroupCount : UniqueGroupCount(schema);
        var hasSearchable = compiled is not null ? compiled.HasSearchableFields : HasSearchableFields(schema);
        var parameters = BuildSnapshotParameters(schema, compiled, prepared, createdAt, updatedAt, compactStorage);
        SnapshotRow? lazyRow = null;
        var resolving = false;
        List<DisplacedRow>? displaced = null;
        var previous = uniqueGroupCount > 0 && !isNewDoc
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
            var written = await SqliteAdapter.ExecuteAsync(conn, tx, upsertSql, parameters, cancellationToken).ConfigureAwait(false);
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

                lazyRow ??= BuildSnapshotRow(schema, parameters);
                var resolution = await ResolveUniqueCollisionAsync(conn, tx, schemas, schema, entry, prepared.Id, lazyRow, cancellationToken).ConfigureAwait(false);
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
                async () =>
                {
                    SqliteWriteOutcome metadataOutcome;
                    if (hasSearchable)
                    {
                        var ftsOutcome = compiled is { IsContentlessFts: true }
                            ? await SyncContentlessFtsAsync(conn, tx, compiled, prepared.Id, prepared.SearchText, cancellationToken).ConfigureAwait(false)
                            : await FtsIndex.SyncAsync(conn, tx, schema.Name, prepared.Id, prepared.SearchText, freshInsert: false, cancellationToken).ConfigureAwait(false);
                        metadataOutcome = ftsOutcome is int
                            ? await OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, prepared.Id, entry.Hlc, entry.OriginNode, deleted: false, cancellationToken).ConfigureAwait(false)
                            : ftsOutcome;
                    }
                    else
                    {
                        metadataOutcome = await OpLogWriter.UpsertDocVersionAsync(conn, tx, entry.Collection, prepared.Id, entry.Hlc, entry.OriginNode, deleted: false, cancellationToken).ConfigureAwait(false);
                    }

                    return await CompleteAsync(
                        entry,
                        metadataOutcome,
                        () => replayDepth == 0 && previousRow.Groups.Count == 0 && displaced is not { Count: > 0 }
                            ? RecordAppliedAsync(conn, tx, entry, now, watermarks, cancellationToken)
                            : FinishWithReleasedAsync(conn, tx, schemas, schema, entry, prepared.Id, previousRow, displaced, replayDepth, now, cancellationToken)).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
    }

    private static async ValueTask<SqliteWriteOutcome> SyncContentlessFtsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        string id,
        string searchText,
        CancellationToken cancellationToken)
    {
        var rowidOutcome = await FtsIndex.LookupRowidAsync(conn, tx, compiled.Schema.Name, id, cancellationToken).ConfigureAwait(false);
        if (rowidOutcome is SqliteBusy busy) { return busy; }
        if (rowidOutcome is SqliteStorageFailure failure) { return failure; }
        if (rowidOutcome is not IReadOnlyList<long> { Count: > 0 } found || found[0] <= 0) { return 0; }
        var rowid = found[0];

        var deleted = await FtsIndex.DeleteRowidAsync(conn, tx, compiled.Schema.Name, rowid, cancellationToken).ConfigureAwait(false);
        if (deleted is not int || searchText.Length == 0) { return deleted; }

        var fts = Identifiers.Quote(Identifiers.FtsTable(compiled.Schema.Name));
        return await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"INSERT INTO {fts} (rowid, content) VALUES (@rowid, @content);",
            [("@rowid", rowid), ("@content", searchText)],
            cancellationToken).ConfigureAwait(false);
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
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static (string Name, object? Value)[] BuildSnapshotParameters(
        CollectionDefinition schema,
        CompiledCollection? compiled,
        PreparedDocument prepared,
        string createdAt,
        string updatedAt,
        bool compactStorage)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            var allowData = compactStorage && compiled is not null && !compiled.HasLegacyExpressionIndexOnColumn("_data");
            return [("@id", prepared.Id), ("@created", createdAt), ("@updated", updatedAt), ("@data", CompactWriteHelpers.EncodeCompactJsonValue(prepared.FullDataJson, allowData, 0UL))];
        }

        var fieldCount = schema.Fields.Count;
        var extraCount = schema.Mode == CollectionMode.Hybrid ? 1 : 0;
        var parameters = new (string Name, object? Value)[3 + fieldCount + extraCount];
        parameters[0] = ("@id", prepared.Id);
        parameters[1] = ("@created", createdAt);
        parameters[2] = ("@updated", updatedAt);
        var colValues = prepared.ColumnValues;
        for (var i = 0; i < fieldCount; i++)
        {
            var field = schema.Fields[i];
            var val = colValues is not null ? colValues[i] : prepared.Columns.GetValueOrDefault(field.Name);
            if (compactStorage && compiled is not null && field.Type == FieldType.Json && val is string json)
            {
                var allowJson = !compiled.IsCompressionBlockedForColumn(Identifiers.FieldColumn(field.Name));
                val = CompactWriteHelpers.EncodeCompactJsonValue(json, allowJson, 0UL);
            }
            parameters[3 + i] = (ColumnParamName(i), val);
        }

        if (extraCount != 0)
        {
            var allowExtra = compactStorage && compiled is not null && !compiled.HasLegacyExpressionIndexOnColumn("_extra");
            object extraVal = ReferenceEquals(prepared.ExtraJson, "{}") || prepared.ExtraJson == "{}"
                ? "{}"
                : CompactWriteHelpers.EncodeCompactJsonValue(prepared.ExtraJson, allowExtra, 0UL);
            parameters[3 + fieldCount] = ("@extra", extraVal);
        }

        return parameters;
    }

    private static SnapshotRow BuildSnapshotRow(CollectionDefinition schema, (string Name, object? Value)[] parameters)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var columns = new List<string>(parameters.Length) { "id", "_created_at", "_updated_at" };
        var values = new List<string>(parameters.Length) { "@id", "@created", "@updated" };
        if (schema.Mode == CollectionMode.Schemaless)
        {
            columns.Add("_data");
            values.Add("@data");
        }
        else
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                columns.Add(Identifiers.Quote(Identifiers.FieldColumn(schema.Fields[i].Name)));
                values.Add(ColumnParamName(i));
            }
            if (schema.Mode == CollectionMode.Hybrid)
            {
                columns.Add("_extra");
                values.Add("@extra");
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
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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
        return await DocumentEngine.RunWriteStepsAsync(
            [
                () => DeleteReplicatedRowAsync(conn, tx, DeleteChildEdge.Build(schemas), schema.Name, loserId, winnerHlc, winnerOrigin, cancellationToken, removedChildren),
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
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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

            var left = SchemaCompiler.ResolveFieldExpression(schema, fields[i], "e", wrapJson: true);
            var right = SchemaCompiler.ResolveFieldExpression(schema, fields[i], "x", wrapJson: true);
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
            DatabaseDeletePayload payload when DocumentEngine.IsPlatformDatabaseKey(payload.DatabaseKey) =>
                Invalid(entry, "Platform databases cannot be deleted."),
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
                            ("@seeded", 0),
                        ],
                        cancellationToken).ConfigureAwait(false),
                    () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false),
        };
    }
}
