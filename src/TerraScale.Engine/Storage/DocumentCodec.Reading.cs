using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal sealed record ProjectedSelectPlan(
    CollectionMode Mode,
    IReadOnlyList<FieldDefinition> TypedFields,
    bool IncludeExtra,
    HashSet<string>? ExtraWhitelist,
    bool NeedsPostSelectFilter)
{
    public string? SingleExtra { get; } = ExtraWhitelist is { Count: 1 } names ? names.First() : null;
    public int SelectColumnCount => Mode == CollectionMode.Schemaless
        ? 4
        : 3 + TypedFields.Count + (IncludeExtra ? 1 : 0);
}

internal static partial class DocumentCodec
{
    private static CompiledFieldReadSpec[] ProjectReadSpecs(CompiledCollection compiled, IReadOnlyList<FieldDefinition> fields)
    {
        var specs = new CompiledFieldReadSpec[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            var index = compiled.FieldIndexMap[fields[i].Name];
            ref readonly var source = ref compiled.FieldReadSpecs[index];
            var needsNewPrefix = index != i && (index == 0 || i == 0);
            specs[i] = needsNewPrefix
                ? new CompiledFieldReadSpec(source.Type, source.Required, source.EncodedName,
                    CompiledCollection.BuildKeyPrefixUtf8(source.EncodedName.EncodedUtf8Bytes, i == 0))
                : source;
        }

        return specs;
    }

    public static StoredDocument ReadRow(CollectionDefinition schema, SqliteDataReader reader) =>
        ReadRow(schema, reader, null);

    public static StoredDocument ReadRow(CollectionDefinition schema, SqliteDataReader reader, sqlite3? db)
    {
        var id = reader.GetString(0);
        var createdAt = QueryCompiler.ParseTimestamp(reader.GetString(1));
        var updatedAt = QueryCompiler.ParseTimestamp(reader.GetString(2));
        return ReadRowAfterTimestamps(schema, reader, id, createdAt, updatedAt, db);
    }

    public static StoredDocument ReadRowAfterTimestamps(
        CollectionDefinition schema,
        SqliteDataReader reader,
        string id,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt) =>
        ReadRowAfterTimestamps(schema, reader, id, createdAt, updatedAt, null);

    public static StoredDocument ReadRowAfterTimestamps(
        CollectionDefinition schema,
        SqliteDataReader reader,
        string id,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        sqlite3? db)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            var rawBytes = reader.GetFieldValue<byte[]>(3);
            var decodedBytes = DecodeSpanIfEncoded(rawBytes, db, out _);
            if (IsEmptyJsonObject(decodedBytes))
            {
                return new StoredDocument(id, createdAt, updatedAt, new Dictionary<string, JsonElement>(0, StringComparer.Ordinal));
            }

