using System.Buffers;
using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Query;

public sealed record IncludedRelation(string Name, bool Many, IReadOnlyList<StoredDocument> Documents);

public sealed class IncludedDataDictionary : IReadOnlyDictionary<string, JsonElement>
{
    private readonly IReadOnlyDictionary<string, JsonElement> _fields;
    private Pending? _pending;
    private Dictionary<string, JsonElement>? _materialized;

    public IncludedDataDictionary(IReadOnlyDictionary<string, JsonElement> fields, IReadOnlyList<IncludedRelation> included)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(included);
        _fields = fields;
        _pending = new Pending(included);
    }

    public int Count => Materialized().Count;

    public IEnumerable<string> Keys => Materialized().Keys;

    public IEnumerable<JsonElement> Values => Materialized().Values;

    public JsonElement this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, out JsonElement value)
    {
        if (Volatile.Read(ref _pending) is { } pending && pending.Find(key) is null)
        {
            return _fields.TryGetValue(key, out value);
        }

        return Materialized().TryGetValue(key, out value);
    }

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() => Materialized().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IReadOnlyDictionary<string, JsonElement> Select(IReadOnlySet<string> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        if (Volatile.Read(ref _pending) is not { } pending)
        {
            var kept = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var entry in Materialized())
            {
                if (allowed.Contains(entry.Key))
                {
                    kept[entry.Key] = entry.Value;
                }
            }

            return kept;
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in _fields)
        {
            if (allowed.Contains(field.Key))
            {
                fields[field.Key] = field.Value;
            }
        }

        var included = new List<IncludedRelation>(pending.Relations.Count);
        for (var i = 0; i < pending.Relations.Count; i++)
        {
            if (allowed.Contains(pending.Relations[i].Name))
            {
                included.Add(pending.Relations[i]);
            }
        }

        return new IncludedDataDictionary(fields, included);
    }

    internal void WriteMembers(Utf8JsonWriter writer, bool skipSystem = false)
    {
        if (Volatile.Read(ref _pending) is not { } pending)
        {
            foreach (var entry in Materialized())
            {
                if (skipSystem && IsSystem(entry.Key))
                {
                    continue;
                }

                writer.WritePropertyName(entry.Key);
                entry.Value.WriteTo(writer);
            }

            return;
        }

        foreach (var field in _fields)
        {
            if (skipSystem && IsSystem(field.Key))
            {
                continue;
            }

            writer.WritePropertyName(field.Key);
            if (pending.Find(field.Key) is { } overridden)
            {
                WriteRelation(writer, overridden);
            }
            else
            {
                field.Value.WriteTo(writer);
            }
        }

        for (var i = 0; i < pending.Relations.Count; i++)
        {
            var relation = pending.Relations[i];
            if (_fields.ContainsKey(relation.Name) || pending.FirstIndexOf(relation.Name) != i || (skipSystem && IsSystem(relation.Name)))
            {
                continue;
            }

            writer.WritePropertyName(relation.Name);
            WriteRelation(writer, pending.Find(relation.Name) ?? relation);
        }
    }

    private static bool IsSystem(string key) => key is "id" or "createdAt" or "updatedAt";

    private Dictionary<string, JsonElement> Materialized()
    {
        if (Volatile.Read(ref _materialized) is { } ready)
        {
            return ready;
        }

        var pending = Volatile.Read(ref _pending);
        if (pending is null)
        {
            return Volatile.Read(ref _materialized)!;
        }

        var built = new Dictionary<string, JsonElement>(_fields.Count + pending.Relations.Count, StringComparer.Ordinal);
        foreach (var field in _fields)
        {
            built[field.Key] = field.Value;
        }

        for (var i = 0; i < pending.Relations.Count; i++)
        {
            built[pending.Relations[i].Name] = ToElement(pending.Relations[i]);
        }

        var winner = Interlocked.CompareExchange(ref _materialized, built, null) ?? built;
        Volatile.Write(ref _pending, null);
        return winner;
    }

    private sealed class Pending(IReadOnlyList<IncludedRelation> relations)
    {
        public IReadOnlyList<IncludedRelation> Relations { get; } = relations;

        public IncludedRelation? Find(string key)
        {
            for (var i = Relations.Count - 1; i >= 0; i--)
            {
                if (string.Equals(Relations[i].Name, key, StringComparison.Ordinal))
                {
                    return Relations[i];
                }
            }

            return null;
        }

        public int FirstIndexOf(string key)
        {
            for (var i = 0; i < Relations.Count; i++)
            {
                if (string.Equals(Relations[i].Name, key, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private static JsonElement ToElement(IncludedRelation relation)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteRelation(writer, relation);
        }

        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return JsonElement.ParseValue(ref reader);
    }

    private static void WriteRelation(Utf8JsonWriter writer, IncludedRelation relation)
    {
        if (!relation.Many)
        {
            if (relation.Documents.Count == 0)
            {
                writer.WriteNullValue();
            }
            else
            {
                WriteFlat(writer, relation.Documents[0]);
            }

            return;
        }

        writer.WriteStartArray();
        for (var i = 0; i < relation.Documents.Count; i++)
        {
            WriteFlat(writer, relation.Documents[i]);
        }

        writer.WriteEndArray();
    }

    private static void WriteFlat(Utf8JsonWriter writer, StoredDocument doc)
    {
        writer.WriteStartObject();
        WriteSystem(writer, doc, "id", doc.Id);
        WriteSystem(writer, doc, "createdAt", QueryCompiler.FormatTimestamp(doc.CreatedAt));
        WriteSystem(writer, doc, "updatedAt", QueryCompiler.FormatTimestamp(doc.UpdatedAt));
        if (doc.Data is IncludedDataDictionary included)
        {
            included.WriteMembers(writer, skipSystem: true);
        }
        else
        {
            foreach (var field in doc.Data)
            {
                if (field.Key is "id" or "createdAt" or "updatedAt")
                {
                    continue;
                }

                writer.WritePropertyName(field.Key);
                field.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteSystem(Utf8JsonWriter writer, StoredDocument doc, string name, string fallback)
    {
        writer.WritePropertyName(name);
        if (doc.Data.TryGetValue(name, out var overridden))
        {
            overridden.WriteTo(writer);
        }
        else
        {
            writer.WriteStringValue(fallback);
        }
    }
}

public sealed class DocumentDataJsonConverter : JsonConverter<IReadOnlyDictionary<string, JsonElement>>
{
    public override IReadOnlyDictionary<string, JsonElement>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ReadData(ref reader);

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        WriteData(writer, value);
    }

    internal static Dictionary<string, JsonElement>? ReadData(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for document data.");
        }

        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return result;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in document data.");
            }

            var key = reader.GetString()!;
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON in document data.");
            }

            result[key] = EngineJson.NormalizeDetached(JsonElement.ParseValue(ref reader));
        }

        throw new JsonException("Unexpected end of JSON in document data.");
    }

    internal static void WriteData(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> value)
    {
        if (value is RawJsonDocumentData raw)
        {
            writer.WriteRawValue(raw.Utf8Json, skipInputValidation: true);
            return;
        }

        writer.WriteStartObject();
        if (value is IncludedDataDictionary included)
        {
            included.WriteMembers(writer);
        }
        else
        {
            foreach (var field in value)
            {
                writer.WritePropertyName(field.Key);
                field.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
