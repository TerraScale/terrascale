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
    public static PrepareDocumentOutcome PrepareForWrite(
        CollectionDefinition schema,
        string? explicitId,
        JsonElement input,
        bool isPartialUpdate,
        IReadOnlyDictionary<string, JsonElement>? existingData)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return new DocumentValidationError("Document payload must be a JSON object.");
        }
        if (!AllNumbersFinite(input, 0))
        {
            return new DocumentValidationError("Document payload contains a non-finite number.");
        }

        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (isPartialUpdate && existingData is not null)
        {
            foreach (var kvp in existingData)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        string? payloadId = null;
        foreach (var prop in input.EnumerateObject())
        {
            if (prop.Name == "id")
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    payloadId = prop.Value.GetString();
                }
                continue;
            }
            if (prop.Name is "createdAt" or "updatedAt")
            {
                continue;
            }
            merged[prop.Name] = prop.Value.Clone();
        }

        var id = explicitId ?? payloadId ?? Ulid.NewUlid().ToString();
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new DocumentValidationError("Document id must match ^[a-zA-Z0-9_-]{1,128}$.");
        }

        if (schema.Mode == CollectionMode.Schemaless)
        {
            var fullJson = EngineJson.SerializeObject(merged);
            var searchText = ExtractSearchText(merged, searchableFields: null);
            return new PreparedDocument(id, new Dictionary<string, object?>(StringComparer.Ordinal), "{}", fullJson, searchText);
        }

        var fieldMap = new Dictionary<string, FieldDefinition>(schema.Fields.Count, StringComparer.Ordinal);
        var searchable = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var f = schema.Fields[i];
            fieldMap[f.Name] = f;
            if (f.Searchable || f.Type == FieldType.Text)
            {
                searchable.Add(f.Name);
            }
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
                searchable.Add(kvp.Key);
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
        var searchContent = ExtractSearchText(merged, searchable);
        return new PreparedDocument(id, columns, extraJson, "{}", searchContent);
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
                data[field.Name] = EngineJson.ToElement(null);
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

    public static string BuildSelectColumns(CollectionDefinition schema, string alias)
    {
        var sb = new StringBuilder();
        sb.Append(alias).Append(".id, ").Append(alias).Append("._created_at, ").Append(alias).Append("._updated_at");
        if (schema.Mode == CollectionMode.Schemaless)
        {
            sb.Append(", ").Append(alias).Append("._data");
            return sb.ToString();
        }
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            sb.Append(", ").Append(alias).Append('.').Append(Identifiers.Quote(Identifiers.FieldColumn(schema.Fields[i].Name)));
        }
        if (schema.Mode == CollectionMode.Hybrid)
        {
            sb.Append(", ").Append(alias).Append("._extra");
        }
        return sb.ToString();
    }

    public static StoredDocument ApplySelect(StoredDocument doc, IReadOnlyList<string>? select)
    {
        if (select is null || select.Count == 0)
        {
            return doc;
        }
        var allowed = new HashSet<string>(select, StringComparer.Ordinal);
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

    private static string ExtractSearchText(IReadOnlyDictionary<string, JsonElement> data, HashSet<string>? searchableFields)
    {
        var sb = new StringBuilder();
        foreach (var kvp in data)
        {
            if (searchableFields is not null && !searchableFields.Contains(kvp.Key))
            {
                continue;
            }
            AppendSearchValue(sb, kvp.Value);
        }
        return sb.ToString();
    }

    private static void AppendSearchValue(StringBuilder sb, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(element.GetString());
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    AppendSearchValue(sb, prop.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AppendSearchValue(sb, item);
                }
                break;
        }
    }
}
