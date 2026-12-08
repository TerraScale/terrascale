using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct DocumentValidationError(string Message);

public readonly record struct PreparedDocument(
    string Id,
    IReadOnlyDictionary<string, object?> Columns,
    string ExtraJson,
    string FullDataJson,
    string SearchText)
{
    internal IReadOnlyDictionary<string, JsonElement>? MaterializedData { get; init; }

    internal object?[]? ColumnValues { get; init; }
}

public readonly union PrepareDocumentOutcome(PreparedDocument, DocumentValidationError);

internal static partial class DocumentCodec
{
    public const string UnsetKey = "$unset";

    private static readonly Dictionary<string, object?> EmptyColumns = new(0, StringComparer.Ordinal);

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
        TimeProvider? timeProvider) =>
        PrepareForWriteCore(schema, null, explicitId, input, isPartialUpdate, existingData, timeProvider);

    public static PrepareDocumentOutcome PrepareForWrite(
        CompiledCollection compiled,
        string? explicitId,
        JsonElement input,
        bool isPartialUpdate,
        IReadOnlyDictionary<string, JsonElement>? existingData,
        TimeProvider? timeProvider) =>
        !isPartialUpdate && compiled.Schema.Mode != CollectionMode.Schemaless
            ? PrepareTypedInsert(compiled, explicitId, input, timeProvider)
            : PrepareForWriteCore(compiled.Schema, compiled, explicitId, input, isPartialUpdate, existingData, timeProvider);

    private static PrepareDocumentOutcome PrepareTypedInsert(
        CompiledCollection compiled,
        string? explicitId,
        JsonElement input,
        TimeProvider? timeProvider)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return new DocumentValidationError("Document payload must be a JSON object.");
        }

        var schema = compiled.Schema;
        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var detachedInput = input.Clone();
        var columnValues = new object?[fieldCount];
        var seen = fieldCount <= 64 ? stackalloc bool[fieldCount] : new bool[fieldCount];
        var materialized = new Dictionary<string, JsonElement>(fieldCount + 2, StringComparer.Ordinal);
        Dictionary<string, JsonElement>? extras = null;
        string? payloadId = null;

        foreach (var prop in detachedInput.EnumerateObject())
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

            if (compiled.FieldIndexMap.TryGetValue(prop.Name, out var fIdx))
            {
                var fieldDef = fields[fIdx];
                if (fieldDef.Type == FieldType.Json && !AllNumbersFinite(prop.Value, 0))
                {
                    return new DocumentValidationError("Document payload contains a non-finite number.");
                }

                var normalized = EngineJson.NormalizeDetached(prop.Value);
                var coerced = CoerceField(fieldDef, normalized);
                switch (coerced)
                {
                    case DocumentValidationError err:
                        return err;
                    case CoercedValue ok:
                        seen[fIdx] = true;
                        columnValues[fIdx] = ok.Value;
                        if (ok.Value is null)
                        {
                            materialized[fieldDef.Name] = EngineJson.NullElement;
                        }
                        else if (fieldDef.Type == FieldType.Bool)
                        {
                            materialized[fieldDef.Name] = ok.Value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
                        }
                        else if (fieldDef.Type == FieldType.DateTime && ok.Value is string normTs)
                        {
                            materialized[fieldDef.Name] = normalized.ValueKind == JsonValueKind.String && string.Equals(normalized.GetString(), normTs, StringComparison.Ordinal)
                                ? normalized
                                : EngineJson.ToElement(normTs);
                        }
                        else
                        {
                            materialized[fieldDef.Name] = normalized;
                        }
                        break;
                }
            }
            else if (schema.Mode == CollectionMode.Schema)
            {
                return new DocumentValidationError($"Unknown field '{prop.Name}' on strict Schema collection '{schema.Name}'.");
            }
            else
            {
                if (!AllNumbersFinite(prop.Value, 0))
                {
                    return new DocumentValidationError("Document payload contains a non-finite number.");
                }

                var normalized = EngineJson.NormalizeDetached(prop.Value);
                (extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[prop.Name] = normalized;
                materialized[prop.Name] = normalized;
            }
        }

        var id = explicitId ?? payloadId ?? (timeProvider is null ? Ulid.NewUlid() : Ulid.NewUlid(timeProvider.GetUtcNow())).ToString();
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new DocumentValidationError("Document id must match ^[a-zA-Z0-9_-]{1,128}$.");
        }

        StringBuilder? searchBuilder = compiled.HasSearchableFields ? new StringBuilder() : null;
        for (var i = 0; i < fieldCount; i++)
        {
            var f = fields[i];
            if (!seen[i])
            {
                if (f.DefaultValue is not null)
                {
                    if (compiled.HasDefault[i])
                    {
                        columnValues[i] = compiled.DefaultValues[i];
                        materialized[f.Name] = compiled.DefaultElements[i];
                    }
                    else
                    {
                        var defaultOutcome = SchemaCompiler.CoerceDefault(f);
                        switch (defaultOutcome)
                        {
                            case SchemaValidationError err:
                                return new DocumentValidationError(err.Message);
                            case DefaultLiteral literal:
                                columnValues[i] = literal.Value;
                                materialized[f.Name] = literal.Value is null
                                    ? EngineJson.NullElement
                                    : f.Type == FieldType.Bool
                                        ? (literal.Value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement)
                                        : f.Type == FieldType.Json && literal.Value is string raw
                                            ? ParseOrString(raw)
                                            : EngineJson.ToElement(literal.Value);
                                break;
                        }
                    }
                }
                else if (f.Required)
                {
                    return new DocumentValidationError($"Required field '{f.Name}' is missing.");
                }
                else
                {
                    columnValues[i] = null;
                    materialized[f.Name] = EngineJson.NullElement;
                }
            }

            if (searchBuilder is not null && f.Searchable)
            {
                AppendSearchValue(searchBuilder, materialized[f.Name], includeScalars: true);
            }
        }

        if (searchBuilder is not null && extras is not null)
        {
            foreach (var kvp in extras)
            {
                AppendSearchValue(searchBuilder, kvp.Value, includeScalars: false);
            }
        }

        var extraJson = extras is null || extras.Count == 0 ? "{}" : EngineJson.SerializeObject(extras);
        var docSearchText = searchBuilder is null ? string.Empty : searchBuilder.ToString();
        return new PreparedDocument(id, EmptyColumns, extraJson, "{}", docSearchText)
        {
            MaterializedData = materialized,
            ColumnValues = columnValues,
        };
    }

    private static PrepareDocumentOutcome PrepareForWriteCore(
        CollectionDefinition schema,
        CompiledCollection? compiled,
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

        var detachedInput = input.Clone();
        var initialCap = isPartialUpdate && existingData is not null ? existingData.Count + 4 : schema.Fields.Count + 4;
        var merged = new Dictionary<string, JsonElement>(initialCap, StringComparer.Ordinal);
        if (isPartialUpdate && existingData is not null)
        {
            foreach (var kvp in existingData)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        string? payloadId = null;
        List<string>? unset = null;
        foreach (var prop in detachedInput.EnumerateObject())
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
            merged[prop.Name] = EngineJson.NormalizeDetached(prop.Value);
        }

        if (unset is not null && ApplyUnset(schema, compiled?.FieldMap, merged, unset) is { } unsetFailure)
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
            var searchText = ComputeSearchText(schema, compiled, merged);
            return new PreparedDocument(id, EmptyColumns, "{}", fullJson, searchText) { MaterializedData = merged };
        }

        var fieldMap = compiled?.FieldMap ?? BuildFieldMap(schema);
        var columns = new Dictionary<string, object?>(schema.Fields.Count, StringComparer.Ordinal);
        Dictionary<string, JsonElement>? extras = null;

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
                (extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[kvp.Key] = kvp.Value;
            }
        }

        var fieldCount = schema.Fields.Count;
        var columnValues = new object?[fieldCount];
        var materialized = new Dictionary<string, JsonElement>(fieldCount + (extras?.Count ?? 0), StringComparer.Ordinal);
        for (var i = 0; i < fieldCount; i++)
        {
            var f = schema.Fields[i];
            if (!columns.TryGetValue(f.Name, out var existingVal))
            {
                if (f.DefaultValue is not null)
                {
                    if (compiled is not null && compiled.HasDefault[i])
                    {
                        var defVal = compiled.DefaultValues[i];
                        columns[f.Name] = defVal;
                        columnValues[i] = defVal;
                        materialized[f.Name] = compiled.DefaultElements[i];
                    }
                    else
                    {
                        var defaultOutcome = SchemaCompiler.CoerceDefault(f);
                        var defaultError = defaultOutcome switch
                        {
                            DefaultLiteral literal => AssignDefault(columns, columnValues, i, materialized, f, literal.Value),
                            SchemaValidationError err => new DocumentValidationError(err.Message),
                        };
                        if (defaultError is { } failedDefault)
                        {
                            return failedDefault;
                        }
                    }
                }
                else if (f.Required)
                {
                    return new DocumentValidationError($"Required field '{f.Name}' is missing.");
                }
                else
                {
                    columns[f.Name] = null;
                    columnValues[i] = null;
                    materialized[f.Name] = EngineJson.NullElement;
                }
            }
            else if (f.Required && existingVal is null)
            {
                return new DocumentValidationError($"Required field '{f.Name}' cannot be null.");
            }
            else
            {
                columnValues[i] = existingVal;
                materialized[f.Name] = MaterializeWrittenField(f, existingVal, merged);
            }
        }

        if (extras is not null)
        {
            foreach (var kvp in extras)
            {
                materialized[kvp.Key] = kvp.Value;
            }
        }

        var extraJson = extras is null || extras.Count == 0 ? "{}" : EngineJson.SerializeObject(extras);
        var docSearchText = ComputeSearchText(schema, compiled, materialized);
        return new PreparedDocument(id, columns, extraJson, "{}", docSearchText)
        {
            MaterializedData = materialized,
            ColumnValues = columnValues,
        };
    }

    internal readonly record struct CoercedValue(object? Value);

    internal readonly union CoerceOutcome(CoercedValue, DocumentValidationError);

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

    internal static CoerceOutcome CoerceField(FieldDefinition field, JsonElement value)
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

    private static Dictionary<string, FieldDefinition> BuildFieldMap(CollectionDefinition schema)
    {
        var map = new Dictionary<string, FieldDefinition>(schema.Fields.Count, StringComparer.Ordinal);
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            map[schema.Fields[i].Name] = schema.Fields[i];
        }
        return map;
    }

    private static DocumentValidationError? AssignColumn(Dictionary<string, object?> columns, string name, object? value)
    {
        columns[name] = value;
        return null;
    }

    private static DocumentValidationError? AssignDefault(
        Dictionary<string, object?> columns,
        object?[] columnValues,
        int index,
        Dictionary<string, JsonElement> materialized,
        FieldDefinition field,
        object? value)
    {
        columns[field.Name] = value;
        columnValues[index] = value;
        materialized[field.Name] = value is null
            ? EngineJson.NullElement
            : field.Type == FieldType.Bool
                ? (value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement)
                : field.Type == FieldType.Json && value is string raw
                    ? ParseOrString(raw)
                    : EngineJson.ToElement(value);
        return null;
    }

    private static JsonElement MaterializeWrittenField(
        FieldDefinition field,
        object? coercedValue,
        Dictionary<string, JsonElement> merged)
    {
        if (coercedValue is null)
        {
            return EngineJson.NullElement;
        }

        if (field.Type == FieldType.Bool)
        {
            return coercedValue is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
        }

        if (field.Type == FieldType.DateTime && coercedValue is string normalized)
        {
            if (merged.TryGetValue(field.Name, out var existing)
                && existing.ValueKind == JsonValueKind.String
                && string.Equals(existing.GetString(), normalized, StringComparison.Ordinal))
            {
                return existing;
            }

            return EngineJson.ToElement(normalized);
        }

        if (merged.TryGetValue(field.Name, out var orig))
        {
            return orig;
        }

        return EngineJson.ToElement(coercedValue);
    }

    private static JsonElement ParseOrString(string raw)
    {
        try
        {
            var utf8 = Encoding.UTF8.GetBytes(raw);
            return EngineJson.NormalizeDetached(EngineJson.ParseStandalone(utf8));
        }
        catch (JsonException)
        {
            return EngineJson.ToElement(raw);
        }
    }

    public static string ComputeSearchText(CollectionDefinition schema, IReadOnlyDictionary<string, JsonElement> data) =>
        ComputeSearchText(schema, null, data);

    public static string ComputeSearchText(CompiledCollection compiled, IReadOnlyDictionary<string, JsonElement> data) =>
        ComputeSearchText(compiled.Schema, compiled, data);

    private static string ComputeSearchText(
        CollectionDefinition schema,
        CompiledCollection? compiled,
        IReadOnlyDictionary<string, JsonElement> data)
    {
        if (compiled is not null && !compiled.HasSearchableFields)
        {
            return string.Empty;
        }

        if (data.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        if (schema.Mode == CollectionMode.Schemaless)
        {
            foreach (var kvp in data)
            {
                AppendSearchValue(sb, kvp.Value, includeScalars: false);
            }

            return sb.ToString();
        }

        var declared = compiled?.FieldMap ?? BuildFieldMap(schema);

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

    internal readonly record struct UnsetRead(List<string>? Keys, DocumentValidationError? Error);

    internal static UnsetRead ReadUnset(JsonElement value)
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

    private static DocumentValidationError? ApplyUnset(
        CollectionDefinition schema,
        Dictionary<string, FieldDefinition>? fieldMap,
        Dictionary<string, JsonElement> merged,
        List<string> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            FieldDefinition? declared;
            if (fieldMap is not null)
            {
                fieldMap.TryGetValue(key, out declared);
            }
            else
            {
                declared = schema.Fields.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.Ordinal));
            }

            if (declared is not null)
            {
                if (declared.Required)
                {
                    return new DocumentValidationError($"Required field '{key}' cannot be unset.");
                }

                merged[key] = EngineJson.NullElement;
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

    internal static void AppendSearchValue(StringBuilder sb, JsonElement element, bool includeScalars)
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

    internal static void AppendToken(StringBuilder sb, string? value)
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
