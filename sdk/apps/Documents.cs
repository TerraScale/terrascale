using System.Text.Json;

namespace TerraScale.Apps;

public sealed class Document
{
    internal Document(JsonElement item)
    {
        Id = item.GetProperty("id").GetString()!;
        UpdatedAt = item.GetProperty("updatedAt").GetString()!;
        Data = item.GetProperty("data");
    }

    public string Id { get; }
    public string UpdatedAt { get; }
    public JsonElement Data { get; }

    public string this[string field] => Data.TryGetProperty(field, out var value) ? value.ToString() : "";
}

public sealed partial class Documents
{
    internal Documents(JsonElement result)
    {
        Collection = result.GetProperty("collection").GetString()!;
        HasMore = result.GetProperty("hasMore").GetBoolean();
        Next = result.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        var rows = new List<Document>();
        foreach (var item in result.GetProperty("rows").EnumerateArray())
        {
            rows.Add(new Document(item));
        }
        Rows = rows;
        Count = result.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt64() : null;
        Groups = ReadGroups(result);
    }

    public string Collection { get; }
    public bool HasMore { get; }
    public string? Next { get; }
    public IReadOnlyList<Document> Rows { get; }
}

public readonly struct DocumentValue
{
    private readonly object? _value;

    private DocumentValue(object? value) => _value = value;

    public static implicit operator DocumentValue(string value) => new(value);
    public static implicit operator DocumentValue(int value) => new((long)value);
    public static implicit operator DocumentValue(long value) => new(value);
    public static implicit operator DocumentValue(double value) => new(value);
    public static implicit operator DocumentValue(bool value) => new(value);

    internal void WriteTo(Utf8JsonWriter writer)
    {
        switch (_value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case double real:
                writer.WriteNumberValue(real);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}

public sealed partial class DocumentQuery
{
    private readonly List<Action<Utf8JsonWriter>> _where = [];
    private readonly List<(string Field, bool Descending)> _sort = [];
    private int _limit = 20;
    private int _offset;
    private string? _cursor;

    private DocumentQuery(string collection) => Collection = collection;

    public string Collection { get; }

    public static DocumentQuery From(string collection) => new(collection);

    public DocumentQuery Equal(string field, DocumentValue value) => Compare(field, "eq", value);
    public DocumentQuery NotEqual(string field, DocumentValue value) => Compare(field, "neq", value);
    public DocumentQuery Greater(string field, DocumentValue value) => Compare(field, "gt", value);
    public DocumentQuery GreaterOrEqual(string field, DocumentValue value) => Compare(field, "gte", value);
    public DocumentQuery Less(string field, DocumentValue value) => Compare(field, "lt", value);
    public DocumentQuery LessOrEqual(string field, DocumentValue value) => Compare(field, "lte", value);
    public DocumentQuery StartsWith(string field, string text) => Compare(field, "startsWith", text);
    public DocumentQuery Contains(string field, string text, bool ignoreCase = false) =>
        Compare(field, ignoreCase ? "iContains" : "contains", text);
    public DocumentQuery ArrayContains(string field, DocumentValue value) => Compare(field, "arrayContains", value);
    public DocumentQuery IsNull(string field) => Compare(field, "isNull", true);
    public DocumentQuery IsNotNull(string field) => Compare(field, "isNull", false);
    public DocumentQuery In(string field, params DocumentValue[] values) => Members(field, "in", values);
    public DocumentQuery NotIn(string field, params DocumentValue[] values) => Members(field, "notIn", values);

    public DocumentQuery OrderBy(string field)
    {
        _sort.Add((field, false));
        return this;
    }

    public DocumentQuery OrderByDescending(string field)
    {
        _sort.Add((field, true));
        return this;
    }

    public DocumentQuery Take(int limit)
    {
        _limit = limit;
        return this;
    }

    public DocumentQuery Skip(int offset)
    {
        _offset = offset;
        return this;
    }

    public DocumentQuery After(string? cursor)
    {
        _cursor = string.IsNullOrEmpty(cursor) ? null : cursor;
        return this;
    }

    private DocumentQuery Compare(string field, string op, DocumentValue value)
    {
        _where.Add(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("field", field);
            writer.WriteString("op", op);
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            writer.WriteEndObject();
        });
        return this;
    }

    private DocumentQuery Members(string field, string op, DocumentValue[] values)
    {
        var copy = values.ToArray();
        _where.Add(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("field", field);
            writer.WriteString("op", op);
            writer.WriteStartArray("value");
            foreach (var value in copy)
            {
                value.WriteTo(writer);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
        return this;
    }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("collection", Collection);
        writer.WriteNumber("limit", _limit);
        writer.WriteNumber("offset", _offset);
        if (_cursor is not null)
        {
            writer.WriteString("cursor", _cursor);
        }
        writer.WriteStartArray("where");
        foreach (var condition in _where)
        {
            condition(writer);
        }
        writer.WriteEndArray();
        if (_sort.Count > 0)
        {
            writer.WriteStartArray("sort");
            foreach (var (field, descending) in _sort)
            {
                writer.WriteStartObject();
                writer.WriteString("field", field);
                writer.WriteBoolean("descending", descending);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        WriteComputed(writer);
        writer.WriteEndObject();
    }
}

public sealed partial class Response
{
    private const int MaxMutations = 25;
    private readonly List<Action<Utf8JsonWriter>> _mutations = [];

    internal Action<Utf8JsonWriter>? Read { get; init; }

    internal Action<Utf8JsonWriter>? Write => _mutations.Count switch
    {
        0 => null,
        1 => writer =>
        {
            writer.WritePropertyName("write");
            _mutations[0](writer);
        },
        _ => writer =>
        {
            writer.WriteStartArray("writes");
            foreach (var mutation in _mutations)
            {
                mutation(writer);
            }
            writer.WriteEndArray();
        },
    };

    public static Response Find(string collection, string id) => new()
    {
        Read = writer =>
        {
            writer.WriteStartObject("query");
            writer.WriteString("collection", collection);
            writer.WriteString("id", id);
            writer.WriteEndObject();
        }
    };

    public static Response Query(string collection, string? field = null, string? value = null, int limit = 20, int offset = 0) => new()
    {
        Read = writer =>
        {
            writer.WriteStartObject("query");
            writer.WriteString("collection", collection);
            writer.WriteString("field", field);
            writer.WriteString("value", value);
            writer.WriteNumber("limit", limit);
            writer.WriteNumber("offset", offset);
            writer.WriteEndObject();
        }
    };

    public static Response Query(params DocumentQuery[] queries)
    {
        if (queries is not { Length: > 0 and <= 4 })
        {
            throw new ArgumentException("Run 1 to 4 document queries at a time.", nameof(queries));
        }

        var copy = queries.ToArray();
        return new()
        {
            Read = writer =>
            {
                if (copy.Length == 1)
                {
                    writer.WritePropertyName("query");
                    copy[0].WriteTo(writer);
                    return;
                }
                writer.WriteStartArray("queries");
                foreach (var query in copy)
                {
                    query.WriteTo(writer);
                }
                writer.WriteEndArray();
            }
        };
    }

    public Response Insert(string collection, string id, string json) => Mutation("insert", collection, id, null, json);

    public Response Replace(string collection, string id, string updatedAt, string json) =>
        Mutation("replace", collection, id, updatedAt, json);

    public Response Update(string collection, string id, string updatedAt, string json) =>
        Mutation("update", collection, id, updatedAt, json);

    public Response Delete(string collection, string id, string updatedAt) =>
        Mutation("delete", collection, id, updatedAt, null);

    private Response Mutation(string op, string collection, string id, string? expected, string? json)
    {
        if (Read is not null || Partition is not null)
        {
            throw new InvalidOperationException("Return database mutations with a page or body, not with a read.");
        }
        if (_mutations.Count >= MaxMutations)
        {
            throw new InvalidOperationException("Return at most 25 database mutations per response.");
        }

        JsonElement? data = null;
        if (json is not null)
        {
            using var document = JsonDocument.Parse(json);
            data = document.RootElement.Clone();
        }
        _mutations.Add(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("op", op);
            writer.WriteString("collection", collection);
            writer.WriteString("id", id);
            writer.WriteString("expected", expected);
            if (data is { } value)
            {
                writer.WritePropertyName("data");
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        });
        return this;
    }
}
