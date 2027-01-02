using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct StorageMigrationReport(
    string DatabaseKey,
    bool AlreadyCurrent,
    long RowsCompressed,
    long OpLogRowsCompressed,
    long QueueRowsCompressed,
    int FtsTablesConverted,
    bool Vacuumed,
    long BytesBefore,
    long BytesAfter);

public readonly record struct StorageMigrationCold(string DatabaseKey);

public readonly union StorageMigrationOutcome(StorageMigrationReport, StorageMigrationCold, StorageFailure);

public sealed partial class DocumentEngine
{
    public const string StorageFormatVersionMetaKey = "storage_format_version";
    public const int CurrentStorageFormatVersion = 3;

    private const int StorageMigrationBatchSize = 200;
    private const int StorageMigrationDictSampleLimit = 256;
    private const int StorageMigrationDictMinSamples = 48;
    private const int StorageMigrationMaxDictSampleBytes = 64 * 1024;
    private const int StorageMigrationOpLogMinBytes = 128;
    private const int StorageMigrationMaxOpLogPayloadBytes = 16 * 1024 * 1024;
    private const int StorageMigrationBusyTimeoutMs = 2_000;
    private const int StorageMigrationCheckpointBusyTimeoutMs = 1_000;
    private const string StorageMigrationCollectionDefSql =
        "SELECT definition FROM _ts_collections WHERE name = @name LIMIT 1;";
    private const string StorageMigrationMetaTableSql =
        "CREATE TABLE IF NOT EXISTS _ts_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;";
    private const string StorageMigrationMetaCheckSql =
        "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = '_ts_meta' LIMIT 1;";
    private const string StorageMigrationMetaReadSql =
        "SELECT value FROM _ts_meta WHERE key = @key LIMIT 1;";
    private const string StorageMigrationMetaWriteSql =
        "INSERT INTO _ts_meta (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
    private const string StorageMigrationDictFindSql =
        "SELECT dict_id FROM _ts_dicts WHERE collection = @collection LIMIT 1;";
    private const string StorageMigrationOpLogCheckSql =
        "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = '_ts_oplog' LIMIT 1;";
    private const string StorageMigrationDropLegacyOpLogIdxSql =
        "DROP INDEX IF EXISTS idx_ts_oplog_collection_seq;";
    private const string StorageMigrationOpLogBatchSql =
        "SELECT seq, payload FROM _ts_oplog WHERE seq > @after AND kind IN ('doc_insert','doc_update','doc_upsert') AND typeof(payload) = 'text' AND length(CAST(payload AS BLOB)) >= 128 ORDER BY seq ASC LIMIT @limit;";
    private const string StorageMigrationOpLogUpdateSql =
        "UPDATE _ts_oplog SET payload = @payload WHERE seq = @seq;";

    private readonly record struct CompressibleColumn(string Name, string QuotedName, bool IsJsonField);

    private readonly record struct OpLogMigrationRow(long Seq, string Payload);

    private readonly record struct MigrationBatchStep(int Returned, long MaxCursor, long Updated);

    private readonly record struct CollectionMigrationRow(long Rowid, List<(string QuotedColumn, byte[] Blob)>? Changed);

    private enum MigrationProbeResult
    {
        Current,
        Needed,
        Busy,
        Unavailable,
    }

    private readonly record struct DormantAdmission(bool Admitted, StorageMigrationOutcome? Failure, long AdmittedWriteTick);

    private readonly union StoragePhaseResult<T>(T, StorageMigrationCold, StorageFailure);

    public async ValueTask<bool> NeedsStorageMigrationAsync(string databaseKey, CancellationToken cancellationToken = default) =>
        await ProbeStorageMigrationAsync(databaseKey, cancellationToken).ConfigureAwait(false) == MigrationProbeResult.Needed;

