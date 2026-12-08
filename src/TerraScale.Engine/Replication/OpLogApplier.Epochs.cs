using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly union CollectionEpochOutcome(CollectionEpoch, StorageFailure);

internal readonly record struct IncarnationBounds(CollectionHistory History, long Floor);

internal readonly union IncarnationBoundsOutcome(IncarnationBounds, StorageFailure);

internal static partial class OpLogApplier
{
    internal const string EpochFloorMetaKey = "epoch_floor";

    internal const string EpochFloorSql = $"COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = '{EpochFloorMetaKey}'), 0)";

    internal const string RaiseEpochFloorSql = $"""
        UPDATE _ts_deferred_ops SET wait_key = '', next_attempt_at = @now
        WHERE wait_key LIKE 'drop:%' AND epoch_hlc <= @floor AND @floor > {EpochFloorSql};
        INSERT INTO _ts_meta (key, value) VALUES ('{EpochFloorMetaKey}', CAST(@floor AS TEXT))
        ON CONFLICT(key) DO UPDATE SET value = excluded.value WHERE CAST(value AS INTEGER) < CAST(excluded.value AS INTEGER);
        """;

    internal const string EpochedMarker = "\"epoched\":true";

    internal const string MarkedDdlSql = $"(instr(payload, '{EpochedMarker}') > 0)";

    internal const string DdlKindsSql = $"kind IN ('{OpLogKinds.CollectionCreate}', '{OpLogKinds.CollectionDrop}')";

    internal static string InCurrentIncarnationSql(string alias) => $"""
        (CASE WHEN {alias}.epoch_hlc IS NULL THEN {alias}.hlc > @incAnyDrop
            ELSE NOT IFNULL((@incEpochHlc > @incFloor AND (@incEpochHlc, @incEpochOrigin) > ({alias}.epoch_hlc, {alias}.epoch_origin))
                OR (@incLessHlc >= {alias}.hlc AND (@incLessHlc, @incLessOrigin) > ({alias}.epoch_hlc, {alias}.epoch_origin)), 0) END)
        """;

    private static readonly string HistorySql = $"""
        SELECT b.hlc, b.origin_node, m.hlc, m.origin_node, u.hlc, u.origin_node
        FROM (SELECT 1) one
        LEFT JOIN ({LatestDdlSql(OpLogKinds.CollectionCreate, 0, string.Empty)}) b ON 1
        LEFT JOIN ({LatestDdlSql(OpLogKinds.CollectionDrop, 1, string.Empty)}) m ON 1
        LEFT JOIN ({LatestDdlSql(OpLogKinds.CollectionDrop, 0, string.Empty)}) u ON 1;
        """;

    private static readonly string DemotedDropSql = $"{LatestDdlSql(OpLogKinds.CollectionDrop, 1, " AND (hlc, origin_node) < (@hlc, @origin)")};";

    private static readonly string NamedDropSql = $"""
        SELECT EXISTS (SELECT 1 FROM _ts_oplog WHERE collection = @collection AND kind = '{OpLogKinds.CollectionDrop}' AND {DdlKindsSql} AND {MarkedDdlSql} = 1 AND hlc = @hlc AND origin_node = @origin)
            OR EXISTS (SELECT 1 FROM _ts_oplog WHERE collection = @collection AND kind = '{OpLogKinds.CollectionDrop}' AND {DdlKindsSql} AND {MarkedDdlSql} = 0 AND hlc = @hlc AND origin_node = @origin);
        """;

    private static string LatestDdlSql(string kind, int marked, string bound) =>
        $"SELECT hlc, origin_node FROM _ts_oplog WHERE collection = @collection AND kind = '{kind}' AND {DdlKindsSql} AND {MarkedDdlSql} = {marked}{bound} ORDER BY hlc DESC, origin_node DESC LIMIT 1";

