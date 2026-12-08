using System.Runtime.InteropServices;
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
    private readonly record struct ExistingRow(StoredDocument Document, long Rowid);

    private readonly union FetchExistingOutcome(ExistingRow, DocumentNotFound, StorageFailure);

    private readonly record struct DeletedRefs(IReadOnlyDictionary<string, string>? Values);

    private readonly union DeletedRefsOutcome(DeletedRefs, StorageFailure);

    private static EngineValidationFailure? CheckPayloadText(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var raw = JsonMarshal.GetRawUtf8Value(payload);
        if (!Utf8.IsValid(raw))
        {
            return new EngineValidationFailure("Document payload is not valid UTF-8.");
        }

        return HasUnpairedSurrogateEscape(raw)
            ? new EngineValidationFailure("Document payload contains an unpaired UTF-16 surrogate escape.")
            : null;
    }

    private static bool HasUnpairedSurrogateEscape(ReadOnlySpan<byte> json)
    {
        var i = json.IndexOf((byte)'\\');
        while (i >= 0)
        {
            var next = i + 2;
            if (json[i + 1] == (byte)'u')
            {
                var unit = ReadHex4(json.Slice(i + 2, 4));
                next = i + 6;
                if (unit is >= 0xDC00 and <= 0xDFFF)
                {
                    return true;
                }

                if (unit is >= 0xD800 and <= 0xDBFF)
                {
                    if (next + 6 > json.Length || json[next] != (byte)'\\' || json[next + 1] != (byte)'u' || ReadHex4(json.Slice(next + 2, 4)) is < 0xDC00 or > 0xDFFF)
                    {
                        return true;
                    }

                    next += 6;
                }
            }

            var rest = json[next..].IndexOf((byte)'\\');
            i = rest < 0 ? -1 : next + rest;
        }

        return false;
    }

    private static int ReadHex4(ReadOnlySpan<byte> digits)
    {
        var value = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[i];
            value = (value << 4) | digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - '0',
                >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
                _ => digit - 'A' + 10,
            };
        }

        return value;
    }

    private static EngineValidationFailure? CheckTypedText(CollectionDefinition schema, JsonElement payload, bool partial, PreparedDocument prepared)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return null;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field.Type is FieldType.Text or FieldType.Ref
                && prepared.Columns.GetValueOrDefault(field.Name) is string text
                && text.Contains('\0')
                && (!partial || payload.TryGetProperty(field.Name, out _)))
            {
                return new EngineValidationFailure($"Field '{field.Name}' contains a NUL character (U+0000); typed text fields cannot store it.");
            }
        }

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
        if (explicitId is not null && !Identifiers.IsValidDocumentId(explicitId))
        {
            return new EngineValidationFailure("Document id must match ^[a-zA-Z0-9_-]{1,128}$.");
        }

        if (CheckPayloadText(payload) is { } badText)
        {
            return badText;
        }

        var preparedOutcome = DocumentCodec.PrepareForWrite(schema, explicitId, payload, isPartialUpdate: false, existingData: null, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared when CheckTypedText(schema, payload, partial: false, prepared) is { } nul => nul,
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
        AppendDataColumns(schema, prepared, colNames, paramNames, parameters);

        var rowidOrdinal = DocumentCodec.SelectColumnCount(schema);
        var sql = $"INSERT INTO {table} ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", paramNames)}) RETURNING {DocumentCodec.BuildReturningColumns(schema)}, rowid;";
        var inserted = await SqliteAdapter.ReturningAsync(
            conn,
            tx,
            sql,
            parameters,
            reader => new ExistingRow(DocumentCodec.ReadRow(schema, reader), reader.GetInt64(rowidOrdinal)),
            cancellationToken).ConfigureAwait(false);
        return inserted switch
        {
            IReadOnlyList<ExistingRow> rows when rows.Count > 0 => await IndexInsertedAsync(conn, tx, schema, prepared, rows[0], cancellationToken).ConfigureAwait(false),
            IReadOnlyList<ExistingRow> => new StorageFailure("Document insert did not return the stored row."),
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<WriteDocumentOutcome> IndexInsertedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        PreparedDocument prepared,
        ExistingRow stored,
        CancellationToken cancellationToken)
    {
        var ftsOutcome = await FtsIndex.WriteRowAsync(conn, tx, schema.Name, stored.Rowid, prepared.Id, prepared.SearchText, freshInsert: true, cancellationToken).ConfigureAwait(false);
        return MapWriteFailure(ftsOutcome) is { } ftsFailed ? ftsFailed : stored.Document;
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

    private async ValueTask<WriteDocumentOutcome> UpdateInTransactionAsync(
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

        var existingOutcome = await FetchExistingAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return existingOutcome switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            ExistingRow existing => await ExecuteUpdateWithExistingAsync(conn, tx, schema, payload, partial, existing, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdateWithExistingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        JsonElement payload,
        bool partial,
        ExistingRow existing,
        CancellationToken cancellationToken)
    {
        if (CheckPayloadText(payload) is { } badText)
        {
            return badText;
        }

        var preparedOutcome = DocumentCodec.PrepareForWrite(schema, existing.Document.Id, payload, partial, existing.Document.Data, timeProvider);
        return preparedOutcome switch
        {
            DocumentValidationError invalid => new EngineValidationFailure(invalid.Message),
            PreparedDocument prepared when CheckTypedText(schema, payload, partial, prepared) is { } nul => nul,
            PreparedDocument prepared => await ExecuteUpdatePreparedAsync(conn, tx, schema, prepared, existing, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<WriteDocumentOutcome> ExecuteUpdatePreparedAsync(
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

        var sql = $"UPDATE {table} SET {string.Join(", ", sets)} WHERE id = @id RETURNING {DocumentCodec.BuildReturningColumns(schema)};";
        var updated = await SqliteAdapter.ReturningAsync(conn, tx, sql, parameters, reader => DocumentCodec.ReadRow(schema, reader), cancellationToken).ConfigureAwait(false);
        if (updated is not IReadOnlyList<StoredDocument> { Count: > 0 } rows)
        {
            return updated switch
            {
                IReadOnlyList<StoredDocument> => new StorageFailure("Document update did not return the stored row."),
                SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }

        var ftsOutcome = await FtsIndex.WriteRowAsync(conn, tx, schema.Name, existing.Rowid, prepared.Id, prepared.SearchText, freshInsert: false, cancellationToken).ConfigureAwait(false);
        if (MapWriteFailure(ftsOutcome) is { } ftsFailed)
        {
            return ftsFailed;
        }

        if (released.Row is { Groups.Count: > 0 } previous)
        {
            var reinstated = await OpLogApplier.ReinstateReleasedAsync(conn, tx, schema, previous, prepared.Id, now, cancellationToken).ConfigureAwait(false);
            WriteDocumentOutcome settled = reinstated switch
            {
                StorageFailure reinstateFailure => reinstateFailure,
                RowsReinstated { Count: > 0 } => await ReadWrittenAsync(conn, tx, schema, prepared.Id, cancellationToken).ConfigureAwait(false),
                RowsReinstated => rows[0],
            };
            return settled;
        }

        return rows[0];
    }

    private static async ValueTask<WriteDocumentOutcome> ReadWrittenAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string id,
        CancellationToken cancellationToken)
    {
        var fetched = await FetchExistingAsync(conn, tx, schema, id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            ExistingRow row => row.Document,
            DocumentNotFound nf => nf,
            StorageFailure f => f,
        };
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
            SqliteBusy b => StorageFailure.Busy(b.Detail),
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
                SqliteBusy b => StorageFailure.Busy(b.Detail),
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

        return await ReadDeletedRefsAsync(conn, tx, schema, liveRowid, cancellationToken).ConfigureAwait(false) switch
        {
            DeletedRefs refs => await RemoveRowAsync(conn, tx, schemas, schema, id, liveRowid, deleteHlc, released, refs, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private async ValueTask<DeleteDocumentOutcome> RemoveRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        string id,
        long liveRowid,
        long deleteHlc,
        UniqueCapture released,
        DeletedRefs refs,
        CancellationToken cancellationToken)
    {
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

        return new DocumentDeleted(schema.Name, id) { Refs = refs.Values };
    }

    private static async ValueTask<DeletedRefsOutcome> ReadDeletedRefsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        long rowid,
        CancellationToken cancellationToken)
    {
        var refFields = schema.Fields.Where(static f => f.Type == FieldType.Ref).ToArray();
        if (refFields.Length == 0)
        {
            return new DeletedRefs(null);
        }

        var columns = string.Join(", ", refFields.Select(static f => Identifiers.Quote(Identifiers.FieldColumn(f.Name))));
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {columns} FROM {table} WHERE rowid = @rowid;",
            [("@rowid", rowid)],
            reader => ReadRefValues(reader, refFields),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<Dictionary<string, string>> found => new DeletedRefs(found.Count > 0 ? found[0] : null),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static Dictionary<string, string> ReadRefValues(SqliteDataReader reader, FieldDefinition[] refFields)
    {
        var values = new Dictionary<string, string>(refFields.Length, StringComparer.Ordinal);
        for (var i = 0; i < refFields.Length; i++)
        {
            if (!reader.IsDBNull(i))
            {
                values[refFields[i].Name] = reader.GetString(i);
            }
        }

        return values;
    }

    private static DeleteDocumentOutcome? MapDeleteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static WriteDocumentOutcome? MapWriteFailure(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
