using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private sealed record WrittenDocument(StoredDocument Document, string Snapshot);

    private readonly union WriteStepOutcome(
        WrittenDocument,
        CollectionNotFound,
        DocumentNotFound,
        EngineValidationFailure,
        UniqueConstraintFailure,
        ForeignKeyFailure,
        StorageFailure);

    private readonly record struct ExistingRow(StoredDocument Document, long Rowid);

    private readonly union FetchExistingOutcome(ExistingRow, DocumentNotFound, StorageFailure);

    private EngineValidationFailure? CheckDocumentSize(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var raw = JsonMarshal.GetRawUtf8Value(payload);
        var bytes = Utf8.IsValid(raw) ? raw.Length : Encoding.UTF8.GetByteCount(payload.GetRawText());
        return bytes > _maxDocumentBytes
            ? new EngineValidationFailure($"Document is {bytes} bytes; the maximum is {_maxDocumentBytes} bytes.")
            : null;
    }

    private async ValueTask<WriteStepOutcome> InsertInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        JsonElement payload,
        string? explicitId,
        CancellationToken cancellationToken)
    {
        if (CheckDocumentSize(payload) is { } tooLarge)
        {
            return tooLarge;
        }

        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId))
        {
            return new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$.");
        }

        var preparedOutcome = DocumentCodec.PrepareForWrite(schema, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared => await ExecuteInsertPreparedAsync(conn, tx, schema, prepared, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteStepOutcome> ExecuteInsertPreparedAsync(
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
        AppendDataColumns(schema, prepared, colNames, paramNames, parameters);

        var sql = $"INSERT INTO {table} ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", paramNames)}) RETURNING rowid;";
        var inserted = await SqliteAdapter.ScalarAsync(conn, tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        return inserted switch
        {
            SqliteScalarValue { Value: long rowid } => await IndexInsertedAsync(conn, tx, schema, prepared, rowid, now, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => new StorageFailure("Document insert did not return a rowid."),
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<WriteStepOutcome> IndexInsertedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        PreparedDocument prepared,
        long rowid,
        string now,
        CancellationToken cancellationToken)
    {
        var ftsOutcome = await FtsIndex.WriteRowAsync(conn, tx, schema.Name, rowid, prepared.Id, prepared.SearchText, freshInsert: true, cancellationToken).ConfigureAwait(false);
        if (MapWriteFailure(ftsOutcome) is { } ftsFailed)
        {
            return ftsFailed;
        }

        var written = QueryCompiler.ParseTimestamp(now);
        return BuildWritten(schema, prepared, written, written);
    }

    private static WrittenDocument BuildWritten(CollectionDefinition schema, PreparedDocument prepared, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        IReadOnlyDictionary<string, JsonElement> data;
        string dataJson;
        switch (schema.Mode)
        {
            case CollectionMode.Schemaless:
                data = prepared.Fields;
                dataJson = prepared.FullDataJson;
                break;
            case CollectionMode.Hybrid:
                var columns = DocumentCodec.StoredColumns(schema, prepared);
                dataJson = EngineJson.ConcatObjects(EngineJson.SerializeObject(columns), prepared.ExtraJson);
                foreach (var extra in prepared.Fields)
                {
                    columns.TryAdd(extra.Key, extra.Value);
                }
                data = columns;
                break;
            default:
                var fields = DocumentCodec.StoredColumns(schema, prepared);
                dataJson = EngineJson.SerializeObject(fields);
                data = fields;
                break;
        }

        var document = new StoredDocument(prepared.Id, createdAt, updatedAt, data);
        var snapshot = EngineJson.SerializeDocumentSnapshot(
            document.Id,
            QueryCompiler.FormatTimestamp(document.CreatedAt),
            QueryCompiler.FormatTimestamp(document.UpdatedAt),
            dataJson);
        return new WrittenDocument(document, snapshot);
    }

    private static void AppendDataColumns(
        CollectionDefinition schema,
        PreparedDocument prepared,
        List<string> colNames,
        List<string> paramNames,
        List<(string Name, object? Value)> parameters)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            colNames.Add("_data");
            paramNames.Add("@data");
            parameters.Add(("@data", prepared.FullDataJson));
            return;
        }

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

    private async ValueTask<WriteStepOutcome> UpdateInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new EngineValidationFailure("Invalid document id.");
        }

        if (CheckDocumentSize(payload) is { } tooLarge)
        {
            return tooLarge;
        }

        var existingOutcome = await FetchExistingAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return existingOutcome switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            ExistingRow existing => await ExecuteUpdateWithExistingAsync(conn, tx, schema, payload, partial, existing, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteStepOutcome> UpdateExistingInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        ExistingRow existing,
        JsonElement payload,
        bool partial,
        CancellationToken cancellationToken)
    {
        if (CheckDocumentSize(payload) is { } tooLarge)
        {
            return tooLarge;
        }

        return await ExecuteUpdateWithExistingAsync(conn, tx, schema, payload, partial, existing, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WriteStepOutcome> ExecuteUpdateWithExistingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        JsonElement payload,
        bool partial,
        ExistingRow existing,
        CancellationToken cancellationToken)
    {
        var preparedOutcome = DocumentCodec.PrepareForWrite(schema, existing.Document.Id, payload, partial, existing.Document.Data, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared => await ExecuteUpdatePreparedAsync(conn, tx, schema, prepared, existing, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteStepOutcome> ExecuteUpdatePreparedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        PreparedDocument prepared,
        ExistingRow existing,
        CancellationToken cancellationToken)
    {
        var released = await CaptureUniqueValuesAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false);
        if (released.Failure is { } captureFailure)
        {
            return captureFailure;
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var colNames = new List<string>();
        var paramNames = new List<string>();
        var parameters = new List<(string Name, object? Value)>
        {
            ("@id", prepared.Id),
            ("@updated", now),
        };
        AppendDataColumns(schema, prepared, colNames, paramNames, parameters);
        var sets = new List<string>(colNames.Count + 1) { "_updated_at = @updated" };
        for (var i = 0; i < colNames.Count; i++)
        {
            sets.Add($"{colNames[i]} = {paramNames[i]}");
        }

        var sql = $"UPDATE {table} SET {string.Join(", ", sets)} WHERE id = @id;";
        var execOutcome = await SqliteAdapter.ExecuteAsync(conn, tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        if (MapWriteFailure(execOutcome) is { } failed)
        {
            return failed;
        }

        var ftsOutcome = await FtsIndex.WriteRowAsync(conn, tx, schema.Name, existing.Rowid, prepared.Id, prepared.SearchText, freshInsert: false, cancellationToken).ConfigureAwait(false);
        if (MapWriteFailure(ftsOutcome) is { } ftsFailed)
        {
            return ftsFailed;
        }

        if (released.Row is { Groups.Count: > 0 } previous)
        {
            var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, schema, previous, prepared.Id, now, cancellationToken).ConfigureAwait(false);
            if (reinstated is StorageFailure reinstateFailure)
            {
                return reinstateFailure;
            }
        }

        return BuildWritten(schema, prepared, existing.Document.CreatedAt, QueryCompiler.ParseTimestamp(now));
    }

    private static async ValueTask<FetchExistingOutcome> FetchExistingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var rowidOrdinal = DocumentCodec.SelectColumnCount(schema);
        var query = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {selectCols}, t0.rowid FROM {table} t0 WHERE t0.id = @id LIMIT 1;",
            [("@id", id)],
            reader => new ExistingRow(DocumentCodec.ReadRow(schema, reader), reader.GetInt64(rowidOrdinal)),
            cancellationToken).ConfigureAwait(false);

        return query switch
        {
            IReadOnlyList<ExistingRow> rows when rows.Count > 0 => rows[0],
            IReadOnlyList<ExistingRow> => new DocumentNotFound(schema.Name, id),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private readonly record struct UniqueCapture(DisplacedRow? Row, StorageFailure? Failure);

    private static async ValueTask<UniqueCapture> CaptureUniqueValuesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        if (!OpLogApplier.HasUniqueGroups(schema))
        {
            return new UniqueCapture(null, null);
        }

        var captured = await OpLogApplier.CaptureUniqueValuesAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return captured switch
        {
            DisplacedRow row => new UniqueCapture(row, null),
            StorageFailure failure => new UniqueCapture(null, failure),
        };
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string id,
        long deleteHlc,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new DocumentNotFound(schema.Name, id);
        }

        var rowidLookup = await FtsIndex.LookupRowidAsync(conn, tx, schema.Name, id, cancellationToken).ConfigureAwait(false);
        var rowid = rowidLookup switch
        {
            IReadOnlyList<long> found when found.Count > 0 => found[0],
            IReadOnlyList<long> => (long?)null,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (rowid is not { } liveRowid)
        {
            return rowidLookup switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<long> => new DocumentNotFound(schema.Name, id),
            };
        }

        return await DeleteRowAsync(conn, tx, schemas, schema, id, liveRowid, deleteHlc, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DeleteDocumentOutcome> DeleteRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string id,
        long liveRowid,
        long deleteHlc,
        CancellationToken cancellationToken)
    {
        var released = await CaptureUniqueValuesAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        if (released.Failure is { } captureFailure)
        {
            return captureFailure;
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var removed = await RunWriteStepsAsync(
            [
                () => OpLogApplier.CleanCascadedChildrenAsync(conn, tx, schemas, schema.Name, id, deleteHlc, nodeId, cancellationToken),
                () => FtsIndex.DeleteRowidAsync(conn, tx, schema.Name, liveRowid, cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE id = @id;", [("@id", id)], cancellationToken),
            ],
            0).ConfigureAwait(false);
        if (MapDeleteFailure(removed) is { } deleteFailure)
        {
            return deleteFailure;
        }

        if (released.Row is { Groups.Count: > 0 } previous)
        {
            var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
            var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, schema, previous, id, now, cancellationToken).ConfigureAwait(false);
            if (reinstated is StorageFailure reinstateFailure)
            {
                return reinstateFailure;
            }
        }

        return new DocumentDeleted(schema.Name, id);
    }

    private static DeleteDocumentOutcome? MapDeleteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static WriteStepOutcome? MapWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