    internal static OpLogEntry ReadStoredEntry(SqliteDataReader reader, int epochOffset = 9) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8))
        {
            Epoch = ReadEpochColumns(reader, epochOffset),
        };

    internal static CollectionEpoch? ReadEpochColumns(SqliteDataReader reader, int offset) =>
        reader.IsDBNull(offset) ? null : new CollectionEpoch(reader.GetInt64(offset), reader.IsDBNull(offset + 1) ? string.Empty : reader.GetString(offset + 1));

    private static RemoteOpInvalid? ValidateEpoch(OpLogEntry entry) =>
        entry.Epoch is { } epoch && (epoch.Hlc < 0 || epoch.OriginNode is null || (epoch.Hlc > 0) == (epoch.OriginNode.Length == 0))
            ? new RemoteOpInvalid(entry.OpId, "Collection epoch is malformed.")
            : null;

    internal static OpLogEntry WithPayloadEpoch(OpLogEntry entry) =>
        entry.Epoch is null
        && entry.Kind is OpLogKinds.CollectionCreate or OpLogKinds.CollectionDrop
        && entry.Payload is { } payload
        && payload.Contains(EpochedMarker, StringComparison.Ordinal)
        && EngineJson.ParseDdlEpoch(payload) is DdlEpochPayload { Epoch: { } carried }
            ? entry with { Epoch = carried }
            : entry;

    internal static async ValueTask<CollectionHistoryOutcome> ReadHistoryAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CollectionHistoryCache? histories,
        CancellationToken cancellationToken)
    {
        if (histories?.Find(collection) is { } cached)
        {
            return cached;
        }

        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            HistorySql,
            [("@collection", collection)],
            static reader => new CollectionHistory(EpochAt(reader, 0), EpochAt(reader, 2), EpochAt(reader, 4), CollectionEpoch.None),
            cancellationToken).ConfigureAwait(false);
        CollectionHistoryOutcome read = rows switch
        {
            IReadOnlyList<CollectionHistory> found when found.Count > 0 => await WithDemotedDropAsync(conn, tx, collection, found[0], cancellationToken).ConfigureAwait(false),
            IReadOnlyList<CollectionHistory> => new StorageFailure("The collection history query returned no row."),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        if (histories is not null && read is CollectionHistory history)
        {
            histories.Store(collection, history);
        }

        return read;
    }

    internal static async ValueTask<IncarnationBoundsOutcome> ReadIncarnationBoundsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken)
    {
        var history = await ReadHistoryAsync(conn, tx, collection, null, cancellationToken).ConfigureAwait(false);
        var floor = await ReadEpochFloorAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return history switch
        {
            CollectionHistory read => floor switch
            {
                long value => (IncarnationBoundsOutcome)new IncarnationBounds(read, value),
                StorageFailure f => f,
            },
            StorageFailure f => f,
        };
    }

    internal static (string Name, object? Value)[] IncarnationParameters(IncarnationBounds bounds)
    {
        var epoch = bounds.History.EpochDrop;
        var epochless = bounds.History.EpochlessDrop;
        return
        [
            ("@incAnyDrop", bounds.History.AnyDrop.Hlc),
            ("@incFloor", bounds.Floor),
            ("@incEpochHlc", epoch.Hlc),
            ("@incEpochOrigin", epoch.OriginNode),
            ("@incLessHlc", epochless == CollectionEpoch.None ? -1L : epochless.Hlc),
            ("@incLessOrigin", epochless.OriginNode),
        ];
    }

    private static CollectionEpoch EpochAt(SqliteDataReader reader, int offset) =>
        reader.IsDBNull(offset) ? CollectionEpoch.None : new CollectionEpoch(reader.GetInt64(offset), reader.GetString(offset + 1));

    private static async ValueTask<CollectionHistoryOutcome> WithDemotedDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CollectionHistory history,
        CancellationToken cancellationToken)
    {
        if (history.MarkedDrop.CompareTo(history.BaseCreate) < 0)
        {
            return history with { DemotedDrop = history.MarkedDrop };
        }

        if (history.BaseCreate == CollectionEpoch.None)
        {
            return history;
        }

        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            DemotedDropSql,
            [("@collection", collection), ("@hlc", history.BaseCreate.Hlc), ("@origin", history.BaseCreate.OriginNode)],
            static reader => EpochAt(reader, 0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<CollectionEpoch> found when found.Count > 0 => history with { DemotedDrop = found[0] },
            IReadOnlyList<CollectionEpoch> => history,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<EpochFloorOutcome> ReadEpochFloorAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        var floor = await SqliteAdapter.ScalarAsync(conn, tx, $"SELECT {EpochFloorSql};", [], cancellationToken).ConfigureAwait(false);
        return floor switch
        {
            SqliteScalarValue { Value: long value } => value,
            SqliteScalarValue => new StorageFailure("The collection epoch floor is not an integer."),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static CollectionEpoch AboveFloor(CollectionEpoch epoch, long floor) => epoch.Hlc > floor ? epoch : CollectionEpoch.None;

    private static async ValueTask<ApplyRemoteOpOutcome?> IncarnationGateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        if (entry.Epoch is not { } written)
        {
            return await StaleIncarnationAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false);
        }

        return await EpochGateAsync(conn, tx, entry, written, history, now, cancellationToken).ConfigureAwait(false)
            ?? await EpochlessDropAfterAsync(conn, tx, entry, written, history, create: false, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> EpochlessDropAfterAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionEpoch written,
        CollectionHistory history,
        bool create,
        string now,
        CancellationToken cancellationToken)
    {
        var latest = history.EpochlessDrop;
        if (latest.CompareTo(written) <= 0)
        {
            return null;
        }

        if (!IncomingWins(entry, new DocVersionRecord(latest.Hlc, latest.OriginNode)))
        {
            return await RecordSupersededAsync(conn, tx, entry, latest.Hlc, latest.OriginNode, now, cancellationToken).ConfigureAwait(false);
        }

        return create
            ? null
            : await SupersededByEarlierDropAsync(conn, tx, entry, new CollectionDropRecord(latest.Hlc, latest.OriginNode), now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> EpochGateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionEpoch written,
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        var latest = history.EpochDrop;
        if (written == latest)
        {
            return null;
        }

        var floor = await ReadEpochFloorAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return floor switch
        {
            long value when AboveFloor(written, value).CompareTo(AboveFloor(latest, value)) < 0 =>
                await RecordSupersededAsync(conn, tx, entry, latest.Hlc, latest.OriginNode, now, cancellationToken).ConfigureAwait(false),
            long value when AboveFloor(written, value).CompareTo(AboveFloor(latest, value)) > 0 =>
                await NamedDropAsync(conn, tx, entry, written, AboveFloor(latest, value), cancellationToken).ConfigureAwait(false),
            long => null,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> StageEpochDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionHistory history,
        string now,
        CancellationToken cancellationToken)
    {
        if (history.CreatedAfter(entry))
        {
            return null;
        }

        var current = history.EpochDrop;
        if (new CollectionEpoch(entry.Hlc, entry.OriginNode).CompareTo(current) <= 0)
        {
            return await RecordSupersededAsync(conn, tx, entry, current.Hlc, current.OriginNode, now, cancellationToken).ConfigureAwait(false);
        }

        return schemas.ContainsKey(entry.Collection)
            ? await CompleteAsync(
                entry,
                await DocumentEngine.ApplyDropCollectionDdlAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false)
            : await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> NamedDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        CollectionEpoch written,
        CollectionEpoch current,
        CancellationToken cancellationToken)
    {
        var present = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            NamedDropSql,
            [("@collection", entry.Collection), ("@hlc", written.Hlc), ("@origin", written.OriginNode)],
            cancellationToken).ConfigureAwait(false);
        return present switch
        {
            SqliteScalarValue { Value: long flag } when flag != 0 => null,
            SqliteScalarValue => new RemoteOpDeferred(
                entry.OpId,
                $"Written after drop '{written.Format()}' of collection '{entry.Collection}', which has not been applied here yet (latest drop here: '{current.Format()}').")
            {
                WaitsOnDrop = true,
            },
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
