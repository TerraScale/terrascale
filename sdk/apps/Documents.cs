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

public sealed class Documents
{
    internal Documents(JsonElement result)
    {
        Collection = result.GetProperty("collection").GetString()!;
        HasMore = result.GetProperty("hasMore").GetBoolean();
        var rows = new List<Document>();
        foreach (var item in result.GetProperty("rows").EnumerateArray())
        {
            rows.Add(new Document(item));
        }
        Rows = rows;
    }

    public string Collection { get; }
    public bool HasMore { get; }
    public IReadOnlyList<Document> Rows { get; }
}

public sealed partial class Response
{
    internal Action<Utf8JsonWriter>? Read { get; init; }
    internal Action<Utf8JsonWriter>? Write { get; private set; }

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

    public Response Insert(string collection, string id, string json) => Mutation("insert", collection, id, null, json);

    public Response Replace(string collection, string id, string updatedAt, string json) =>
        Mutation("replace", collection, id, updatedAt, json);

    public Response Delete(string collection, string id, string updatedAt) =>
        Mutation("delete", collection, id, updatedAt, null);

    private Response Mutation(string op, string collection, string id, string? expected, string? json)
    {
        if (Write is not null || Read is not null || Partition is not null)
        {
            throw new InvalidOperationException("Return one database mutation per response.");
        }

        Write = writer =>
        {
            writer.WriteStartObject("write");
            writer.WriteString("op", op);
            writer.WriteString("collection", collection);
            writer.WriteString("id", id);
            writer.WriteString("expected", expected);
            if (json is not null)
            {
                writer.WritePropertyName("data");
                using var document = JsonDocument.Parse(json);
                document.RootElement.WriteTo(writer);
            }
            writer.WriteEndObject();
        };
        return this;
    }
}
