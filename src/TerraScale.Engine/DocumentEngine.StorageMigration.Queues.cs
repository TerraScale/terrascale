using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string QueueMigrationDictPrefix = "__q:";
    private const int QueueMigrationDictSampleLimit = 96;
    private const int QueueMigrationDictMinSamples = 48;
    private const int QueueMigrationDictMinSampleBytes = 64;
    private const int QueueMigrationDictMaxSampleBytes = 64 * 1024;
    private const string QueueMigrationJobsCheckSql =
        "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = '_ts_jobs' LIMIT 1;";
    private const string QueueMigrationDistinctQueuesSql =
        "SELECT DISTINCT queue FROM _ts_jobs ORDER BY queue ASC;";
    private const string QueueMigrationSampleBodiesSql =
        "SELECT typeof(body), body FROM _ts_jobs WHERE queue = @queue ORDER BY rowid ASC LIMIT @limit;";
    private const string QueueMigrationBatchSql =
        "SELECT rowid, queue, typeof(body), body FROM _ts_jobs WHERE rowid > @after ORDER BY rowid ASC LIMIT @limit;";
    private const string QueueMigrationUpdateBodySql =
        "UPDATE _ts_jobs SET body = @body WHERE rowid = @rowid;";

    private readonly record struct QueueJobMigrationRow(long Rowid, string Queue, byte[]? RawBody);

    private async ValueTask<StoragePhaseResult<long>> MigrateOpLogAsync(
        string databaseKey,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        var probe = await WithMigrationTxAsync(
            databaseKey,
            async (conn, tx, _) =>
            {
                var hasOpLog = await SqliteAdapter.ScalarAsync(conn, tx, StorageMigrationOpLogCheckSql, [], cancellationToken).ConfigureAwait(false) is SqliteScalarValue { Value: long };
                var failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, StorageMigrationDropLegacyOpLogIdxSql, [], cancellationToken).ConfigureAwait(false));
                return failure is { } dropFailure ? (StoragePhaseResult<bool>)dropFailure : hasOpLog;
            },
            cancellationToken).ConfigureAwait(false);

        if (probe is bool exists)
        {
            if (!exists) { return 0L; }
        }
        else
        {
            return PropagatePhase<bool, long>(probe);
        }

        return await RunMigrationBatchesAsync(
            databaseKey,
            batchPause,
            after => MigrateOpLogBatchAsync(databaseKey, after, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<StoragePhaseResult<MigrationBatchStep>> MigrateOpLogBatchAsync(
        string databaseKey,
        long afterSeq,
        CancellationToken cancellationToken) =>
        WithMigrationTxAsync(
            databaseKey,
            async (conn, tx, _) =>
            {
                var queried = await SqliteAdapter.QueryAsync(
                    conn,
                    tx,
                    StorageMigrationOpLogBatchSql,
                    [("@after", afterSeq), ("@limit", StorageMigrationBatchSize)],
                    static reader => new OpLogMigrationRow(reader.GetInt64(0), reader.GetString(1)),
                    cancellationToken).ConfigureAwait(false);

                if (queried is not IReadOnlyList<OpLogMigrationRow> rows)
                {
                    return (StoragePhaseResult<MigrationBatchStep>)MapQueryFailure(queried);
                }

                var maxSeq = afterSeq;
                long updated = 0;
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (row.Seq > maxSeq) { maxSeq = row.Seq; }

                    var utf8 = Encoding.UTF8.GetBytes(row.Payload);
                    if (utf8.Length is < StorageMigrationOpLogMinBytes or > StorageMigrationMaxOpLogPayloadBytes
                        || !PayloadCodec.TryCompressStandalone(utf8, out var blob, minBytes: StorageMigrationOpLogMinBytes)
                        || blob.Length >= utf8.Length)
                    {
                        continue;
                    }

                    if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, StorageMigrationOpLogUpdateSql, [("@payload", blob), ("@seq", row.Seq)], cancellationToken).ConfigureAwait(false)) is { } writeFailure)
                    {
                        return writeFailure;
                    }

                    updated++;
                }

                return new MigrationBatchStep(rows.Count, maxSeq, updated);
            },
            cancellationToken);

    private async ValueTask<StoragePhaseResult<long>> MigrateQueuesStorageAsync(
        string databaseKey,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        List<string> queues;
        Dictionary<string, ulong> existingDicts;

        var slot = _hot.TryEnterMaintenanceReader(databaseKey);
        if (slot is null) { return new StorageMigrationCold(databaseKey); }

        try
        {
            if (slot.State != HotState.Hot || !File.Exists(slot.Path)) { return new StorageMigrationCold(databaseKey); }
            await using var readConn = await OpenStorageMigrationReadOnlyAsync(slot.Path, cancellationToken).ConfigureAwait(false);
            if (readConn is null) { return 0L; }

            if (await SqliteAdapter.ScalarAsync(readConn, null, QueueMigrationJobsCheckSql, [], cancellationToken).ConfigureAwait(false) is not SqliteScalarValue { Value: long })
            {
                return 0L;
            }

            var queueQuery = await SqliteAdapter.QueryAsync(
                readConn,
                null,
                QueueMigrationDistinctQueuesSql,
                [],
                static reader => reader.GetString(0),
                cancellationToken).ConfigureAwait(false);
            if (queueQuery is not IReadOnlyList<string> foundQueues || foundQueues.Count == 0)
            {
                return 0L;
            }

            queues = new List<string>(foundQueues);
            existingDicts = await PayloadCodec.LoadDictionariesAsync(readConn, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.ExitReader();
        }

        var queueDictIds = new Dictionary<string, ulong>(queues.Count, StringComparer.Ordinal);
        for (var i = 0; i < queues.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var queue = queues[i];
            var dictKey = string.Concat(QueueMigrationDictPrefix, queue);
            if (existingDicts.TryGetValue(dictKey, out var knownId) && knownId != 0)
            {
                queueDictIds[queue] = knownId;
                continue;
            }

            var trained = await EnsureQueueMigrationDictAsync(databaseKey, queue, dictKey, cancellationToken).ConfigureAwait(false);
            if (trained is ulong id)
            {
                if (id != 0) { queueDictIds[queue] = id; }
            }
            else
            {
                return PropagatePhase<ulong, long>(trained);
            }
        }

        return await RunMigrationBatchesAsync(
            databaseKey,
            batchPause,
            after => MigrateQueueBodyBatchAsync(databaseKey, queueDictIds, after, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StoragePhaseResult<ulong>> EnsureQueueMigrationDictAsync(
        string databaseKey,
        string queue,
        string dictKey,
        CancellationToken cancellationToken)
    {
        var slot = _hot.TryEnterMaintenanceReader(databaseKey);
        if (slot is null) { return new StorageMigrationCold(databaseKey); }

        List<byte[]> samples;
        try
        {
            if (slot.State != HotState.Hot || !File.Exists(slot.Path)) { return new StorageMigrationCold(databaseKey); }
            await using var readConn = await OpenStorageMigrationReadOnlyAsync(slot.Path, cancellationToken).ConfigureAwait(false);
            if (readConn is null) { return 0UL; }

            var existing = await TryReadExistingDictIdAsync(readConn, null, dictKey, cancellationToken).ConfigureAwait(false);
            if (existing != 0) { return existing; }

            samples = await SampleQueueJobBodiesAsync(readConn, queue, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.ExitReader();
        }

        if (samples.Count < QueueMigrationDictMinSamples || !PayloadCodec.TryTrainDictionary(samples, out var dictId, out var dictBytes))
        {
            return 0UL;
        }

        return await PersistMigrationDictAsync(databaseKey, dictKey, dictId, dictBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<List<byte[]>> SampleQueueJobBodiesAsync(
        SqliteConnection conn,
        string queue,
        CancellationToken cancellationToken)
    {
        var samples = new List<byte[]>(QueueMigrationDictSampleLimit);
        var queried = await SqliteAdapter.QueryAsync(
            conn,
            null,
            QueueMigrationSampleBodiesSql,
            [("@queue", queue), ("@limit", QueueMigrationDictSampleLimit * 2)],
            static reader => ReadUnencodedJobBody(reader, 0, 1),
            cancellationToken).ConfigureAwait(false);

        if (queried is not IReadOnlyList<byte[]?> rows) { return samples; }

        for (var i = 0; i < rows.Count && samples.Count < QueueMigrationDictSampleLimit; i++)
        {
            if (rows[i] is { Length: >= QueueMigrationDictMinSampleBytes and <= QueueMigrationDictMaxSampleBytes } raw)
            {
                samples.Add(raw);
            }
        }

        return samples;
    }

    private ValueTask<StoragePhaseResult<MigrationBatchStep>> MigrateQueueBodyBatchAsync(
        string databaseKey,
        Dictionary<string, ulong> queueDictIds,
        long afterRowid,
        CancellationToken cancellationToken) =>
        WithMigrationTxAsync(
            databaseKey,
            async (conn, tx, _) =>
            {
                var queried = await SqliteAdapter.QueryAsync(
                    conn,
                    tx,
                    QueueMigrationBatchSql,
                    [("@after", afterRowid), ("@limit", StorageMigrationBatchSize)],
                    static reader => new QueueJobMigrationRow(reader.GetInt64(0), reader.GetString(1), ReadUnencodedJobBody(reader, 2, 3)),
                    cancellationToken).ConfigureAwait(false);

                if (queried is not IReadOnlyList<QueueJobMigrationRow> rows)
                {
                    return (StoragePhaseResult<MigrationBatchStep>)MapQueryFailure(queried);
                }

                var maxRowid = afterRowid;
                long updated = 0;
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (row.Rowid > maxRowid) { maxRowid = row.Rowid; }
                    if (row.RawBody is not { Length: > 0 } rawBody) { continue; }

                    var dictId = queueDictIds.GetValueOrDefault(row.Queue);
                    if (!PayloadCodec.TryEncodeJson(rawBody, dictId, out var encoded) || encoded.Length >= rawBody.Length)
                    {
                        continue;
                    }

                    if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, QueueMigrationUpdateBodySql, [("@body", encoded), ("@rowid", row.Rowid)], cancellationToken).ConfigureAwait(false)) is { } writeFailure)
                    {
                        return writeFailure;
                    }

                    updated++;
                }

                return new MigrationBatchStep(rows.Count, maxRowid, updated);
            },
            cancellationToken);

    private static byte[]? ReadUnencodedJobBody(SqliteDataReader reader, int typeOrdinal, int valueOrdinal)
    {
        if (reader.IsDBNull(typeOrdinal) || reader.IsDBNull(valueOrdinal)) { return null; }

        var kind = reader.GetString(typeOrdinal);
        if (string.Equals(kind, "text", StringComparison.Ordinal))
        {
            return Encoding.UTF8.GetBytes(reader.GetString(valueOrdinal));
        }

        if (string.Equals(kind, "blob", StringComparison.Ordinal))
        {
            var blob = (byte[])reader.GetValue(valueOrdinal);
            return PayloadCodec.IsEncodedBlob(blob) ? null : blob;
        }

        return null;
    }

    private async ValueTask<StoragePhaseResult<long>> RunMigrationBatchesAsync(
        string databaseKey,
        TimeSpan batchPause,
        Func<long, ValueTask<StoragePhaseResult<MigrationBatchStep>>> runBatch,
        CancellationToken cancellationToken)
    {
        _ = databaseKey;
        long after = long.MinValue;
        long totalUpdated = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await runBatch(after).ConfigureAwait(false);
            if (outcome is StorageMigrationCold cold) { return cold; }
            if (outcome is StorageFailure failure) { return failure; }

            var step = outcome is MigrationBatchStep s ? s : default;
            totalUpdated += step.Updated;
            if (step.Returned < StorageMigrationBatchSize) { return totalUpdated; }

            after = step.MaxCursor;
            await PauseAfterMigrationBatchAsync(batchPause, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<StoragePhaseResult<T>> WithMigrationWriterAsync<T>(
        string databaseKey,
        Func<SqliteConnection, DbLeaseSlot, ValueTask<StoragePhaseResult<T>>> action,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var slot = GetHotMigrationSlot(databaseKey);
        if (slot is null) { return new StorageMigrationCold(databaseKey); }

        var opened = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is DatabaseAbsent) { return new StorageMigrationCold(databaseKey); }
        if (opened is SqliteBusy busy) { return StorageFailure.Busy(busy.Detail); }
        if (opened is SqliteStorageFailure openFailure) { return new StorageFailure(openFailure.Detail); }
        if (opened is not SqliteConnection conn) { return new StorageFailure("Unexpected database open result."); }

        await using (conn.ConfigureAwait(false))
        {
            return await action(conn, slot).ConfigureAwait(false);
        }
    }

    private ValueTask<StoragePhaseResult<T>> WithMigrationTxAsync<T>(
        string databaseKey,
        Func<SqliteConnection, SqliteTransaction, DbLeaseSlot, ValueTask<StoragePhaseResult<T>>> action,
        CancellationToken cancellationToken) =>
        WithMigrationWriterAsync(
            databaseKey,
            async (conn, slot) =>
            {
                if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
                {
                    return (StoragePhaseResult<T>)refused;
                }

                await using var tx = transaction;
                var outcome = await action(conn, tx, slot).ConfigureAwait(false);
                if (outcome is StorageMigrationCold || outcome is StorageFailure)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return outcome;
                }

                if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
                {
                    return commitFailure;
                }

                return outcome;
            },
            cancellationToken);

    private DbLeaseSlot? GetHotMigrationSlot(string databaseKey) =>
        _pendingRemoteDeletes.ContainsKey(databaseKey)
            ? null
            : _hot.Peek(databaseKey) is { State: HotState.Hot } slot && File.Exists(slot.Path)
                ? slot
                : null;

    private static StorageMigrationOutcome ToMigrationOutcome<T>(StoragePhaseResult<T> result) => result switch
    {
        StorageMigrationCold cold => cold,
        StorageFailure failure => failure,
        _ => new StorageFailure("Storage migration phase did not produce a result."),
    };

    private static StoragePhaseResult<TDest> PropagatePhase<TSrc, TDest>(StoragePhaseResult<TSrc> result) => result switch
    {
        StorageMigrationCold cold => cold,
        StorageFailure failure => failure,
        _ => new StorageFailure("Storage migration phase did not produce a result."),
    };

    private static StorageFailure MapQueryFailure<T>(SqliteQueryOutcome<T> outcome) => outcome switch
    {
        SqliteBusy busy => StorageFailure.Busy(busy.Detail),
        SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        _ => new StorageFailure("Unexpected query outcome during storage migration."),
    };

    private static List<CompressibleColumn> GetCompressibleColumns(CompiledCollection compiled)
    {
        var schema = compiled.Schema;
        var cols = new List<CompressibleColumn>();
        if (schema.Mode == CollectionMode.Schemaless)
        {
            if (!compiled.HasLegacyExpressionIndexOnColumn("_data"))
            {
                cols.Add(new CompressibleColumn("_data", "\"_data\"", false));
            }

            return cols;
        }

        if (schema.Mode == CollectionMode.Hybrid && !compiled.HasLegacyExpressionIndexOnColumn("_extra"))
        {
            cols.Add(new CompressibleColumn("_extra", "\"_extra\"", false));
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Type != FieldType.Json) { continue; }
            var colName = Identifiers.FieldColumn(field.Name);
            if (!compiled.IsCompressionBlockedForColumn(colName))
            {
                cols.Add(new CompressibleColumn(colName, Identifiers.Quote(colName), true));
            }
        }

        return cols;
    }

    private static string BuildMigrationSelectSql(string quotedTable, List<CompressibleColumn> columns)
    {
        var sb = new StringBuilder(256).Append("SELECT rowid");
        for (var i = 0; i < columns.Count; i++)
        {
            sb.Append(", typeof(").Append(columns[i].QuotedName).Append("), ").Append(columns[i].QuotedName);
        }

        sb.Append(" FROM ").Append(quotedTable).Append(" WHERE rowid > @after AND (");
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0) { sb.Append(" OR "); }
            sb.Append("typeof(").Append(columns[i].QuotedName).Append(") = 'text'");
        }

        return sb.Append(") ORDER BY rowid ASC LIMIT @limit;").ToString();
    }

    private static bool TryEncodeMigrationColumnValue(ReadOnlySpan<byte> utf8, bool isJsonField, ulong dictId, out byte[] blob)
    {
        if (isJsonField && PayloadCodec.TryEncodeVectorJson(utf8, out blob)) { return blob.Length < utf8.Length; }
        if (dictId != 0) { return PayloadCodec.TryEncodeJson(utf8, dictId, out blob) && blob.Length < utf8.Length; }
        return PayloadCodec.TryCompressStandalone(utf8, out blob) && blob.Length < utf8.Length;
    }

    private static async ValueTask<List<byte[]>> SampleCollectionJsonTextsAsync(
        SqliteConnection conn,
        string quotedTable,
        List<CompressibleColumn> columns,
        CancellationToken cancellationToken)
    {
        var samples = new List<byte[]>(StorageMigrationDictSampleLimit);
        for (var c = 0; c < columns.Count && samples.Count < StorageMigrationDictSampleLimit; c++)
        {
            var col = columns[c];
            var remaining = StorageMigrationDictSampleLimit - samples.Count;
            var sql = $"SELECT {col.QuotedName} FROM {quotedTable} WHERE typeof({col.QuotedName}) = 'text' AND length(CAST({col.QuotedName} AS BLOB)) >= {PayloadCodec.MinDictCompressBytes} LIMIT @limit;";
            var queried = await SqliteAdapter.QueryAsync(conn, null, sql, [("@limit", remaining)], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
            if (queried is not IReadOnlyList<string> rows) { continue; }

            for (var i = 0; i < rows.Count && samples.Count < StorageMigrationDictSampleLimit; i++)
            {
                var json = rows[i];
                if ((col.Name == "_extra" && json == "{}") || (col.IsJsonField && StartsNumericArray(json)) || json.Length > StorageMigrationMaxDictSampleBytes)
                {
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(json);
                if (bytes.Length is >= PayloadCodec.MinDictCompressBytes and <= StorageMigrationMaxDictSampleBytes) { samples.Add(bytes); }
            }

            if (samples.Count >= StorageMigrationDictMinSamples) { break; }
        }

        return samples;
    }

    private static async ValueTask<ulong> TryReadExistingDictIdAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string dictKey,
        CancellationToken cancellationToken)
    {
        if (await SqliteAdapter.ScalarAsync(conn, tx, PayloadCodec.CheckDictsTableSql, [], cancellationToken).ConfigureAwait(false) is not SqliteScalarValue { Value: long })
        {
            return 0UL;
        }

        var row = await SqliteAdapter.ScalarAsync(conn, tx, StorageMigrationDictFindSql, [("@collection", dictKey)], cancellationToken).ConfigureAwait(false);
        if (row is not SqliteScalarValue { Value: long rawId }) { return 0UL; }

        var dictId = unchecked((ulong)rawId);
        if (dictId != 0 && !PayloadCodec.TryGetDictionary(dictId, out _))
        {
            _ = await PayloadCodec.LoadDictionariesAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        }

        return dictId;
    }

    private static async ValueTask<SqliteConnection?> OpenStorageMigrationReadOnlyAsync(string path, CancellationToken cancellationToken)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var conn = new SqliteConnection(csb.ToString());
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return conn;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async ValueTask PauseAfterMigrationBatchAsync(TimeSpan batchPause, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (batchPause > TimeSpan.Zero)
        {
            await Task.Delay(batchPause, timeProvider, cancellationToken).ConfigureAwait(false);
            return;
        }

        await Task.Yield();
    }
}
