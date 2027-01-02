using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine(string dataDirectory, TimeProvider timeProvider, string nodeId, int maxHotDatabases) : IAsyncDisposable
{
    public const int MaxTransactionOperations = 10_000;
    public const int InternalBatchOperations = 250;
    public const string SqliteCacheKbVariable = "TS_SQLITE_CACHE_KB";
    public const string MaxDocumentBytesVariable = "TS_MAX_DOCUMENT_BYTES";
    public const int DefaultMaxDocumentBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ShutdownCheckpointBudget = TimeSpan.FromSeconds(15);
    private readonly bool _cacheConfigured = ConfigureSqliteCacheFromEnvironment();
    private readonly int _maxDocumentBytes = ReadMaxDocumentBytes();
    private readonly string _dataDirectory = dataDirectory;
    private readonly string _dbsDirectory = Path.Combine(dataDirectory, "dbs");
    private readonly KeyedGatePool _gates = new();
    private readonly HotDatabaseCache _hot = new(maxHotDatabases, timeProvider);

    public bool CompactStorageEnabled { get; init; } = StorageFormatOptions.ResolveCompactStorage(hasPeers: false);

    public DocumentEngine(string dataDirectory, TimeProvider timeProvider, string nodeId, int maxHotDatabases, int sqliteCacheKb)
        : this(dataDirectory, timeProvider, nodeId, maxHotDatabases) => SqliteAdapter.ConfigureCacheSizeKb(sqliteCacheKb);

    public DocumentEngine(string dataDirectory, TimeProvider timeProvider, string nodeId)
        : this(dataDirectory, timeProvider, nodeId, ReadMaxHotDatabases()) { }

    public DocumentEngine(string dataDirectory, TimeProvider timeProvider)
        : this(dataDirectory, timeProvider, "local") { }

    private ValueTask<WriteDocumentOutcome> InsertDocumentCoreAsync(
        string databaseKey,
        string collectionName,
        JsonElement payload,
        string? explicitId = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }

        return TryInsertDocumentFastOrGroup(databaseKey, collectionName, payload, explicitId, cancellationToken, out var fastTask)
            ? fastTask
            : InsertDocumentSlowAsync(databaseKey, collectionName, payload, explicitId, cancellationToken);
    }

    private async ValueTask<WriteDocumentOutcome> InsertDocumentSlowAsync(
        string databaseKey,
        string collectionName,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested && TryInsertGatedRaw(databaseKey, collectionName, payload, explicitId, lease, cancellationToken, out var rawOutcome)) { return rawOutcome; }
        if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
        {
            using (hot)
            {
                if (hot.Slot.Catalog is { } fastCatalog)
                {
                    return fastCatalog.TryGetCollection(collectionName, out var fastCompiled)
                        ? await InsertAndCommitAsync(hot.Connection, databaseKey, fastCompiled, payload, explicitId, cancellationToken).ConfigureAwait(false)
                        : new CollectionNotFound(collectionName);
                }

                var catalogOutcome = await LoadCatalogAsync(databaseKey, hot.Connection, transaction: null, cancellationToken).ConfigureAwait(false);
                return catalogOutcome switch
                {
                    StorageFailure f => f,
                    CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                        await InsertAndCommitAsync(hot.Connection, databaseKey, compiled, payload, explicitId, cancellationToken).ConfigureAwait(false),
                    CompiledSchemaCatalog => new CollectionNotFound(collectionName),
                };
            }
        }

        var openOutcome = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunInsertAsync(connScope, databaseKey, collectionName, payload, explicitId, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private ValueTask<WriteDocumentOutcome> UpdateDocumentCoreAsync(
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial = true,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage)); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }

        return partial && TryUpdateDocumentFastOrGroup(databaseKey, collectionName, id, payload, cancellationToken, out var fastTask)
            ? fastTask
            : UpdateDocumentSlowAsync(databaseKey, collectionName, id, payload, partial, cancellationToken);
    }

    private async ValueTask<WriteDocumentOutcome> UpdateDocumentSlowAsync(
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (partial && !cancellationToken.IsCancellationRequested && TryUpdateGatedRaw(databaseKey, collectionName, id, payload, lease, cancellationToken, out var rawOutcome)) { return rawOutcome; }
        if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
        {
            using (hot)
            {
                if (hot.Slot.Catalog is { } fastCatalog)
                {
                    return fastCatalog.TryGetCollection(collectionName, out var fastCompiled)
                        ? await UpdateAndCommitAsync(hot.Connection, databaseKey, fastCatalog, fastCompiled, id, payload, partial, cancellationToken).ConfigureAwait(false)
                        : new CollectionNotFound(collectionName);
                }

                var catalogOutcome = await LoadCatalogAsync(databaseKey, hot.Connection, transaction: null, cancellationToken).ConfigureAwait(false);
                return catalogOutcome switch
                {
                    StorageFailure f => f,
                    CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                        await UpdateAndCommitAsync(hot.Connection, databaseKey, catalog, compiled, id, payload, partial, cancellationToken).ConfigureAwait(false),
                    CompiledSchemaCatalog => new CollectionNotFound(collectionName),
                };
            }
        }

        var openOutcome = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunUpdateAsync(connScope, databaseKey, collectionName, id, payload, partial, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private ValueTask<WriteDocumentOutcome> UpsertDocumentCoreAsync(
        string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<WriteDocumentOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage)); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<WriteDocumentOutcome>(cancellationToken); }
        return TryUpsertDocumentRawFast(databaseKey, collectionName, id, payload, cancellationToken, out var fastOutcome)
            ? ValueTask.FromResult(fastOutcome)
            : UpsertDocumentSlowAsync(databaseKey, collectionName, id, payload, cancellationToken);
    }

    private async ValueTask<WriteDocumentOutcome> UpsertDocumentSlowAsync(
        string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        WriteDocumentOutcome? outcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try { if (TryUpsertDocumentRawWithSlot(slot, databaseKey, collectionName, id, payload, ref deferredCommits, cancellationToken, out var rawOutcome)) { outcome = rawOutcome; } }
                finally { slot.ExitReader(); }
            }
            if (outcome is null)
            {
                var openOutcome = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                outcome = openOutcome switch
                {
                    HotConnectionScope connScope => await RunUpsertAsync(connScope, databaseKey, collectionName, id, payload, cancellationToken).ConfigureAwait(false),
                    SqliteBusy b => StorageFailure.Busy(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                };
            }
        }
        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        return outcome.Value;
    }

    private ValueTask<DeleteDocumentOutcome> DeleteDocumentCoreAsync(
        string databaseKey, string collectionName, string id, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<DeleteDocumentOutcome>(cancellationToken); }
        return TryDeleteDocumentRawFast(databaseKey, collectionName, id, cancellationToken, out var fastOutcome)
            ? ValueTask.FromResult(fastOutcome)
            : DeleteDocumentSlowAsync(databaseKey, collectionName, id, cancellationToken);
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteDocumentSlowAsync(
        string databaseKey, string collectionName, string id, CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        DeleteDocumentOutcome? outcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try { if (TryDeleteDocumentRawWithSlot(slot, databaseKey, collectionName, id, ref deferredCommits, cancellationToken, out var rawOutcome)) { outcome = rawOutcome; } }
                finally { slot.ExitReader(); }
            }
            if (outcome is null)
            {
                var openOutcome = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                outcome = openOutcome switch
                {
                    HotConnectionScope connScope => await RunDeleteAsync(connScope, databaseKey, collectionName, id, cancellationToken).ConfigureAwait(false),
                    SqliteBusy b => StorageFailure.Busy(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                };
            }
        }
        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        return outcome.Value;
    }

    private async ValueTask<TransactionOutcome> ExecuteTransactionSlowAsync(
        string databaseKey,
        TransactionRequest request,
        TransactionTrace? trace,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested && TryExecuteTransactionGatedRaw(databaseKey, request, lease, trace, cancellationToken, out var rawOutcome)) { return rawOutcome; }
        if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
        {
            using (hot)
            {
                if (hot.Slot.Catalog is { } fastCatalog)
                {
                    return await ExecuteTransactionOperationsAsync(hot.Connection, databaseKey, request, fastCatalog, trace, cancellationToken).ConfigureAwait(false);
                }

                var catalogOutcome = await LoadCatalogAsync(databaseKey, hot.Connection, transaction: null, cancellationToken).ConfigureAwait(false);
                return catalogOutcome switch
                {
                    StorageFailure f => f,
                    CompiledSchemaCatalog catalog => await ExecuteTransactionOperationsAsync(hot.Connection, databaseKey, request, catalog, trace, cancellationToken).ConfigureAwait(false),
                };
            }
        }

        var openOutcome = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunTransactionAsync(connScope, databaseKey, request, trace, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask DisposeAsync()
    {
        var evicted = new List<DbLeaseSlot>();
        foreach (var hot in _hot.Snapshot())
        {
            if (_hot.Remove(hot.DatabaseKey, HotState.Unknown) is { } slot)
            {
                evicted.Add(slot);
            }
        }

        ReleaseEvicted(evicted);
        using var budget = new CancellationTokenSource(ShutdownCheckpointBudget, timeProvider);
        for (var i = 0; i < evicted.Count && !budget.IsCancellationRequested; i++)
        {
            var checkpointed = !IsPlatformDatabaseKey(evicted[i].DatabaseKey)
                && StandaloneCheck?.Invoke() == true
                && await CompactAndVacuumStandaloneFileQuietlyAsync(evicted[i].Path, budget.Token).ConfigureAwait(false);
            if (!checkpointed)
            {
                await SqliteAdapter.CheckpointTruncateQuietlyAsync(evicted[i].Path, budget.Token).ConfigureAwait(false);
            }
        }
        RecordCleanStops();
        _gates.Dispose();
    }

    private async ValueTask<WriteDocumentOutcome> RunInsertAsync(
        HotConnectionScope connScope,
        string databaseKey,
        string collectionName,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var catalogOutcome = await LoadCatalogForSlotAsync(connScope.Slot ?? _hot.Peek(databaseKey), conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return catalogOutcome switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                    await InsertAndCommitAsync(conn, databaseKey, compiled, payload, explicitId, cancellationToken).ConfigureAwait(false),
                CompiledSchemaCatalog => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<WriteDocumentOutcome> InsertAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CompiledCollection compiled,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var writeOutcome = await InsertInTransactionAsync(conn, tx, databaseKey, compiled, payload, explicitId, cancellationToken).ConfigureAwait(false);
        return await CommitWriteAsync(conn, tx, databaseKey, compiled.Schema.Name, OpLogKinds.DocumentInsert, writeOutcome, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> RunUpdateAsync(
        HotConnectionScope connScope,
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var catalogOutcome = await LoadCatalogForSlotAsync(connScope.Slot ?? _hot.Peek(databaseKey), conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return catalogOutcome switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                    await UpdateAndCommitAsync(conn, databaseKey, catalog, compiled, id, payload, partial, cancellationToken).ConfigureAwait(false),
                CompiledSchemaCatalog => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<WriteDocumentOutcome> UpdateAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        var slot = _hot.Peek(databaseKey);
        await using var tx = opened;
        var writeOutcome = await UpdateInTransactionAsync(conn, tx, slot, databaseKey, catalog, compiled, id, payload, partial, cancellationToken).ConfigureAwait(false);
        return await CommitWriteAsync(conn, tx, databaseKey, compiled.Schema.Name, OpLogKinds.DocumentUpdate, writeOutcome, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> RunUpsertAsync(
        HotConnectionScope connScope,
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var catalogOutcome = await LoadCatalogForSlotAsync(connScope.Slot ?? _hot.Peek(databaseKey), conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return catalogOutcome switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                    await UpsertAndCommitAsync(conn, databaseKey, catalog, compiled, id, payload, cancellationToken).ConfigureAwait(false),
                CompiledSchemaCatalog => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<WriteDocumentOutcome> UpsertAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        var slot = _hot.Peek(databaseKey);
        await using var tx = opened;
        var writeOutcome = await UpsertInTransactionAsync(conn, tx, slot, databaseKey, catalog, compiled, id, payload, cancellationToken).ConfigureAwait(false);
        return await CommitWriteAsync(conn, tx, databaseKey, compiled.Schema.Name, OpLogKinds.DocumentUpsert, writeOutcome, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> UpsertInTransactionAsync(
        SqliteConnection conn, SqliteTransaction tx, DbLeaseSlot? slot, string databaseKey,
        CompiledSchemaCatalog catalog, CompiledCollection compiled, string id, JsonElement payload, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage); }

        if (compiled.HasSearchableFields)
        {
            var existingOutcome = await FetchSingleAsync(conn, tx, compiled, id, cancellationToken).ConfigureAwait(false);
            return existingOutcome switch
            {
                StoredDocument existing => await ExecuteUpdateWithExistingAsync(conn, tx, slot, catalog, compiled, id, payload, partial: false, existing, cancellationToken, databaseKey).ConfigureAwait(false),
                DocumentNotFound => await InsertInTransactionAsync(conn, tx, databaseKey, compiled, payload, id, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            };
        }

        var probe = ProbeCreatedAtAndRowid(conn, compiled, id);
        if (probe.Failure is { } probeFailure) { return probeFailure; }
        if (!probe.Found) { return await InsertInTransactionAsync(conn, tx, databaseKey, compiled, payload, id, cancellationToken).ConfigureAwait(false); }
        if (CheckPayloadText(payload) is { } badText) { return badText; }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, id, payload, isPartialUpdate: false, existingData: null, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared when CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul => nul,
            PreparedDocument prepared => await ExecuteUpdatePreparedAsync(
                conn, tx, slot, databaseKey, catalog, compiled, prepared, probe.CreatedAt, existingData: null, knownRowid: probe.Rowid, cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct CreatedAtProbe(bool Found, DateTimeOffset CreatedAt, long Rowid, StorageFailure? Failure);

    private static CreatedAtProbe ProbeCreatedAtAndRowid(SqliteConnection conn, CompiledCollection compiled, string id)
    {
        var db = SqliteRaw.GetHandle(conn);
        if (SqliteRaw.RentStatement(db, compiled.SelectCreatedAtPositionalSql, out var lease) is { } prepErr)
        {
            return new CreatedAtProbe(false, default, 0, new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                var createdAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 0));
                var rowid = raw.sqlite3_column_int64(stmt, 1);
                healthy = true;
                return new CreatedAtProbe(true, createdAt, rowid, null);
            }
            if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
                return new CreatedAtProbe(false, default, 0, null);
            }

            return new CreatedAtProbe(false, default, 0, new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))));
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private async ValueTask<WriteDocumentOutcome> CommitWriteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        string collectionName,
        string opKind,
        WriteDocumentOutcome writeOutcome,
        CancellationToken cancellationToken)
    {
        return writeOutcome switch
        {
            StoredDocument doc => DocumentWriteOp(opKind, collectionName, doc) switch
            {
                PendingOp op => await CommitDocumentAsync(conn, tx, databaseKey, op, doc, cancellationToken).ConfigureAwait(false),
                EngineValidationFailure tooLarge => await RollbackWithAsync(tx, tooLarge).ConfigureAwait(false),
            },
            CollectionNotFound nf => await RollbackWithAsync(tx, nf).ConfigureAwait(false),
            DocumentNotFound dnf => await RollbackWithAsync(tx, dnf).ConfigureAwait(false),
            EngineValidationFailure v => await RollbackWithAsync(tx, v).ConfigureAwait(false),
            UniqueConstraintFailure u => await RollbackWithAsync(tx, u).ConfigureAwait(false),
            ForeignKeyFailure fk => await RollbackWithAsync(tx, fk).ConfigureAwait(false),
            StorageFailure s => await RollbackWithAsync(tx, s).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> CommitDocumentAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        PendingOp op,
        StoredDocument doc,
        CancellationToken cancellationToken)
    {
        var commitOutcome = await CommitWithOpLogAsync(conn, tx, databaseKey, [op], cancellationToken).ConfigureAwait(false);
        return commitOutcome switch
        {
            int => doc,
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<WriteDocumentOutcome> RollbackWithAsync(SqliteTransaction tx, WriteDocumentOutcome failure)
    {
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return failure;
    }

    private async ValueTask<DeleteDocumentOutcome> RunDeleteAsync(
        HotConnectionScope connScope,
        string databaseKey,
        string collectionName,
        string id,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var catalogOutcome = await LoadCatalogForSlotAsync(connScope.Slot ?? _hot.Peek(databaseKey), conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return catalogOutcome switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                    await DeleteAndCommitAsync(conn, databaseKey, catalog, compiled, id, cancellationToken).ConfigureAwait(false),
                CompiledSchemaCatalog => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        string id,
        CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        var slot = _hot.Peek(databaseKey);
        await using var tx = opened;
        var deleteHlc = Clock.Next();
        var deleteOutcome = await DeleteInTransactionAsync(conn, tx, slot, catalog, compiled, id, deleteHlc, cancellationToken, databaseKey: databaseKey).ConfigureAwait(false);
        if (deleteOutcome is DocumentDeleted deleted)
        {
            var commitOutcome = await CommitWithOpLogAsync(conn, tx, databaseKey, [DocumentDeleteOp(compiled.Schema.Name, deleted, deleteHlc)], cancellationToken).ConfigureAwait(false);
            return commitOutcome switch
            {
                int => deleted,
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
        return deleteOutcome;
    }

    private async ValueTask<TransactionOutcome> RunTransactionAsync(
        HotConnectionScope connScope,
        string databaseKey,
        TransactionRequest request,
        TransactionTrace? trace,
        CancellationToken cancellationToken)
    {
        using (connScope)
        {
            var conn = connScope.Connection;
            var catalogOutcome = await LoadCatalogForSlotAsync(connScope.Slot ?? _hot.Peek(databaseKey), conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return catalogOutcome switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog catalog => await ExecuteTransactionOperationsAsync(conn, databaseKey, request, catalog, trace, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<ConditionalTransactionOutcome> ExecuteTransactionOperationsAsync(
        SqliteConnection conn,
        string databaseKey,
        TransactionRequest request,
        CompiledSchemaCatalog catalog,
        IReadOnlyList<DateTimeOffset?>? expected,
        TransactionTrace? trace,
        CancellationToken cancellationToken)
    {
        var runs = PrepareCreateRuns(catalog, request.Operations);

        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        var slot = _hot.Peek(databaseKey);
        await using var tx = opened;
        trace?.StartClock();
        if (trace?.ExpectedVersions is { } snapshot)
        {
            var current = await ReadTransactionVersionsAsync(new ReadScope(conn, tx, cancellationToken), request).ConfigureAwait(false);
            if (current is StorageFailure failure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failure;
            }
            if (current is TransactionVersions versions && !versions.Versions.SequenceEqual(snapshot.Versions))
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                trace.VersionConflict = true;
                return new EngineValidationFailure("A prepared document changed before commit.");
            }
        }

        if (expected is not null && CheckTransactionPreconditions(conn, databaseKey, request, catalog, expected, trace, cancellationToken) is { } unmet)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return unmet;
        }

        var results = new TransactionResults(request.Operations.Count, request.ReturnDocuments);
        var pendingOps = new List<PendingOp>(request.Operations.Count);
        var operations = request.Operations;
        var txDb = SqliteRaw.GetHandle(conn);
        var committed = false;
        List<(string Collection, ulong DictId)>? stagedDicts = null;
        try
        {
            for (var i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                trace?.Reach(i);
                if (trace?.Expired() is { } late) { await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false); return late; }
                if (op is null || op.Collection is null || !Enum.IsDefined(op.Op))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new EngineValidationFailure($"Operation {i} must declare a valid op and collection.");
                }
                if (op.Op is TransactionOpKind.Enqueue or TransactionOpKind.Ack or TransactionOpKind.Check or TransactionOpKind.Publish)
                {
                    if (UnwrittenOpInTransaction(conn, tx, databaseKey, op, results.Items, pendingOps, trace) is { } error) { await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false); return Widen(error); }
                    continue;
                }
                if (!catalog.TryGetCollection(op.Collection, out var compiled))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new CollectionNotFound(op.Collection);
                }
                if (runs.TryGetValue(i, out var run))
                {
                    trace?.ReachRun(i);
                    var failure = run.Failure is { } unprepared
                        ? FailedInRun(trace, run.Failed, unprepared)
                        : ExecuteBulkCreateRun(txDb, SqliteAdapter.GetPooledHandleState(txDb), databaseKey, compiled, run.Documents, operations as ForkOperations, results, pendingOps, trace, ref stagedDicts, canStageDict: true, cancellationToken);
                    if (failure is { } failedBatch) { await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false); return Widen(failedBatch); }
                    i += run.Documents.Length - 1;
                    continue;
                }
                var stepFailure = op.Op == TransactionOpKind.Create
                    ? RecordTxCreate(conn, databaseKey, compiled, op, i, results, pendingOps, ref stagedDicts, cancellationToken)
                    : await ExecuteTransactionOperationAsync(conn, tx, slot, databaseKey, catalog, compiled, op, i, results, pendingOps, cancellationToken).ConfigureAwait(false);
                if (stepFailure is { } failed) { await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false); return Widen(failed); }
            }
            trace?.Leave();
            var commitOutcome = await CommitWithOpLogAsync(conn, tx, databaseKey, pendingOps, cancellationToken).ConfigureAwait(false);
            if (commitOutcome is int) { committed = true; PublishTrainedDictionaries(txDb, databaseKey, stagedDicts); return new TransactionResponse(results.Items); }
            return commitOutcome switch
            {
                int => throw new UnreachableException(),
                SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally { if (!committed) { DiscardStagedDictionaries(txDb, databaseKey, stagedDicts); } }
    }

    private async ValueTask<TransactionOutcome?> ExecuteTransactionOperationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        TransactionOperation op,
        int index,
        TransactionResults results,
        List<PendingOp> pendingOps,
        CancellationToken cancellationToken)
    {
        return op.Op switch
        {
            TransactionOpKind.Create => op.Data is { } createData
                ? RecordWrite(results, pendingOps, OpLogKinds.DocumentInsert, op, await InsertInTransactionAsync(conn, tx, databaseKey, compiled, createData, op.Id, cancellationToken).ConfigureAwait(false), Clock.Next())
                : new EngineValidationFailure($"Operation {index} (Create) requires data."),
            TransactionOpKind.Update => op is { Id: { } updateId, Data: { } updateData }
                ? RecordWrite(results, pendingOps, OpLogKinds.DocumentUpdate, op, await UpdateInTransactionAsync(conn, tx, slot, databaseKey, catalog, compiled, updateId, updateData, partial: true, cancellationToken).ConfigureAwait(false), Clock.Next())
                : new EngineValidationFailure($"Operation {index} (Update) requires id and data."),
            TransactionOpKind.Upsert => op is { Id: { } upsertId, Data: { } upsertData }
                ? RecordWrite(results, pendingOps, OpLogKinds.DocumentUpsert, op, await UpsertInTransactionAsync(conn, tx, slot, databaseKey, catalog, compiled, upsertId, upsertData, cancellationToken).ConfigureAwait(false), Clock.Next())
                : new EngineValidationFailure($"Operation {index} (Upsert) requires id and data."),
            TransactionOpKind.Delete => op.Id is { } deleteId
                ? await DeleteTransactionStepAsync(conn, tx, slot, databaseKey, catalog, compiled, op, deleteId, results, pendingOps, cancellationToken).ConfigureAwait(false)
                : new EngineValidationFailure($"Operation {index} (Delete) requires id."),
            _ => throw new UnreachableException(),
        };
    }

    private TransactionOutcome? RecordWrite(
        TransactionResults results,
        List<PendingOp> pendingOps,
        string opKind,
        TransactionOperation op,
        WriteDocumentOutcome outcome,
        long writeHlc) => outcome switch
        {
            StoredDocument doc => DocumentWriteOp(opKind, op.Collection, doc) switch
            {
                PendingOp pending => AppendTxItem(results, pendingOps, pending with { Hlc = writeHlc }, op.Op, op.Collection, doc.Id, doc),
                EngineValidationFailure tooLarge => tooLarge,
            },
            CollectionNotFound nf => nf,
            DocumentNotFound dnf => dnf,
            EngineValidationFailure v => v,
            UniqueConstraintFailure u => u,
            ForeignKeyFailure fk => fk,
            StorageFailure s => s,
        };

    private async ValueTask<TransactionOutcome?> DeleteTransactionStepAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        TransactionOperation op,
        string deleteId,
        TransactionResults results,
        List<PendingOp> pendingOps,
        CancellationToken cancellationToken)
    {
        var deleteHlc = Clock.Next();
        var outcome = await DeleteInTransactionAsync(conn, tx, slot, catalog, compiled, deleteId, deleteHlc, cancellationToken, databaseKey: databaseKey).ConfigureAwait(false);
        return RecordDelete(results, pendingOps, op, outcome, deleteHlc);
    }

    private static TransactionOutcome? RecordDelete(
        TransactionResults results,
        List<PendingOp> pendingOps,
        TransactionOperation op,
        DeleteDocumentOutcome outcome,
        long deleteHlc) => outcome switch
        {
            DocumentDeleted d => AppendTxItem(results, pendingOps, DocumentDeleteOp(op.Collection, d, deleteHlc), op.Op, op.Collection, d.Id, doc: null),
            CollectionNotFound nf => nf,
            DocumentNotFound absent when op.IfExists => RecordAbsent(results, op.Collection, absent.Id),
            DocumentNotFound dnf => dnf,
            ForeignKeyFailure fk => fk,
            StorageFailure s => s,
        };
}
