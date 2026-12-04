using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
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

        return await FetchWrittenAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false);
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

        return await FetchWrittenAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WriteDocumentOutcome> FetchWrittenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var fetched = await FetchSingleAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            StoredDocument doc => doc,
            DocumentNotFound nf => nf,
            StorageFailure f => f,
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

    internal static async ValueTask<SqliteWriteOutcome> SyncFtsAsync(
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
}
