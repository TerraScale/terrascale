using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine(string dataDirectory, TimeProvider timeProvider, string nodeId, int maxHotDatabases) : IAsyncDisposable
{
    public const int MaxTransactionOperations = 250;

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

    public DocumentEngine(string dataDirectory, TimeProvider timeProvider, string nodeId, int maxHotDatabases, int sqliteCacheKb)
        : this(dataDirectory, timeProvider, nodeId, maxHotDatabases)
    {
        SqliteAdapter.ConfigureCacheSizeKb(sqliteCacheKb);
    }

    public DocumentEngine(string dataDirectory, TimeProvider timeProvider, string nodeId)
        : this(dataDirectory, timeProvider, nodeId, ReadMaxHotDatabases())
    {
    }

    public DocumentEngine(string dataDirectory, TimeProvider timeProvider)
        : this(dataDirectory, timeProvider, "local")
    {
    }

    public async ValueTask<WriteDocumentOutcome> InsertDocumentAsync(
        string databaseKey,
        string collectionName,
        JsonElement payload,
        string? explicitId = null,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunInsertAsync(conn, databaseKey, collectionName, payload, explicitId, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<WriteDocumentOutcome> UpdateDocumentAsync(
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial = true,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new EngineValidationFailure("Invalid document id.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunUpdateAsync(conn, databaseKey, collectionName, id, payload, partial, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<WriteDocumentOutcome> UpsertDocumentAsync(
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new EngineValidationFailure("Invalid document id.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunUpsertAsync(conn, databaseKey, collectionName, id, payload, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<DeleteDocumentOutcome> DeleteDocumentAsync(
        string databaseKey,
        string collectionName,
        string id,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunDeleteAsync(conn, databaseKey, collectionName, id, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<TransactionOutcome> ExecuteTransactionAsync(
        string databaseKey,
        TransactionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Operations is null || request.Operations.Count == 0)
        {
            return new EngineValidationFailure("Transaction must contain at least one operation.");
        }
        if (request.Operations.Count > MaxTransactionOperations)
        {
            return new EngineValidationFailure($"Transaction cannot contain more than {MaxTransactionOperations} operations.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunTransactionAsync(conn, databaseKey, request, cancellationToken).ConfigureAwait(false),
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
            await SqliteAdapter.CheckpointTruncateQuietlyAsync(evicted[i].Path, budget.Token).ConfigureAwait(false);
        }

        _gates.Dispose();
    }

    private async ValueTask<WriteDocumentOutcome> RunInsertAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return schemasOutcome switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas when schemas.TryGetValue(collectionName, out var schema) =>
                    await InsertAndCommitAsync(conn, databaseKey, schema, payload, explicitId, cancellationToken).ConfigureAwait(false),
                Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<WriteDocumentOutcome> InsertAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition schema,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        var begun = SqliteAdapter.BeginImmediate(conn);
        if (begun is not SqliteTransaction opened)
        {
            return StorageFailure.BeginFailed(begun);
        }

        await using var tx = opened;
        var writeOutcome = await InsertInTransactionAsync(conn, tx, schema, payload, explicitId, cancellationToken).ConfigureAwait(false);
        return await CommitWriteAsync(conn, tx, databaseKey, schema.Name, OpLogKinds.DocumentInsert, writeOutcome, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> RunUpdateAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return schemasOutcome switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas when schemas.TryGetValue(collectionName, out var schema) =>
                    await UpdateAndCommitAsync(conn, databaseKey, schema, id, payload, partial, cancellationToken).ConfigureAwait(false),
                Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<WriteDocumentOutcome> UpdateAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition schema,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        var begun = SqliteAdapter.BeginImmediate(conn);
        if (begun is not SqliteTransaction opened)
        {
            return StorageFailure.BeginFailed(begun);
        }

        await using var tx = opened;
        var writeOutcome = await UpdateInTransactionAsync(conn, tx, schema, id, payload, partial, cancellationToken).ConfigureAwait(false);
        return await CommitWriteAsync(conn, tx, databaseKey, schema.Name, OpLogKinds.DocumentUpdate, writeOutcome, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> RunUpsertAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return schemasOutcome switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas when schemas.TryGetValue(collectionName, out var schema) =>
                    await UpsertAndCommitAsync(conn, databaseKey, schema, id, payload, cancellationToken).ConfigureAwait(false),
                Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<WriteDocumentOutcome> UpsertAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition schema,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var begun = SqliteAdapter.BeginImmediate(conn);
        if (begun is not SqliteTransaction opened)
        {
            return StorageFailure.BeginFailed(begun);
        }

        await using var tx = opened;
        var writeOutcome = await UpsertInTransactionAsync(conn, tx, schema, id, payload, cancellationToken).ConfigureAwait(false);
        return await CommitWriteAsync(conn, tx, databaseKey, schema.Name, OpLogKinds.DocumentUpsert, writeOutcome, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteDocumentOutcome> UpsertInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var existingOutcome = await FetchExistingAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return existingOutcome switch
        {
            ExistingRow existing => await ExecuteUpdateWithExistingAsync(conn, tx, schema, payload, partial: false, existing, cancellationToken).ConfigureAwait(false),
            DocumentNotFound => await InsertInTransactionAsync(conn, tx, schema, payload, id, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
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
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string id,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return schemasOutcome switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas when schemas.TryGetValue(collectionName, out var schema) =>
                    await DeleteAndCommitAsync(conn, databaseKey, schemas, schema, id, cancellationToken).ConfigureAwait(false),
                Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
            };
        }
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteAndCommitAsync(
        SqliteConnection conn,
        string databaseKey,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var begun = SqliteAdapter.BeginImmediate(conn);
        if (begun is not SqliteTransaction opened)
        {
            return StorageFailure.BeginFailed(begun);
        }

        await using var tx = opened;
        var deleteHlc = Clock.Next();
        var deleteOutcome = await DeleteInTransactionAsync(conn, tx, schemas, schema, id, deleteHlc, cancellationToken).ConfigureAwait(false);
        if (deleteOutcome is DocumentDeleted deleted)
        {
            var commitOutcome = await CommitWithOpLogAsync(conn, tx, databaseKey, [DocumentDeleteOp(schema.Name, deleted.Id, deleteHlc)], cancellationToken).ConfigureAwait(false);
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
        SqliteConnection conn,
        string databaseKey,
        TransactionRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return schemasOutcome switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteTransactionOperationsAsync(conn, databaseKey, request, schemas, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<TransactionOutcome> ExecuteTransactionOperationsAsync(
        SqliteConnection conn,
        string databaseKey,
        TransactionRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var begun = SqliteAdapter.BeginImmediate(conn);
        if (begun is not SqliteTransaction opened)
        {
            return StorageFailure.BeginFailed(begun);
        }

        await using var tx = opened;
        var results = new List<TransactionResultItem>(request.Operations.Count);
        var pendingOps = new List<PendingOp>(request.Operations.Count);

        for (var i = 0; i < request.Operations.Count; i++)
        {
            var op = request.Operations[i];
            if (op is null || op.Collection is null || !Enum.IsDefined(op.Op))
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return new EngineValidationFailure($"Operation {i} must declare a valid op and collection.");
            }

            TransactionOutcome? stepFailure = schemas.TryGetValue(op.Collection, out var schema)
                ? await ExecuteTransactionOperationAsync(conn, tx, schemas, schema, op, i, results, pendingOps, cancellationToken).ConfigureAwait(false)
                : new CollectionNotFound(op.Collection);

            if (stepFailure is { } failed)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failed;
            }
        }

        var commitOutcome = await CommitWithOpLogAsync(conn, tx, databaseKey, pendingOps, cancellationToken).ConfigureAwait(false);
        return commitOutcome switch
        {
            int => new TransactionResponse(results),
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<TransactionOutcome?> ExecuteTransactionOperationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        TransactionOperation op,
        int index,
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        CancellationToken cancellationToken)
    {
        return op.Op switch
        {
            TransactionOpKind.Create => op.Data is { } createData
                ? RecordWrite(results, pendingOps, OpLogKinds.DocumentInsert, op, await InsertInTransactionAsync(conn, tx, schema, createData, op.Id, cancellationToken).ConfigureAwait(false), Clock.Next())
                : new EngineValidationFailure($"Operation {index} (Create) requires data."),
            TransactionOpKind.Update => op is { Id: { } updateId, Data: { } updateData }
                ? RecordWrite(results, pendingOps, OpLogKinds.DocumentUpdate, op, await UpdateInTransactionAsync(conn, tx, schema, updateId, updateData, partial: true, cancellationToken).ConfigureAwait(false), Clock.Next())
                : new EngineValidationFailure($"Operation {index} (Update) requires id and data."),
            TransactionOpKind.Upsert => op is { Id: { } upsertId, Data: { } upsertData }
                ? RecordWrite(results, pendingOps, OpLogKinds.DocumentUpsert, op, await UpsertInTransactionAsync(conn, tx, schema, upsertId, upsertData, cancellationToken).ConfigureAwait(false), Clock.Next())
                : new EngineValidationFailure($"Operation {index} (Upsert) requires id and data."),
            TransactionOpKind.Delete => op.Id is { } deleteId
                ? await DeleteTransactionStepAsync(conn, tx, schemas, schema, op, deleteId, results, pendingOps, cancellationToken).ConfigureAwait(false)
                : new EngineValidationFailure($"Operation {index} (Delete) requires id."),
            _ => throw new UnreachableException(),
        };
    }

    private TransactionOutcome? RecordWrite(
        List<TransactionResultItem> results,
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
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        TransactionOperation op,
        string deleteId,
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        CancellationToken cancellationToken)
    {
        var deleteHlc = Clock.Next();
        var outcome = await DeleteInTransactionAsync(conn, tx, schemas, schema, deleteId, deleteHlc, cancellationToken).ConfigureAwait(false);
        return RecordDelete(results, pendingOps, op, outcome, deleteHlc);
    }

    private static TransactionOutcome? RecordDelete(
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        TransactionOperation op,
        DeleteDocumentOutcome outcome,
        long deleteHlc) => outcome switch
        {
            DocumentDeleted d => AppendTxItem(results, pendingOps, DocumentDeleteOp(op.Collection, d.Id, deleteHlc), op.Op, op.Collection, d.Id, doc: null),
            CollectionNotFound nf => nf,
            DocumentNotFound dnf => dnf,
            ForeignKeyFailure fk => fk,
            StorageFailure s => s,
        };

    private static TransactionOutcome? AppendTxItem(
        List<TransactionResultItem> results,
        List<PendingOp> pendingOps,
        PendingOp pendingOp,
        TransactionOpKind kind,
        string collection,
        string id,
        StoredDocument? doc)
    {
        results.Add(new TransactionResultItem(kind, collection, id, doc));
        pendingOps.Add(pendingOp);
        return null;
    }
}