    private async ValueTask<MigrationProbeResult> ProbeStorageMigrationAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!CompactStorageEnabled
            || !Identifiers.IsValidDatabaseKey(databaseKey)
            || _pendingRemoteDeletes.ContainsKey(databaseKey))
        {
            return MigrationProbeResult.Current;
        }

        var slot = _hot.TryEnterMaintenanceReader(databaseKey);
        try
        {
            string path;
            if (slot is not null)
            {
                if (slot.State != HotState.Hot || !File.Exists(slot.Path)) { return MigrationProbeResult.Unavailable; }
                path = slot.Path;
            }
            else
            {
                path = DatabasePath(databaseKey);
                if (!File.Exists(path)) { return MigrationProbeResult.Unavailable; }
            }

            var (conn, busy) = await OpenStorageMigrationProbeConnectionAsync(path, cancellationToken).ConfigureAwait(false);
            if (busy) { return MigrationProbeResult.Busy; }
            if (conn is null) { return MigrationProbeResult.Unavailable; }

            await using (conn.ConfigureAwait(false))
            {
                var autoVacuumOutcome = await SqliteAdapter.ScalarAsync(conn, null, "PRAGMA auto_vacuum;", [], cancellationToken).ConfigureAwait(false);
                if (autoVacuumOutcome is SqliteBusy) { return MigrationProbeResult.Busy; }
                if (autoVacuumOutcome is SqliteStorageFailure) { return MigrationProbeResult.Unavailable; }
                if (autoVacuumOutcome is SqliteScalarValue { Value: long mode } && mode != 2)
                {
                    return MigrationProbeResult.Needed;
                }

                var metaCheck = await SqliteAdapter.ScalarAsync(conn, null, StorageMigrationMetaCheckSql, [], cancellationToken).ConfigureAwait(false);
                if (metaCheck is SqliteBusy) { return MigrationProbeResult.Busy; }
                if (metaCheck is SqliteStorageFailure) { return MigrationProbeResult.Unavailable; }
                if (metaCheck is not SqliteScalarValue { Value: long })
                {
                    return MigrationProbeResult.Needed;
                }

                var version = await SqliteAdapter.ScalarAsync(
                    conn,
                    null,
                    StorageMigrationMetaReadSql,
                    [("@key", StorageFormatVersionMetaKey)],
                    cancellationToken).ConfigureAwait(false);
                if (version is SqliteBusy) { return MigrationProbeResult.Busy; }
                if (version is SqliteStorageFailure) { return MigrationProbeResult.Unavailable; }
                return version is not SqliteScalarValue { Value: string rawVersion }
                    || !int.TryParse(rawVersion, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    || parsed < CurrentStorageFormatVersion
                    ? MigrationProbeResult.Needed
                    : MigrationProbeResult.Current;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return MigrationProbeResult.Busy;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return MigrationProbeResult.Unavailable;
        }
        finally
        {
            slot?.ExitReader();
        }
    }

    public async ValueTask<StorageMigrationOutcome> MigrateDatabaseStorageAsync(
        string databaseKey,
        TimeSpan batchPause,
        CancellationToken cancellationToken = default)
    {
        if (!CompactStorageEnabled)
        {
            return new StorageMigrationReport(databaseKey, true, 0, 0, 0, 0, false, 0, 0);
        }

        if (!Identifiers.IsValidDatabaseKey(databaseKey) || _pendingRemoteDeletes.ContainsKey(databaseKey))
        {
            return new StorageMigrationCold(databaseKey);
        }

        var wasDormant = false;
        long admittedWriteTick = 0;
        var peeked = _hot.Peek(databaseKey);
        if (peeked is not { State: HotState.Hot } || !File.Exists(peeked.Path))
        {
            var diskPath = DatabasePath(databaseKey);
            if (peeked is not null || !File.Exists(diskPath))
            {
                return new StorageMigrationCold(databaseKey);
            }

            var dormantProbe = await ProbeStorageMigrationAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (dormantProbe == MigrationProbeResult.Busy)
            {
                return StorageFailure.Busy($"Database '{databaseKey}' is busy while probing storage format.");
            }

            if (dormantProbe != MigrationProbeResult.Needed)
            {
                var currentDiskBytes = FileLength(diskPath) + FileLength($"{diskPath}-wal");
                return new StorageMigrationReport(databaseKey, true, 0, 0, 0, 0, false, currentDiskBytes, currentDiskBytes);
            }

            var admission = await AdmitDormantForMigrationAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (admission.Failure is { } failed)
            {
                return failed;
            }

            peeked = _hot.Peek(databaseKey);
            if (peeked is not { State: HotState.Hot } || !File.Exists(peeked.Path))
            {
                return new StorageMigrationCold(databaseKey);
            }

            wasDormant = admission.Admitted;
            admittedWriteTick = admission.AdmittedWriteTick;
        }
        else
        {
            var hotProbe = await ProbeStorageMigrationAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (hotProbe == MigrationProbeResult.Busy)
            {
                return StorageFailure.Busy($"Database '{databaseKey}' is busy while probing storage format.");
            }

            if (hotProbe != MigrationProbeResult.Needed)
            {
                var currentBytes = FileLength(peeked.Path) + FileLength($"{peeked.Path}-wal");
                return new StorageMigrationReport(databaseKey, true, 0, 0, 0, 0, false, currentBytes, currentBytes);
            }
        }

        var bytesBefore = FileLength(peeked.Path) + FileLength($"{peeked.Path}-wal");
        StorageMigrationOutcome outcome;
        try
        {
            outcome = await MigrateHotDatabaseCoreAsync(databaseKey, bytesBefore, batchPause, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (wasDormant && _hot.Peek(databaseKey) is { State: HotState.Hot } postSlot)
            {
                await RestDormantAfterMigrationAsync(databaseKey, admittedWriteTick, postSlot.LastAccessTimestamp, cancellationToken).ConfigureAwait(false);
            }
        }

        return outcome;
    }

    private async ValueTask<DormantAdmission> AdmitDormantForMigrationAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (_pendingRemoteDeletes.ContainsKey(databaseKey))
        {
            return new DormantAdmission(false, new StorageMigrationCold(databaseKey), 0);
        }

        if (_hot.Peek(databaseKey) is { State: HotState.Hot } alreadyHot && File.Exists(alreadyHot.Path))
        {
            return new DormantAdmission(false, null, alreadyHot.LastWriteTick);
        }

        if (!File.Exists(DatabasePath(databaseKey)))
        {
            return new DormantAdmission(false, new StorageMigrationCold(databaseKey), 0);
        }

        var opened = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is SqliteConnection conn)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            var writeTick = _hot.Peek(databaseKey)?.LastWriteTick ?? 0;
            return new DormantAdmission(true, null, writeTick);
        }

        return opened switch
        {
            DatabaseAbsent => new DormantAdmission(false, new StorageMigrationCold(databaseKey), 0),
            SqliteBusy busy => new DormantAdmission(false, StorageFailure.Busy(busy.Detail), 0),
            SqliteStorageFailure failure => new DormantAdmission(false, new StorageFailure(failure.Detail), 0),
            _ => new DormantAdmission(false, new StorageFailure("Unexpected database open result during dormant admission."), 0),
        };
    }

    private async ValueTask RestDormantAfterMigrationAsync(
        string databaseKey,
        long admittedWriteTick,
        long lastAccessAfterMigration,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || IsPlatformDatabaseKey(databaseKey))
        {
            return;
        }

        if (!_gates.TryAcquire(databaseKey, out var gate))
        {
            return;
        }

        await using var held = gate.ConfigureAwait(false);
        if (_hot.Peek(databaseKey) is { State: HotState.Hot } slot)
        {
            _ = slot.TryRest(() =>
                !slot.IsSettling
                && !slot.IsGroupLeaderActive
                && slot.GroupWrites.IsEmpty
                && slot.ActiveReaders == 0
                && slot.LastWriteTick == admittedWriteTick
                && slot.LastAccessTimestamp == lastAccessAfterMigration);
        }
    }

    private async ValueTask<StorageMigrationOutcome> MigrateHotDatabaseCoreAsync(
        string databaseKey,
        long bytesBefore,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        var catalogOutcome = await WithMigrationWriterAsync(
            databaseKey,
            async (conn, _) =>
            {
                await PayloadCodec.LoadDictionariesAsync(conn, null, cancellationToken).ConfigureAwait(false);
                var catalog = await LoadCatalogAsync(databaseKey, conn, null, cancellationToken).ConfigureAwait(false);
                return catalog switch
                {
                    CompiledSchemaCatalog loaded => (StoragePhaseResult<CompiledSchemaCatalog>)loaded,
                    StorageFailure failure => failure,
                };
            },
            cancellationToken).ConfigureAwait(false);

        CompiledSchemaCatalog catalog;
        if (catalogOutcome is CompiledSchemaCatalog loadedCatalog) { catalog = loadedCatalog; }
        else { return ToMigrationOutcome(catalogOutcome); }

        var schemaPhase = await MigrateCollectionSchemaAndIndexesAsync(databaseKey, catalog, batchPause, cancellationToken).ConfigureAwait(false);
        int schemaUpgraded;
        if (schemaPhase is int upgraded) { schemaUpgraded = upgraded; }
        else { return ToMigrationOutcome(schemaPhase); }

        if (schemaUpgraded > 0)
        {
            var reloadedOutcome = await WithMigrationWriterAsync(
                databaseKey,
                async (conn, _) =>
                {
                    await PayloadCodec.LoadDictionariesAsync(conn, null, cancellationToken).ConfigureAwait(false);
                    var reloaded = await LoadCatalogAsync(databaseKey, conn, null, cancellationToken).ConfigureAwait(false);
                    return reloaded switch
                    {
                        CompiledSchemaCatalog loaded => (StoragePhaseResult<CompiledSchemaCatalog>)loaded,
                        StorageFailure failure => failure,
                    };
                },
                cancellationToken).ConfigureAwait(false);
            if (reloadedOutcome is CompiledSchemaCatalog reloadedCatalog) { catalog = reloadedCatalog; }
            else { return ToMigrationOutcome(reloadedOutcome); }
        }

        long rowsCompressed = 0;
        var ftsConverted = 0;
        foreach (var compiled in catalog.Collections.Values)
        {
            var phase = await MigrateCollectionRowsAsync(databaseKey, compiled, batchPause, cancellationToken).ConfigureAwait(false);
            if (phase is long count) { rowsCompressed += count; }
            else { return ToMigrationOutcome(phase); }
        }

        foreach (var collectionName in catalog.Collections.Keys)
        {
            var phase = await MigrateCollectionFtsAsync(databaseKey, collectionName, batchPause, cancellationToken).ConfigureAwait(false);
            if (phase is int converted) { ftsConverted += converted; }
            else { return ToMigrationOutcome(phase); }
        }

        var opLogPhase = await MigrateOpLogAsync(databaseKey, batchPause, cancellationToken).ConfigureAwait(false);
        long opLogCompressed;
        if (opLogPhase is long opCount) { opLogCompressed = opCount; }
        else { return ToMigrationOutcome(opLogPhase); }

        var queuePhase = await MigrateQueuesStorageAsync(databaseKey, batchPause, cancellationToken).ConfigureAwait(false);
        long queueCompressed;
        if (queuePhase is long qCount) { queueCompressed = qCount; }
        else { return ToMigrationOutcome(queuePhase); }

        var totalChanged = schemaUpgraded + rowsCompressed + opLogCompressed + queueCompressed + ftsConverted;
        return await FinalizeStorageMigrationAsync(
            databaseKey,
            bytesBefore,
            rowsCompressed,
            opLogCompressed,
            queueCompressed,
            ftsConverted,
            totalChanged,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StoragePhaseResult<long>> MigrateCollectionRowsAsync(
        string databaseKey,
        CompiledCollection compiled,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        var columns = GetCompressibleColumns(compiled);
        if (columns.Count == 0) { return 0L; }

        var dictOutcome = await EnsureMigrationCollectionDictAsync(databaseKey, compiled, columns, cancellationToken).ConfigureAwait(false);
        ulong dictId;
        if (dictOutcome is ulong id) { dictId = id; }
        else { return PropagatePhase<ulong, long>(dictOutcome); }

        var selectSql = BuildMigrationSelectSql(compiled.QuotedTable, columns);
        return await RunMigrationBatchesAsync(
            databaseKey,
            batchPause,
            after => MigrateCollectionRowBatchAsync(databaseKey, compiled, columns, selectSql, dictId, after, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<StoragePhaseResult<MigrationBatchStep>> MigrateCollectionRowBatchAsync(
        string databaseKey,
        CompiledCollection compiled,
        List<CompressibleColumn> columns,
        string selectSql,
        ulong dictId,
        long afterRowid,
        CancellationToken cancellationToken) =>
        WithMigrationTxAsync(
            databaseKey,
            async (conn, tx, _) =>
            {
                var queried = await SqliteAdapter.QueryAsync(
                    conn,
                    tx,
                    selectSql,
                    [("@after", afterRowid), ("@limit", StorageMigrationBatchSize)],
                    reader =>
                    {
                        var rowid = reader.GetInt64(0);
                        List<(string QuotedColumn, byte[] Blob)>? changed = null;
                        for (var i = 0; i < columns.Count; i++)
                        {
                            var typeOrd = 1 + i * 2;
                            var valOrd = typeOrd + 1;
                            if (reader.IsDBNull(typeOrd) || reader.IsDBNull(valOrd)
                                || !string.Equals(reader.GetString(typeOrd), "text", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            var text = reader.GetString(valOrd);
                            if (text.Length < 16) { continue; }
                            var utf8 = Encoding.UTF8.GetBytes(text);
                            if (TryEncodeMigrationColumnValue(utf8, columns[i].IsJsonField, dictId, out var blob))
                            {
                                (changed ??= []).Add((columns[i].QuotedName, blob));
                            }
                        }

                        return new CollectionMigrationRow(rowid, changed);
                    },
                    cancellationToken).ConfigureAwait(false);

                if (queried is SqliteStorageFailure queryFailure && IsNoSuchTableFailure(queryFailure.Detail))
                {
                    return new MigrationBatchStep(0, afterRowid, 0);
                }

                if (queried is not IReadOnlyList<CollectionMigrationRow> rows)
                {
                    return (StoragePhaseResult<MigrationBatchStep>)MapQueryFailure(queried);
                }

                var maxRowid = afterRowid;
                long updated = 0;
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (row.Rowid > maxRowid) { maxRowid = row.Rowid; }
                    if (row.Changed is not { Count: > 0 } changed) { continue; }

                    var sb = new StringBuilder(128).Append("UPDATE ").Append(compiled.QuotedTable).Append(" SET ");
                    var parameters = new (string Name, object? Value)[changed.Count + 1];
                    for (var c = 0; c < changed.Count; c++)
                    {
                        if (c > 0) { sb.Append(", "); }
                        var paramName = $"@c{c.ToString(CultureInfo.InvariantCulture)}";
                        sb.Append(changed[c].QuotedColumn).Append(" = ").Append(paramName);
                        parameters[c] = (paramName, changed[c].Blob);
                    }

                    sb.Append(" WHERE rowid = @rowid;");
                    parameters[changed.Count] = ("@rowid", row.Rowid);
                    var writeOutcome = await SqliteAdapter.ExecuteAsync(conn, tx, sb.ToString(), parameters, cancellationToken).ConfigureAwait(false);
                    if (writeOutcome is SqliteStorageFailure writeErr && IsNoSuchTableFailure(writeErr.Detail))
                    {
                        return new MigrationBatchStep(0, afterRowid, updated);
                    }

                    if (MapReplicationWriteFailure(writeOutcome) is { } writeFailure)
                    {
                        return writeFailure;
                    }

                    updated++;
                }

                return new MigrationBatchStep(rows.Count, maxRowid, updated);
            },
            cancellationToken);

    private async ValueTask<StoragePhaseResult<ulong>> EnsureMigrationCollectionDictAsync(
        string databaseKey,
        CompiledCollection compiled,
        List<CompressibleColumn> columns,
        CancellationToken cancellationToken)
    {
        var collection = compiled.Schema.Name;
        var slot = _hot.TryEnterMaintenanceReader(databaseKey);
        if (slot is null) { return new StorageMigrationCold(databaseKey); }

        List<byte[]> samples;
        try
        {
            if (slot.State != HotState.Hot || !File.Exists(slot.Path)) { return new StorageMigrationCold(databaseKey); }
            await using var readConn = await OpenStorageMigrationReadOnlyAsync(slot.Path, cancellationToken).ConfigureAwait(false);
            if (readConn is null) { return 0UL; }

            var existing = await TryReadExistingDictIdAsync(readConn, null, collection, cancellationToken).ConfigureAwait(false);
            if (existing != 0) { return existing; }

            samples = await SampleCollectionJsonTextsAsync(readConn, compiled.QuotedTable, columns, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.ExitReader();
        }

        if (samples.Count < StorageMigrationDictMinSamples || !PayloadCodec.TryTrainDictionary(samples, out var dictId, out var dictBytes))
        {
            return 0UL;
        }

        return await PersistMigrationDictAsync(databaseKey, collection, dictId, dictBytes, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<StoragePhaseResult<ulong>> PersistMigrationDictAsync(
        string databaseKey,
        string dictKey,
        ulong dictId,
        byte[] dictBytes,
        CancellationToken cancellationToken) =>
        WithMigrationWriterAsync(
            databaseKey,
            async (conn, slot) =>
            {
                if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
                {
                    return (StoragePhaseResult<ulong>)refused;
                }

                await using var tx = transaction;
                var existing = await TryReadExistingDictIdAsync(conn, tx, dictKey, cancellationToken).ConfigureAwait(false);
                if (existing != 0)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return existing;
                }

                var failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, PayloadCodec.CreateDictsTableSql, [], cancellationToken).ConfigureAwait(false))
                    ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                        conn,
                        tx,
                        PayloadCodec.UpsertDictSql,
                        [("@dictId", unchecked((long)dictId)), ("@collection", dictKey), ("@bytes", dictBytes)],
                        cancellationToken).ConfigureAwait(false));
                if (failure is { } writeFailure)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return writeFailure;
                }

                if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
                {
                    if (conn.Handle is { IsInvalid: false, IsClosed: false } handle)
                    {
                        ResolveDictState(handle, databaseKey).ClearAttempt(dictKey);
                    }

                    return commitFailure;
                }

                PayloadCodec.RegisterDictionary(dictId, dictBytes);
                if (conn.Handle is { IsInvalid: false, IsClosed: false } committedHandle)
                {
                    ResolveDictState(committedHandle, databaseKey).PublishDict(dictKey, dictId);
                }

                if (dictKey.StartsWith(QueueMigrationDictPrefix, StringComparison.Ordinal))
                {
                    QueueStore.InvalidateDatabaseDicts(slot.Path);
                }

                return dictId;
            },
            cancellationToken);

    private async ValueTask<StoragePhaseResult<int>> MigrateCollectionFtsAsync(
        string databaseKey,
        string collectionName,
        TimeSpan batchPause,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var converted = 0;

        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            var slot = GetHotMigrationSlot(databaseKey);
            if (slot is null) { return new StorageMigrationCold(databaseKey); }

            slot.ReleaseLive();

            var opened = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (opened is DatabaseAbsent) { return new StorageMigrationCold(databaseKey); }
            if (opened is SqliteBusy busy) { return StorageFailure.Busy(busy.Detail); }
            if (opened is SqliteStorageFailure openFailure) { return new StorageFailure(openFailure.Detail); }
            if (opened is not SqliteConnection conn) { return new StorageFailure("Unexpected database open result during FTS migration."); }

            await using (conn.ConfigureAwait(false))
            {
                if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
                {
                    return refused;
                }

                await using var tx = transaction;
                var defOutcome = await SqliteAdapter.ScalarAsync(
                    conn,
                    tx,
                    StorageMigrationCollectionDefSql,
                    [("@name", collectionName)],
                    cancellationToken).ConfigureAwait(false);
                if (defOutcome is SqliteBusy defBusy)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return StorageFailure.Busy(defBusy.Detail);
                }

                if (defOutcome is SqliteStorageFailure defFail)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new StorageFailure(defFail.Detail);
                }

                if (defOutcome is not SqliteScalarValue { Value: string rawDef }
                    || SharedDefinitions.Parse(rawDef) is not CollectionDefinition liveSchema)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return 0;
                }

                var modeOutcome = await FtsIndex.DetectModeAsync(conn, tx, collectionName, cancellationToken).ConfigureAwait(false);
                if (modeOutcome is SqliteBusy mBusy)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return StorageFailure.Busy(mBusy.Detail);
                }

                if (modeOutcome is SqliteStorageFailure mFail)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new StorageFailure(mFail.Detail);
                }

                if (modeOutcome is not FtsTableMode mode)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return 0;
                }

                if (mode == FtsTableMode.Legacy
                    && liveSchema.Mode == CollectionMode.Hybrid
                    && liveSchema.SearchUndeclared is null
                    && liveSchema.Fields.Any(static f => f.Searchable))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return 0;
                }

                if (!FtsIndex.HasSearchableFields(liveSchema) && mode != FtsTableMode.None)
                {
                    if (MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropFtsSql(collectionName), [], cancellationToken).ConfigureAwait(false)) is { } dropFailure)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return dropFailure;
                    }

                    converted = 1;
                }
                else if (mode == FtsTableMode.Legacy)
                {
                    var tableExistsOutcome = await SqliteAdapter.ScalarAsync(
                        conn,
                        tx,
                        "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = @name LIMIT 1;",
                        [("@name", Identifiers.CollectionTable(collectionName))],
                        cancellationToken).ConfigureAwait(false);
                    if (tableExistsOutcome is SqliteBusy existsBusy)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return StorageFailure.Busy(existsBusy.Detail);
                    }

                    if (tableExistsOutcome is SqliteStorageFailure existsFail)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return new StorageFailure(existsFail.Detail);
                    }

                    if (tableExistsOutcome is not SqliteScalarValue { Value: long })
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return 0;
                    }

                    await PayloadCodec.LoadDictionariesAsync(conn, tx, cancellationToken).ConfigureAwait(false);
                    var recreate = $"{SchemaCompiler.BuildDropFtsSql(collectionName)} {SchemaCompiler.BuildCreateFtsSql(collectionName, compact: true)}";
                    var failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, recreate, [], cancellationToken).ConfigureAwait(false))
                        ?? MapReplicationWriteFailure(await FtsIndex.ReindexAsync(conn, tx, liveSchema, cancellationToken, freshTable: true).ConfigureAwait(false));
                    if (failure is { } ftsFailure)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return ftsFailure;
                    }

                    converted = 1;
                }

                if (converted == 0)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return 0;
                }

                if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
                {
                    return commitFailure;
                }

                InvalidateCatalog(databaseKey);
            }
        }

        await PauseAfterMigrationBatchAsync(batchPause, cancellationToken).ConfigureAwait(false);
        return converted;
    }

    private static bool IsNoSuchTableFailure(string detail) =>
        detail.Contains("no such table", StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<(SqliteConnection? Connection, bool Busy)> OpenStorageMigrationProbeConnectionAsync(string path, CancellationToken cancellationToken)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var conn = new SqliteConnection(csb.ToString());
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return (conn, false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            return (null, true);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            return (null, false);
        }
    }
}