            var schemalessData = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            MergeJsonObjectUtf8(decodedBytes, schemalessData, overwrite: true);
            return new StoredDocument(id, createdAt, updatedAt, schemalessData);
        }

        var data = ReadTypedFields(schema.Fields, reader, colOffset: 3, db);

        if (schema.Mode == CollectionMode.Hybrid)
        {
            var extraBytes = reader.GetFieldValue<byte[]>(3 + schema.Fields.Count);
            var decodedExtra = DecodeSpanIfEncoded(extraBytes, db, out _);
            if (!IsEmptyJsonObject(decodedExtra))
            {
                MergeJsonObjectUtf8(decodedExtra, data, overwrite: false);
            }
        }

        return new StoredDocument(id, createdAt, updatedAt, data);
    }

    private static Dictionary<string, JsonElement> ReadTypedFields(
        IReadOnlyList<FieldDefinition> fields,
        SqliteDataReader reader,
        int colOffset,
        sqlite3? db)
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
                if (reader.IsDBNull(ordinal))
                {
                    data[field.Name] = EngineJson.NullElement;
                    continue;
                }

                if (field.Type == FieldType.Bool)
                {
                    data[field.Name] = reader.GetInt64(ordinal) != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
                    continue;
                }

                if (field.Type == FieldType.Json)
                {
                    var rawVal = reader.GetValue(ordinal);
                    if (rawVal is byte[] blob)
                    {
                        data[field.Name] = ParseOrStringUtf8(DecodeSpanIfEncoded(blob, db, out _));
                    }
                    else
                    {
                        data[field.Name] = ParseOrString(rawVal as string ?? string.Empty);
                    }
                    continue;
                }

                if (writer is null)
                {
                    buffer = EngineJson.AcquireBuffer();
                    writer = new Utf8JsonWriter(buffer);
                    writer.WriteStartArray();
                    pendingFields = ArrayPool<int>.Shared.Rent(count - i);
                }

                pendingFields![pendingCount++] = i;
                switch (field.Type)
                {
                    case FieldType.Text:
                    case FieldType.DateTime:
                    case FieldType.Ref:
                        writer.WriteStringValue(reader.GetString(ordinal));
                        break;
                    case FieldType.Whole:
                        writer.WriteNumberValue(reader.GetInt64(ordinal));
                        break;
                    case FieldType.Real:
                        writer.WriteNumberValue(reader.GetDouble(ordinal));
                        break;
                    default:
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
                    data[fields[pendingFields[idx++]].Name] = element;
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

    public static string BuildSelectColumns(CollectionDefinition schema, string alias) =>
        BuildColumns(schema, $"{alias}.");

    public static string BuildReturningColumns(CollectionDefinition schema) =>
        BuildColumns(schema, string.Empty);

    private static string BuildColumns(CollectionDefinition schema, string prefix)
    {
        var sb = new StringBuilder();
        sb.Append(prefix).Append("id, ").Append(prefix).Append("_created_at, ").Append(prefix).Append("_updated_at");
        if (schema.Mode == CollectionMode.Schemaless)
        {
            sb.Append(", ").Append(prefix).Append("_data");
            return sb.ToString();
        }
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            sb.Append(", ").Append(prefix).Append(Identifiers.Quote(Identifiers.FieldColumn(schema.Fields[i].Name)));
        }
        if (schema.Mode == CollectionMode.Hybrid)
        {
            sb.Append(", ").Append(prefix).Append("_extra");
        }
        return sb.ToString();
    }

    public static long DeclaredFieldBytes(CollectionDefinition schema)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return 0;
        }

        var total = 0L;
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            total += Encoding.UTF8.GetByteCount(schema.Fields[i].Name) + QueryLimits.IncludedFieldChargeBytes;
        }

        return total;
    }

    public static string BuildStoredSizeExpression(CollectionDefinition schema, string alias)
    {
        var sb = new StringBuilder();
        sb.Append("octet_length(").Append(alias).Append(".id)");
        if (schema.Mode == CollectionMode.Schemaless)
        {
            sb.Append(" + IFNULL(octet_length(").Append(alias).Append("._data), 0)");
            return sb.ToString();
        }
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            sb.Append(" + IFNULL(octet_length(").Append(alias).Append('.').Append(Identifiers.Quote(Identifiers.FieldColumn(schema.Fields[i].Name))).Append("), 0)");
        }
        if (schema.Mode == CollectionMode.Hybrid)
        {
            sb.Append(" + IFNULL(octet_length(").Append(alias).Append("._extra), 0)");
        }
        return sb.ToString();
    }

    public static string BuildProjectedSelectColumns(ProjectedSelectPlan plan, string alias)
    {
        var sb = new StringBuilder();
        sb.Append(alias).Append(".id, ").Append(alias).Append("._created_at, ").Append(alias).Append("._updated_at");
        if (plan.Mode == CollectionMode.Schemaless)
        {
            if (plan.ExtraWhitelist is { Count: > 0 }) { sb.Append(", ").Append(alias).Append("._data"); }
            else { sb.Append(", NULL"); }
            return sb.ToString();
        }

        for (var i = 0; i < plan.TypedFields.Count; i++)
        {
            sb.Append(", ").Append(alias).Append('.').Append(Identifiers.Quote(Identifiers.FieldColumn(plan.TypedFields[i].Name)));
        }
        if (plan.IncludeExtra)
        {
            sb.Append(", ").Append(alias).Append("._extra");
        }
        return sb.ToString();
    }

    public static int SelectColumnCount(CollectionDefinition schema) =>
        schema.Mode switch
        {
            CollectionMode.Schemaless => 4,
            CollectionMode.Schema => 3 + schema.Fields.Count,
            CollectionMode.Hybrid => 4 + schema.Fields.Count,
            _ => 3 + schema.Fields.Count,
        };

    public static StoredDocument ApplySelect(StoredDocument doc, HashSet<string> allowed)
    {
        if (doc.Data is IncludedDataDictionary included)
        {
            return doc with { Data = included.Select(allowed) };
        }

        var filtered = new Dictionary<string, JsonElement>(Math.Min(doc.Data.Count, allowed.Count), StringComparer.Ordinal);
        foreach (var kvp in doc.Data)
        {
            if (allowed.Contains(kvp.Key))
            {
                filtered[kvp.Key] = kvp.Value;
            }
        }
        return doc with { Data = filtered };
    }

    internal static bool IsEmptyJsonObject(ReadOnlySpan<byte> utf8) =>
        utf8.Length == 0 || (utf8.Length == 2 && utf8[0] == (byte)'{' && utf8[1] == (byte)'}');

    internal static void MergeJsonObjectUtf8(ReadOnlySpan<byte> utf8, Dictionary<string, JsonElement> target, bool overwrite)
    {
        try
        {
            var root = EngineJson.ParseStandalone(utf8);
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (overwrite)
                {
                    target[prop.Name] = EngineJson.NormalizeDetached(prop.Value);
                }
                else if (!target.ContainsKey(prop.Name))
                {
                    target[prop.Name] = EngineJson.NormalizeDetached(prop.Value);
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    internal static void MergeSelectedJsonObjectUtf8(
        ReadOnlySpan<byte> utf8,
        Dictionary<string, JsonElement> target,
        HashSet<string> allowed,
        bool overwrite)
    {
        if (IsEmptyJsonObject(utf8) || allowed.Count == 0)
        {
            return;
        }

        try
        {
            var jsonReader = new Utf8JsonReader(utf8);
            if (!jsonReader.Read() || jsonReader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }

            var remaining = allowed.Count;
            while (jsonReader.Read())
            {
                if (jsonReader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (jsonReader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var name = jsonReader.GetString();
                if (!jsonReader.Read())
                {
                    break;
                }

                if (name is not null && allowed.Contains(name))
                {
                    if (overwrite || !target.ContainsKey(name))
                    {
                        target[name] = EngineJson.NormalizeDetached(JsonElement.ParseValue(ref jsonReader));
                    }
                    else
                    {
                        jsonReader.Skip();
                    }

                    if (--remaining == 0)
                    {
                        break;
                    }
                }
                else
                {
                    jsonReader.Skip();
                }
            }
        }
        catch (JsonException)
        {
        }
    }
}
