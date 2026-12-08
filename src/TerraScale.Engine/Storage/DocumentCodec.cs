using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct DocumentValidationError(string Message);

public readonly record struct PreparedDocument(
    string Id,
    IReadOnlyDictionary<string, object?> Columns,
    string ExtraJson,
    string FullDataJson,
    string SearchText);

public readonly union PrepareDocumentOutcome(PreparedDocument, DocumentValidationError);

internal static class DocumentCodec
{
    public const string UnsetKey = "$unset";

    public static PrepareDocumentOutcome PrepareForWrite(
        CollectionDefinition schema,
        string? explicitId,
        JsonElement input,
        bool isPartialUpdate,
        IReadOnlyDictionary<string, JsonElement>? existingData) =>
        PrepareForWrite(schema, explicitId, input, isPartialUpdate, existingData, null);

    public static PrepareDocumentOutcome PrepareForWrite(
        CollectionDefinition schema,
        string? explicitId,
        JsonElement input,
        bool isPartialUpdate,
        IReadOnlyDictionary<string, JsonElement>? existingData,
        TimeProvider? timeProvider)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return new DocumentValidationError("Document payload must be a JSON object.");
        }
        if (!AllNumbersFinite(input, 0))
        {
            return new DocumentValidationError("Document payload contains a non-finite number.");
        }

        var source = input.Clone();
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (isPartialUpdate && existingData is not null)
        {
            foreach (var kvp in existingData)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        string? payloadId = null;
        List<string>? unset = null;
        foreach (var prop in source.EnumerateObject())
        {
            if (prop.Name == "id")
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    payloadId = prop.Value.GetString();
                }
                else if (prop.Value.ValueKind != JsonValueKind.Null)
                {
                    return new DocumentValidationError("Document field 'id' must be a string.");
                }
                continue;
            }
            if (prop.Name is "createdAt" or "updatedAt")
            {
                continue;
            }
            if (isPartialUpdate && prop.Name == UnsetKey)
            {
                var unsetOutcome = ReadUnset(prop.Value);
                if (unsetOutcome.Error is { } unsetError)
                {
                    return unsetError;
                }

                unset = unsetOutcome.Keys;
                continue;
            }
            merged[prop.Name] = prop.Value;
        }

        if (unset is not null && ApplyUnset(schema, merged, unset) is { } unsetFailure)
        {
            return unsetFailure;
        }

        var id = explicitId ?? payloadId ?? (timeProvider is null ? Ulid.NewUlid() : Ulid.NewUlid(timeProvider.GetUtcNow())).ToString();
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new DocumentValidationError("Document id must match ^[a-zA-Z0-9_-]{1,128}$.");
        }

        if (schema.Mode == CollectionMode.Schemaless)
        {
            var fullJson = EngineJson.SerializeObject(merged);
            return new PreparedDocument(id, new Dictionary<string, object?>(StringComparer.Ordinal), "{}", fullJson, ComputeSearchText(schema, merged));
        }

        var fieldMap = new Dictionary<string, FieldDefinition>(schema.Fields.Count, StringComparer.Ordinal);
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            fieldMap[schema.Fields[i].Name] = schema.Fields[i];
        }

        var columns = new Dictionary<string, object?>(schema.Fields.Count, StringComparer.Ordinal);
        var extras = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var kvp in merged)
        {
            if (fieldMap.TryGetValue(kvp.Key, out var fieldDef))
            {
                var coerced = CoerceField(fieldDef, kvp.Value);
                var error = coerced switch
                {
                    CoercedValue ok => AssignColumn(columns, fieldDef.Name, ok.Value),
                    DocumentValidationError err => (DocumentValidationError?)err,
                };
                if (error is { } failed)
                {
                    return failed;
                }
            }
            else if (schema.Mode == CollectionMode.Schema)
            {
                return new DocumentValidationError($"Unknown field '{kvp.Key}' on strict Schema collection '{schema.Name}'.");
            }
            else
            {
                extras[kvp.Key] = kvp.Value;
            }
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var f = schema.Fields[i];
            if (!columns.TryGetValue(f.Name, out var existingVal))
            {
                if (f.DefaultValue is not null)
                {
                    var defaultOutcome = SchemaCompiler.CoerceDefault(f);
                    var defaultError = defaultOutcome switch
                    {
                        DefaultLiteral literal => AssignColumn(columns, f.Name, literal.Value),
                        SchemaValidationError err => new DocumentValidationError(err.Message),
                    };
                    if (defaultError is { } failedDefault)
                    {
                        return failedDefault;
                    }
                }
                else if (f.Required)
                {
                    return new DocumentValidationError($"Required field '{f.Name}' is missing.");
                }
                else
                {
                    columns[f.Name] = null;
                }
            }
            else if (f.Required && existingVal is null)
            {
                return new DocumentValidationError($"Required field '{f.Name}' cannot be null.");
            }
        }

        var extraJson = EngineJson.SerializeObject(extras);
        return new PreparedDocument(id, columns, extraJson, "{}", ComputeSearchText(schema, merged));
    }

    public static StoredDocument ReadRow(CollectionDefinition schema, SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var createdAt = QueryCompiler.ParseTimestamp(reader.GetString(1));
        var updatedAt = QueryCompiler.ParseTimestamp(reader.GetString(2));
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        if (schema.Mode == CollectionMode.Schemaless)
        {
            var raw = reader.GetString(3);
            MergeJsonObject(raw, data, overwrite: true);
            return new StoredDocument(id, createdAt, updatedAt, data);
        }

        var colOffset = 3;
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            var ordinal = colOffset + i;
            if (reader.IsDBNull(ordinal))
            {
                data[field.Name] = EngineJson.Null;
                continue;
            }

            data[field.Name] = field.Type switch
            {
                FieldType.Text or FieldType.DateTime or FieldType.Ref => EngineJson.ToElement(reader.GetString(ordinal)),
                FieldType.Whole => EngineJson.ToElement(reader.GetInt64(ordinal)),
                FieldType.Real => EngineJson.ToElement(reader.GetDouble(ordinal)),
                FieldType.Bool => EngineJson.ToElement(reader.GetInt64(ordinal) != 0),
                FieldType.Json => ParseOrString(reader.GetString(ordinal)),
                _ => throw new UnreachableException(),
            };
        }

        if (schema.Mode == CollectionMode.Hybrid)
        {
            var extraRaw = reader.GetString(colOffset + schema.Fields.Count);
            MergeJsonObject(extraRaw, data, overwrite: false);
        }

        return new StoredDocument(id, createdAt, updatedAt, data);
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

    public static int SelectColumnCount(CollectionDefinition schema) =>
        schema.Mode switch
        {
            CollectionMode.Schemaless => 4,
            CollectionMode.Schema => 3 + schema.Fields.Count,
            CollectionMode.Hybrid => 4 + schema.Fields.Count,
            _ => 3 + schema.Fields.Count,
        };

    public static StoredDocument ApplySelect(StoredDocument doc, IReadOnlyList<string>? select)
    {
        if (select is null || select.Count == 0)
        {
            return doc;
        }
        var allowed = new HashSet<string>(select, StringComparer.Ordinal);
        if (doc.Data is IncludedDataDictionary included)
        {
            return doc with { Data = included.Select(allowed) };
        }

        var filtered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var kvp in doc.Data)
        {
            if (allowed.Contains(kvp.Key))
            {
                filtered[kvp.Key] = kvp.Value;
            }
        }
        return doc with { Data = filtered };
    }

    private readonly record struct CoercedValue(object? Value);

    private readonly union CoerceOutcome(CoercedValue, DocumentValidationError);

    private const int MaxFiniteScanDepth = 64;

    public static bool AllNumbersFinite(JsonElement element, int depth)
    {
        if (depth > MaxFiniteScanDepth)
        {
            return true;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt64(out _) || element.TryGetDouble(out var real) && double.IsFinite(real);
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (!AllNumbersFinite(property.Value, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (!AllNumbersFinite(item, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            default:
                return true;
        }
    }

    private static CoerceOutcome CoerceField(FieldDefinition field, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return field.Required
                ? new DocumentValidationError($"Required field '{field.Name}' cannot be null.")
                : new CoercedValue(null);
        }

        CoerceOutcome coerced = field.Type switch
        {
            FieldType.Text or FieldType.Ref => value.ValueKind == JsonValueKind.String
                ? new CoercedValue(value.GetString())
                : new DocumentValidationError($"Field '{field.Name}' must be a string."),
            FieldType.Whole => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var i)
                ? new CoercedValue(i)
                : new DocumentValidationError($"Field '{field.Name}' must be an integer."),
            FieldType.Real => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var real) && double.IsFinite(real)
                ? new CoercedValue(real)
                : new DocumentValidationError($"Field '{field.Name}' must be a finite number."),
            FieldType.Bool => value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? new CoercedValue(value.GetBoolean() ? 1L : 0L)
                : new DocumentValidationError($"Field '{field.Name}' must be a boolean."),
            FieldType.DateTime => value.ValueKind == JsonValueKind.String &&
                                  DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? new CoercedValue(QueryCompiler.FormatTimestamp(dt))
                : new DocumentValidationError($"Field '{field.Name}' must be an ISO-8601 date-time string."),
            FieldType.Json => new CoercedValue(value.GetRawText()),
            _ => throw new UnreachableException(),
        };

        return coerced switch
        {
            DocumentValidationError err => err,
            CoercedValue ok => SchemaCompiler.CheckConstraints(field, ok.Value) is { } violation
                ? new DocumentValidationError(violation)
                : ok,
        };
    }

    private static DocumentValidationError? AssignColumn(Dictionary<string, object?> columns, string name, object? value)
    {
        columns[name] = value;
        return null;
    }

    private static int MergeJsonObject(string json, Dictionary<string, JsonElement> target, bool overwrite)
    {
        var parsed = EngineJson.ParseElement(json);
        return parsed switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.Object => CopyObject(element, target, overwrite),
            JsonElement => 0,
            JsonParseFailed => 0,
        };
    }

    private static int CopyObject(JsonElement element, Dictionary<string, JsonElement> target, bool overwrite)
    {
        var copied = 0;
        foreach (var prop in element.EnumerateObject())
        {
            if (overwrite)
            {
                target[prop.Name] = prop.Value.Clone();
                copied++;
            }
            else if (target.TryAdd(prop.Name, prop.Value.Clone()))
            {
                copied++;
            }
        }
        return copied;
    }

    private static JsonElement ParseOrString(string raw)
    {
        var parsed = EngineJson.ParseElement(raw);
        return parsed switch
        {
            JsonElement elem => elem,
            JsonParseFailed => EngineJson.ToElement(raw),
        };
    }

    public static string ComputeSearchText(CollectionDefinition schema, IReadOnlyDictionary<string, JsonElement> data)
    {
        var sb = new StringBuilder();
        if (schema.Mode == CollectionMode.Schemaless)
        {
            foreach (var kvp in data)
            {
                AppendSearchValue(sb, kvp.Value, includeScalars: false);
            }

            return sb.ToString();
        }

        var declared = new Dictionary<string, FieldDefinition>(schema.Fields.Count, StringComparer.Ordinal);
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            declared[schema.Fields[i].Name] = schema.Fields[i];
        }

        foreach (var kvp in data)
        {
            if (declared.TryGetValue(kvp.Key, out var field))
            {
                if (field.Searchable)
                {
                    AppendSearchValue(sb, kvp.Value, includeScalars: true);
                }
            }
            else if (schema.Mode == CollectionMode.Hybrid)
            {
                AppendSearchValue(sb, kvp.Value, includeScalars: false);
            }
        }

        return sb.ToString();
    }

    private readonly record struct UnsetRead(List<string>? Keys, DocumentValidationError? Error);

    private static UnsetRead ReadUnset(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return new UnsetRead(null, new DocumentValidationError($"'{UnsetKey}' must be an array of field names."));
        }

        var keys = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } key)
            {
                return new UnsetRead(null, new DocumentValidationError($"'{UnsetKey}' entries must be non-empty field names."));
            }

            if (key is "id" or "createdAt" or "updatedAt")
            {
                return new UnsetRead(null, new DocumentValidationError($"System field '{key}' cannot be unset."));
            }

            keys.Add(key);
        }

        return new UnsetRead(keys, null);
    }

    private static DocumentValidationError? ApplyUnset(CollectionDefinition schema, Dictionary<string, JsonElement> merged, List<string> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var declared = schema.Fields.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.Ordinal));
            if (declared is not null)
            {
                if (declared.Required)
                {
                    return new DocumentValidationError($"Required field '{key}' cannot be unset.");
                }

                merged[key] = EngineJson.Null;
                continue;
            }

            if (schema.Mode == CollectionMode.Schema)
            {
                return new DocumentValidationError($"Unknown field '{key}' on strict Schema collection '{schema.Name}'.");
            }

            merged.Remove(key);
        }

        return null;
    }

    private static void AppendSearchValue(StringBuilder sb, JsonElement element, bool includeScalars)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                AppendToken(sb, element.GetString());
                break;
            case JsonValueKind.Number when includeScalars:
                AppendToken(sb, element.GetRawText());
                break;
            case JsonValueKind.True when includeScalars:
                AppendToken(sb, "true");
                break;
            case JsonValueKind.False when includeScalars:
                AppendToken(sb, "false");
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    AppendSearchValue(sb, prop.Value, includeScalars);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AppendSearchValue(sb, item, includeScalars);
                }
                break;
        }
    }

    private static void AppendToken(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (sb.Length > 0)
        {
            sb.Append(' ');
        }

        sb.Append(value);
    }
}
