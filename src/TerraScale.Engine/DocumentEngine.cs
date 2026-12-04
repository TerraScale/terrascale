using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine(string dataDirectory, TimeProvider timeProvider) : IAsyncDisposable
{
    private readonly string _dbsDirectory = Path.Combine(dataDirectory, "dbs");
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public async ValueTask<WriteDocumentOutcome> InsertDocumentAsync(
        string databaseKey,
        string collectionName,
        JsonElement payload,
        string? explicitId = null,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunInsertAsync(conn, collectionName, payload, explicitId, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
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

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunUpdateAsync(conn, collectionName, id, payload, partial, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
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

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunUpsertAsync(conn, collectionName, id, payload, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<DeleteDocumentOutcome> DeleteDocumentAsync(
        string databaseKey,
        string collectionName,
        string id,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunDeleteAsync(conn, collectionName, id, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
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

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunTransactionAsync(conn, request, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public ValueTask<DatabaseDeleted> DeleteDatabaseAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SqliteConnection.ClearAllPools();
        var path = DatabasePath(databaseKey);
        DeleteFileIfExists(path);
        DeleteFileIfExists($"{path}-wal");
        DeleteFileIfExists($"{path}-shm");
        return ValueTask.FromResult(new DatabaseDeleted(databaseKey));
    }

    public ValueTask DisposeAsync()
    {
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
        _gates.Clear();
        return ValueTask.CompletedTask;
    }

    private async ValueTask<WriteDocumentOutcome> RunInsertAsync(
        SqliteConnection conn,
        string collectionName,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (schemasOutcome is StorageFailure err)
            {
                return err;
            }
            var schemas = ExtractSchemas(schemasOutcome);
            if (!schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            await using var tx = conn.BeginTransaction();
            var writeOutcome = await InsertInTransactionAsync(conn, tx, schema, payload, explicitId, cancellationToken).ConfigureAwait(false);
            if (writeOutcome is StoredDocument doc)
            {
                var commitOutcome = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                return commitOutcome switch
                {
                    int => doc,
                    SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                    SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                    SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                };
            }
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return writeOutcome;
        }
    }

    private async ValueTask<WriteDocumentOutcome> RunUpdateAsync(
        SqliteConnection conn,
        string collectionName,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (schemasOutcome is StorageFailure err)
            {
                return err;
            }
            var schemas = ExtractSchemas(schemasOutcome);
            if (!schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            await using var tx = conn.BeginTransaction();
            var writeOutcome = await UpdateInTransactionAsync(conn, tx, schema, id, payload, partial, cancellationToken).ConfigureAwait(false);
            if (writeOutcome is StoredDocument doc)
            {
                var commitOutcome = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                return commitOutcome switch
                {
                    int => doc,
                    SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                    SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                    SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                };
            }
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return writeOutcome;
        }
    }

    private async ValueTask<WriteDocumentOutcome> RunUpsertAsync(
        SqliteConnection conn,
        string collectionName,
        string id,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (schemasOutcome is StorageFailure err)
            {
                return err;
            }
            var schemas = ExtractSchemas(schemasOutcome);
            if (!schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            await using var tx = conn.BeginTransaction();
            var existingOutcome = await FetchSingleAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
            var writeOutcome = existingOutcome switch
            {
                StoredDocument => await UpdateInTransactionAsync(conn, tx, schema, id, payload, partial: false, cancellationToken).ConfigureAwait(false),
                DocumentNotFound => await InsertInTransactionAsync(conn, tx, schema, payload, id, cancellationToken).ConfigureAwait(false),
                StorageFailure f => (WriteDocumentOutcome)f,
            };

            if (writeOutcome is StoredDocument doc)
            {
                var commitOutcome = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                return commitOutcome switch
                {
                    int => doc,
                    SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                    SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                    SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                };
            }
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return writeOutcome;
        }
    }

    private static async ValueTask<DeleteDocumentOutcome> RunDeleteAsync(
        SqliteConnection conn,
        string collectionName,
        string id,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (schemasOutcome is StorageFailure err)
            {
                return err;
            }
            var schemas = ExtractSchemas(schemasOutcome);
            if (!schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            await using var tx = conn.BeginTransaction();
            var deleteOutcome = await DeleteInTransactionAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
            if (deleteOutcome is DocumentDeleted deleted)
            {
                var commitOutcome = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                return commitOutcome switch
                {
                    int => deleted,
                    SqliteUniqueViolation u => new StorageFailure(u.Detail),
                    SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                    SqliteConstraintViolation c => new StorageFailure(c.Detail),
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                };
            }
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return deleteOutcome;
        }
    }

    private async ValueTask<TransactionOutcome> RunTransactionAsync(
        SqliteConnection conn,
        TransactionRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var schemasOutcome = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (schemasOutcome is StorageFailure err)
            {
                return err;
            }
            var schemas = ExtractSchemas(schemasOutcome);

            await using var tx = conn.BeginTransaction();
            var results = new List<TransactionResultItem>(request.Operations.Count);

            for (var i = 0; i < request.Operations.Count; i++)
            {
                var op = request.Operations[i];
                if (!schemas.TryGetValue(op.Collection, out var schema))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new CollectionNotFound(op.Collection);
                }

                TransactionOutcome? stepFailure = null;
                switch (op.Op)
                {
                    case TransactionOpKind.Create:
                    {
                        if (op.Data is not { } data)
                        {
                            stepFailure = new EngineValidationFailure($"Operation {i} (Create) requires data.");
                            break;
                        }
                        var writeOutcome = await InsertInTransactionAsync(conn, tx, schema, data, op.Id, cancellationToken).ConfigureAwait(false);
                        stepFailure = writeOutcome switch
                        {
                            StoredDocument doc => AppendTxItem(results, TransactionOpKind.Create, op.Collection, doc.Id, doc),
                            CollectionNotFound nf => nf,
                            DocumentNotFound dnf => dnf,
                            EngineValidationFailure v => v,
                            UniqueConstraintFailure u => u,
                            ForeignKeyFailure fk => fk,
                            StorageFailure s => s,
                        };
                        break;
                    }
                    case TransactionOpKind.Update:
                    {
                        if (op.Id is not { } id || op.Data is not { } data)
                        {
                            stepFailure = new EngineValidationFailure($"Operation {i} (Update) requires id and data.");
                            break;
                        }
                        var writeOutcome = await UpdateInTransactionAsync(conn, tx, schema, id, data, partial: true, cancellationToken).ConfigureAwait(false);
                        stepFailure = writeOutcome switch
                        {
                            StoredDocument doc => AppendTxItem(results, TransactionOpKind.Update, op.Collection, doc.Id, doc),
                            CollectionNotFound nf => nf,
                            DocumentNotFound dnf => dnf,
                            EngineValidationFailure v => v,
                            UniqueConstraintFailure u => u,
                            ForeignKeyFailure fk => fk,
                            StorageFailure s => s,
                        };
                        break;
                    }
                    case TransactionOpKind.Upsert:
                    {
                        if (op.Id is not { } id || op.Data is not { } data)
                        {
                            stepFailure = new EngineValidationFailure($"Operation {i} (Upsert) requires id and data.");
                            break;
                        }
                        var existing = await FetchSingleAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
                        var writeOutcome = existing switch
                        {
                            StoredDocument => await UpdateInTransactionAsync(conn, tx, schema, id, data, partial: false, cancellationToken).ConfigureAwait(false),
                            DocumentNotFound => await InsertInTransactionAsync(conn, tx, schema, data, id, cancellationToken).ConfigureAwait(false),
                            StorageFailure f => (WriteDocumentOutcome)f,
                        };
                        stepFailure = writeOutcome switch
                        {
                            StoredDocument doc => AppendTxItem(results, TransactionOpKind.Upsert, op.Collection, doc.Id, doc),
                            CollectionNotFound nf => nf,
                            DocumentNotFound dnf => dnf,
                            EngineValidationFailure v => v,
                            UniqueConstraintFailure u => u,
                            ForeignKeyFailure fk => fk,
                            StorageFailure s => s,
                        };
                        break;
                    }
                    case TransactionOpKind.Delete:
                    {
                        if (op.Id is not { } id)
                        {
                            stepFailure = new EngineValidationFailure($"Operation {i} (Delete) requires id.");
                            break;
                        }
                        var delOutcome = await DeleteInTransactionAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
                        stepFailure = delOutcome switch
                        {
                            DocumentDeleted d => AppendTxItem(results, TransactionOpKind.Delete, op.Collection, d.Id, doc: null),
                            CollectionNotFound nf => nf,
                            DocumentNotFound dnf => dnf,
                            ForeignKeyFailure fk => fk,
                            StorageFailure s => s,
                        };
                        break;
                    }
                    default:
                        throw new UnreachableException();
                }

                if (stepFailure is { } failed)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return failed;
                }
            }

            var commitOutcome = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            return commitOutcome switch
            {
                int => new TransactionResponse(results),
                SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private static TransactionOutcome? AppendTxItem(
        List<TransactionResultItem> results,
        TransactionOpKind kind,
        string collection,
        string id,
        StoredDocument? doc)
    {
        results.Add(new TransactionResultItem(kind, collection, id, doc));
        return null;
    }

    private async ValueTask<WriteDocumentOutcome> InsertInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        var preparedOutcome = DocumentCodec.PrepareForWrite(schema, explicitId, payload, isPartialUpdate: false, existingData: null);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared => await ExecuteInsertPreparedAsync(conn, tx, schema, prepared, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteInsertPreparedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        PreparedDocument prepared,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var colNames = new List<string> { "id", "_created_at", "_updated_at" };
        var paramNames = new List<string> { "@id", "@created", "@updated" };
        var parameters = new List<(string Name, object? Value)>
        {
            ("@id", prepared.Id),
            ("@created", now),
            ("@updated", now),
        };

        if (schema.Mode == CollectionMode.Schemaless)
        {
            colNames.Add("_data");
            paramNames.Add("@data");
            parameters.Add(("@data", prepared.FullDataJson));
        }
        else
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                var pName = $"@c{i}";
                colNames.Add(Identifiers.Quote(Identifiers.FieldColumn(field.Name)));
                paramNames.Add(pName);
                parameters.Add((pName, prepared.Columns.GetValueOrDefault(field.Name)));
            }
            if (schema.Mode == CollectionMode.Hybrid)
            {
                colNames.Add("_extra");
                paramNames.Add("@extra");
                parameters.Add(("@extra", prepared.ExtraJson));
            }
        }

        var sql = $"INSERT INTO {table} ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", paramNames)});";
        var execOutcome = await SqliteAdapter.ExecuteAsync(conn, tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        var mappedError = MapWriteFailure(execOutcome);
        if (mappedError is { } failed)
        {
            return failed;
        }

        var ftsOutcome = await SyncFtsAsync(conn, tx, schema.Name, prepared.Id, prepared.SearchText, cancellationToken).ConfigureAwait(false);
        var ftsError = MapWriteFailure(ftsOutcome);
        if (ftsError is { } ftsFailed)
        {
            return ftsFailed;
        }

        var fetched = await FetchSingleAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            StoredDocument doc => doc,
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            null => throw new UnreachableException(),
        };
    }

    private async ValueTask<WriteDocumentOutcome> UpdateInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        var existingOutcome = await FetchSingleAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return existingOutcome switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument existing => await ExecuteUpdateWithExistingAsync(conn, tx, schema, id, payload, partial, existing, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdateWithExistingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        JsonElement payload,
        bool partial,
        StoredDocument existing,
        CancellationToken cancellationToken)
    {
        var preparedOutcome = DocumentCodec.PrepareForWrite(schema, id, payload, partial, existing.Data);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared => await ExecuteUpdatePreparedAsync(conn, tx, schema, prepared, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdatePreparedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        PreparedDocument prepared,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var sets = new List<string> { "_updated_at = @updated" };
        var parameters = new List<(string Name, object? Value)>
        {
            ("@id", prepared.Id),
            ("@updated", now),
        };

        if (schema.Mode == CollectionMode.Schemaless)
        {
            sets.Add("_data = @data");
            parameters.Add(("@data", prepared.FullDataJson));
        }
        else
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                var pName = $"@c{i}";
                sets.Add($"{Identifiers.Quote(Identifiers.FieldColumn(field.Name))} = {pName}");
                parameters.Add((pName, prepared.Columns.GetValueOrDefault(field.Name)));
            }
            if (schema.Mode == CollectionMode.Hybrid)
            {
                sets.Add("_extra = @extra");
                parameters.Add(("@extra", prepared.ExtraJson));
            }
        }

        var sql = $"UPDATE {table} SET {string.Join(", ", sets)} WHERE id = @id;";
        var execOutcome = await SqliteAdapter.ExecuteAsync(conn, tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        var mappedError = MapWriteFailure(execOutcome);
        if (mappedError is { } failed)
        {
            return failed;
        }

        var ftsOutcome = await SyncFtsAsync(conn, tx, schema.Name, prepared.Id, prepared.SearchText, cancellationToken).ConfigureAwait(false);
        var ftsError = MapWriteFailure(ftsOutcome);
        if (ftsError is { } ftsFailed)
        {
            return ftsFailed;
        }

        var fetched = await FetchSingleAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            StoredDocument doc => doc,
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            null => throw new UnreachableException(),
        };
    }

    private static async ValueTask<DeleteDocumentOutcome> DeleteInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var execOutcome = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"DELETE FROM {table} WHERE id = @id;",
            [("@id", id)],
            cancellationToken).ConfigureAwait(false);

        return execOutcome switch
        {
            int rows when rows == 0 => new DocumentNotFound(schema.Name, id),
            int => await DeleteFtsAndFinishAsync(conn, tx, schema.Name, id, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DeleteDocumentOutcome> DeleteFtsAndFinishAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        string id,
        CancellationToken cancellationToken)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        var ftsDel = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"DELETE FROM {fts} WHERE doc_id = @id;",
            [("@id", id)],
            cancellationToken).ConfigureAwait(false);

        return ftsDel switch
        {
            int => new DocumentDeleted(collectionName, id),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<SqliteWriteOutcome> SyncFtsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        string id,
        string searchText,
        CancellationToken cancellationToken)
    {
        var fts = Identifiers.Quote(Identifiers.FtsTable(collectionName));
        var del = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"DELETE FROM {fts} WHERE doc_id = @id;",
            [("@id", id)],
            cancellationToken).ConfigureAwait(false);
        if (del is not int)
        {
            return del;
        }
        return await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            $"INSERT INTO {fts} (doc_id, content) VALUES (@id, @content);",
            [("@id", id), ("@content", searchText)],
            cancellationToken).ConfigureAwait(false);
    }

    private static WriteDocumentOutcome? MapWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private SemaphoreSlim GetGate(string databaseKey) =>
        _gates.GetOrAdd(databaseKey, static _ => new SemaphoreSlim(1, 1));

    private string DatabasePath(string databaseKey)
    {
        Directory.CreateDirectory(_dbsDirectory);
        var safe = databaseKey.Replace('/', '_').Replace('\\', '_');
        return Path.Combine(_dbsDirectory, $"{safe}.db");
    }

    private async ValueTask<SqliteOpenOutcome> OpenAndBootstrapAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var openOutcome = await SqliteAdapter.OpenAsync(DatabasePath(databaseKey), cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await BootstrapConnectionAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SqliteOpenOutcome> BootstrapConnectionAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var boot = await SqliteAdapter.ExecuteAsync(conn, transaction: null, SchemaCompiler.BootstrapSql, [], cancellationToken).ConfigureAwait(false);
        return boot switch
        {
            int => conn,
            SqliteUniqueViolation u => await DisposeAndFailAsync(conn, new SqliteStorageFailure(u.Detail)).ConfigureAwait(false),
            SqliteForeignKeyViolation fk => await DisposeAndFailAsync(conn, new SqliteStorageFailure(fk.Detail)).ConfigureAwait(false),
            SqliteConstraintViolation c => await DisposeAndFailAsync(conn, new SqliteStorageFailure(c.Detail)).ConfigureAwait(false),
            SqliteBusy b => await DisposeAndBusyAsync(conn, b).ConfigureAwait(false),
            SqliteStorageFailure f => await DisposeAndFailAsync(conn, f).ConfigureAwait(false),
        };
    }

    private static async ValueTask<SqliteOpenOutcome> DisposeAndFailAsync(SqliteConnection conn, SqliteStorageFailure failure)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return failure;
    }

    private static async ValueTask<SqliteOpenOutcome> DisposeAndBusyAsync(SqliteConnection conn, SqliteBusy busy)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return busy;
    }

    private readonly union LoadSchemasOutcome(Dictionary<string, CollectionDefinition>, StorageFailure);

    private static async ValueTask<LoadSchemasOutcome> LoadSchemasAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var query = await SqliteAdapter.QueryAsync(
            conn,
            transaction,
            "SELECT name, definition FROM _ts_collections ORDER BY name ASC;",
            [],
            static reader => (Name: reader.GetString(0), Json: reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<(string Name, string Json)> rows => ParseSchemaRows(rows),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static LoadSchemasOutcome ParseSchemaRows(IReadOnlyList<(string Name, string Json)> rows)
    {
        var map = new Dictionary<string, CollectionDefinition>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var parsed = EngineJson.ParseSchema(rows[i].Json);
            var err = parsed switch
            {
                CollectionDefinition def => AddSchema(map, def),
                JsonParseFailed f => (StorageFailure?)new StorageFailure($"Corrupt schema for '{rows[i].Name}': {f.Message}"),
            };
            if (err is { } failure)
            {
                return failure;
            }
        }
        return map;
    }

    private static StorageFailure? AddSchema(Dictionary<string, CollectionDefinition> map, CollectionDefinition def)
    {
        map[def.Name] = def;
        return null;
    }

    private static Dictionary<string, CollectionDefinition> ExtractSchemas(LoadSchemasOutcome outcome) => outcome switch
    {
        Dictionary<string, CollectionDefinition> map => map,
        StorageFailure f => throw new UnreachableException(f.Detail),
    };

    private readonly union FetchSingleOutcome(StoredDocument, DocumentNotFound, StorageFailure);

    private static async ValueTask<FetchSingleOutcome> FetchSingleAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var query = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {selectCols} FROM {table} t0 WHERE t0.id = @id LIMIT 1;",
            [("@id", id)],
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<StoredDocument> rows when rows.Count > 0 => rows[0],
            IReadOnlyList<StoredDocument> => new DocumentNotFound(schema.Name, id),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
