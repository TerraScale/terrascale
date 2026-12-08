using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class DocumentCodec
{
    private const int BatchFlushByteThreshold = 65536;

    private readonly record struct PendingBatchScalar(int RowIndex, string FieldName);

    public static StoredDocument ReadRowRaw(CollectionDefinition schema, sqlite3_stmt stmt)
    {
        var id = raw.sqlite3_column_text(stmt, 0).utf8_to_string();
        var createdAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 1));
        var updatedAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 2));

        if (schema.Mode == CollectionMode.Schemaless)
        {
            var dataSpan = raw.sqlite3_column_blob(stmt, 3);
            if (IsEmptyJsonObject(dataSpan))
            {
                return new StoredDocument(id, createdAt, updatedAt, new Dictionary<string, JsonElement>(0, StringComparer.Ordinal));
            }

            var schemalessData = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            MergeJsonObjectUtf8(dataSpan, schemalessData, overwrite: true);
            return new StoredDocument(id, createdAt, updatedAt, schemalessData);
        }

        var data = ReadTypedFieldsRaw(schema.Fields, stmt, colOffset: 3);

        if (schema.Mode == CollectionMode.Hybrid)
        {
            var extraSpan = raw.sqlite3_column_blob(stmt, 3 + schema.Fields.Count);
            if (!IsEmptyJsonObject(extraSpan))
            {
                MergeJsonObjectUtf8(extraSpan, data, overwrite: false);
            }
        }

        return new StoredDocument(id, createdAt, updatedAt, data);
    }

    public static StoredDocument ReadProjectedRowRaw(ProjectedSelectPlan plan, sqlite3_stmt stmt)
    {
        var id = raw.sqlite3_column_text(stmt, 0).utf8_to_string();
        var createdAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 1));
        var updatedAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 2));

        if (plan.Mode == CollectionMode.Schemaless)
        {
            var dataSpan = raw.sqlite3_column_blob(stmt, 3);
            if (IsEmptyJsonObject(dataSpan) || plan.ExtraWhitelist is null || plan.ExtraWhitelist.Count == 0)
            {
                return new StoredDocument(id, createdAt, updatedAt, new Dictionary<string, JsonElement>(0, StringComparer.Ordinal));
            }

            var schemalessData = new Dictionary<string, JsonElement>(plan.ExtraWhitelist.Count, StringComparer.Ordinal);
            MergeSelectedJsonObjectUtf8(dataSpan, schemalessData, plan.ExtraWhitelist, overwrite: true);
            return new StoredDocument(id, createdAt, updatedAt, schemalessData);
        }

        var data = plan.TypedFields.Count == 0
            ? new Dictionary<string, JsonElement>(plan.ExtraWhitelist?.Count ?? 0, StringComparer.Ordinal)
            : ReadTypedFieldsRaw(plan.TypedFields, stmt, colOffset: 3);

        if (plan.IncludeExtra && plan.ExtraWhitelist is { Count: > 0 } whitelist)
        {
            var extraSpan = raw.sqlite3_column_blob(stmt, 3 + plan.TypedFields.Count);
            if (!IsEmptyJsonObject(extraSpan))
            {
                MergeSelectedJsonObjectUtf8(extraSpan, data, whitelist, overwrite: false);
            }
        }

        return new StoredDocument(id, createdAt, updatedAt, data);
    }

    public static int ReadRowsBatchRaw(
        CollectionDefinition schema,
        ProjectedSelectPlan? plan,
        sqlite3_stmt stmt,
        int capacityHint,
        int captureKeysAtCount,
        int keyOrdinal,
        int keyCount,
        int? totalOrdinal,
        out List<StoredDocument> docs,
        out object?[]? lastKeys,
        out long total)
    {
        lastKeys = null;
        total = -1;

        var mode = plan?.Mode ?? schema.Mode;
        docs = new List<StoredDocument>(Math.Min(capacityHint, 128));

        if (mode == CollectionMode.Schemaless)
        {
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0)
                {
                    total = raw.sqlite3_column_int64(stmt, to);
                }

                var doc = plan is not null ? ReadProjectedRowRaw(plan, stmt) : ReadRowRaw(schema, stmt);
                docs.Add(doc);
                if (keyCount > 0 && docs.Count == captureKeysAtCount)
                {
                    lastKeys = ReadKeyArrayRaw(stmt, keyOrdinal, keyCount);
                }
            }

            return rc;
        }

        var fields = plan is not null ? plan.TypedFields : schema.Fields;
        var includeExtra = plan is not null ? plan.IncludeExtra : mode == CollectionMode.Hybrid;
        var extraWhitelist = plan?.ExtraWhitelist;
        var extraOrdinal = 3 + fields.Count;
        var fieldCount = fields.Count;

        if (fieldCount == 0 && !includeExtra)
        {
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0)
                {
                    total = raw.sqlite3_column_int64(stmt, to);
                }

                var doc = new StoredDocument(
                    raw.sqlite3_column_text(stmt, 0).utf8_to_string(),
                    QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 1)),
                    QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 2)),
                    new Dictionary<string, JsonElement>(0, StringComparer.Ordinal));
                docs.Add(doc);
                if (keyCount > 0 && docs.Count == captureKeysAtCount)
                {
                    lastKeys = ReadKeyArrayRaw(stmt, keyOrdinal, keyCount);
                }
            }

            return rc;
        }

        var rowMaps = new List<Dictionary<string, JsonElement>>(Math.Min(capacityHint, 128));
        var pending = new List<PendingBatchScalar>(Math.Min(capacityHint, 128) * Math.Max(fieldCount, 1));
        ArrayBufferWriter<byte>? buffer = null;
        Utf8JsonWriter? writer = null;

        try
        {
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (totalOrdinal is { } to && docs.Count == 0)
                {
                    total = raw.sqlite3_column_int64(stmt, to);
                }

                var rowIndex = docs.Count;
                var id = raw.sqlite3_column_text(stmt, 0).utf8_to_string();
                var createdAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 1));
                var updatedAt = QueryCompiler.ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 2));
                var data = new Dictionary<string, JsonElement>(fieldCount + (includeExtra ? 2 : 0), StringComparer.Ordinal);

                for (var i = 0; i < fieldCount; i++)
                {
                    var field = fields[i];
                    var ordinal = 3 + i;
                    var fType = field.Type;
                    if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
                    {
                        var span = raw.sqlite3_column_blob(stmt, ordinal);
                        if (span.IsEmpty && raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
                        {
                            data[field.Name] = EngineJson.NullElement;
                            continue;
                        }

                        if (writer is null)
                        {
                            buffer = EngineJson.AcquireBuffer();
                            writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
                            writer.WriteStartArray();
                        }

                        pending.Add(new PendingBatchScalar(rowIndex, field.Name));
                        if (fType == FieldType.Json)
                        {
                            DocumentEngine.WriteRawJsonOrString(writer, span);
                        }
                        else
                        {
                            writer.WriteStringValue(span);
                        }
                        continue;
                    }

                    if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
                    {
                        data[field.Name] = EngineJson.NullElement;
                        continue;
                    }

                    if (fType == FieldType.Bool)
                    {
                        data[field.Name] = raw.sqlite3_column_int64(stmt, ordinal) != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
                        continue;
                    }

                    if (writer is null)
                    {
                        buffer = EngineJson.AcquireBuffer();
                        writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
                        writer.WriteStartArray();
                    }

                    pending.Add(new PendingBatchScalar(rowIndex, field.Name));
                    if (fType == FieldType.Whole)
                    {
                        writer.WriteNumberValue(raw.sqlite3_column_int64(stmt, ordinal));
                    }
                    else if (fType == FieldType.Real)
                    {
                        writer.WriteNumberValue(raw.sqlite3_column_double(stmt, ordinal));
                    }
                    else
                    {
                        throw new UnreachableException();
                    }
                }

                if (includeExtra)
                {
                    var extraSpan = raw.sqlite3_column_blob(stmt, extraOrdinal);
                    if (!IsEmptyJsonObject(extraSpan))
                    {
                        if (extraWhitelist is not null)
                        {
                            MergeSelectedJsonObjectUtf8(extraSpan, data, extraWhitelist, overwrite: false);
                        }
                        else
                        {
                            MergeJsonObjectUtf8(extraSpan, data, overwrite: false);
                        }
                    }
                }

                rowMaps.Add(data);
                docs.Add(new StoredDocument(id, createdAt, updatedAt, data));

                if (keyCount > 0 && docs.Count == captureKeysAtCount)
                {
                    lastKeys = ReadKeyArrayRaw(stmt, keyOrdinal, keyCount);
                }

                if (writer is not null && buffer is not null && buffer.WrittenCount >= BatchFlushByteThreshold)
                {
                    FlushPendingBatchScalarsReuse(writer, buffer, rowMaps, pending, reopen: true);
                }
            }

            if (writer is not null && buffer is not null && pending.Count > 0)
            {
                FlushPendingBatchScalarsReuse(writer, buffer, rowMaps, pending, reopen: false);
            }

            return rc;
        }
        finally
        {
            writer?.Dispose();
            if (buffer is not null)
            {
                EngineJson.ReleaseBuffer(buffer);
            }
        }
    }

    private static Dictionary<string, JsonElement> ReadTypedFieldsRaw(
        IReadOnlyList<FieldDefinition> fields,
        sqlite3_stmt stmt,
        int colOffset)
    {
        var count = fields.Count;
        var data = new Dictionary<string, JsonElement>(count, StringComparer.Ordinal);
        if (count == 0)
        {
            return data;
        }

        ArrayBufferWriter<byte>? buffer = null;
        Utf8JsonWriter? writer = null;
        int[]? pendingFields = null;
        var pendingCount = 0;

        try
        {
            for (var i = 0; i < count; i++)
            {
                var field = fields[i];
                var ordinal = colOffset + i;
                var fType = field.Type;
                if (fType is FieldType.Text or FieldType.DateTime or FieldType.Ref or FieldType.Json)
                {
                    var span = raw.sqlite3_column_blob(stmt, ordinal);
                    if (span.IsEmpty && raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
                    {
                        data[field.Name] = EngineJson.NullElement;
                        continue;
                    }

                    if (writer is null)
                    {
                        buffer = EngineJson.AcquireBuffer();
                        writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
                        writer.WriteStartArray();
                        pendingFields = ArrayPool<int>.Shared.Rent(count - i);
                    }

                    pendingFields![pendingCount++] = i;
                    if (fType == FieldType.Json)
                    {
                        DocumentEngine.WriteRawJsonOrString(writer, span);
                    }
                    else
                    {
                        writer.WriteStringValue(span);
                    }
                    continue;
                }

                if (raw.sqlite3_column_type(stmt, ordinal) == raw.SQLITE_NULL)
                {
                    data[field.Name] = EngineJson.NullElement;
                    continue;
                }

                if (fType == FieldType.Bool)
                {
                    data[field.Name] = raw.sqlite3_column_int64(stmt, ordinal) != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
                    continue;
                }

                if (writer is null)
                {
                    buffer = EngineJson.AcquireBuffer();
                    writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
                    writer.WriteStartArray();
                    pendingFields = ArrayPool<int>.Shared.Rent(count - i);
                }

                pendingFields![pendingCount++] = i;
                if (fType == FieldType.Whole)
                {
                    writer.WriteNumberValue(raw.sqlite3_column_int64(stmt, ordinal));
                }
                else if (fType == FieldType.Real)
                {
                    writer.WriteNumberValue(raw.sqlite3_column_double(stmt, ordinal));
                }
                else
                {
                    throw new UnreachableException();
                }
            }

            if (writer is not null && buffer is not null && pendingFields is not null)
            {
                writer.WriteEndArray();
                writer.Dispose();
                writer = null;

                var root = EngineJson.ParseStandalone(buffer.WrittenSpan);
                var idx = 0;
                foreach (var element in root.EnumerateArray())
                {
                    data[fields[pendingFields[idx++]].Name] = EngineJson.NormalizeDetached(element);
                }
            }
        }
        finally
        {
            writer?.Dispose();
            if (pendingFields is not null)
            {
                ArrayPool<int>.Shared.Return(pendingFields);
            }
            if (buffer is not null)
            {
                EngineJson.ReleaseBuffer(buffer);
            }
        }

        return data;
    }

    private static void FlushPendingBatchScalarsReuse(
        Utf8JsonWriter writer,
        ArrayBufferWriter<byte> buffer,
        List<Dictionary<string, JsonElement>> rowMaps,
        List<PendingBatchScalar> pending,
        bool reopen)
    {
        writer.WriteEndArray();
        writer.Flush();

        var root = EngineJson.ParseStandalone(buffer.WrittenSpan);
        var idx = 0;
        foreach (var element in root.EnumerateArray())
        {
            var item = pending[idx++];
            rowMaps[item.RowIndex][item.FieldName] = EngineJson.NormalizeDetached(element);
        }

        pending.Clear();
        buffer.ResetWrittenCount();
        if (reopen)
        {
            writer.Reset(buffer);
            writer.WriteStartArray();
        }
    }

    private static object?[] ReadKeyArrayRaw(sqlite3_stmt stmt, int start, int count)
    {
        var keys = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var col = start + i;
            keys[i] = raw.sqlite3_column_type(stmt, col) switch
            {
                raw.SQLITE_NULL => null,
                raw.SQLITE_INTEGER => raw.sqlite3_column_int64(stmt, col),
                raw.SQLITE_FLOAT => raw.sqlite3_column_double(stmt, col),
                raw.SQLITE_TEXT => raw.sqlite3_column_text(stmt, col).utf8_to_string(),
                raw.SQLITE_BLOB => raw.sqlite3_column_blob(stmt, col).ToArray(),
                _ => null,
            };
        }
        return keys;
    }
}
