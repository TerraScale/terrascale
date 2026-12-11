using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

[JsonConverter(typeof(StrictEnumConverter<FilterOperator>))]
public enum FilterOperator
{
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
    In,
    Contains,
    StartsWith,
    EndsWith,
    IsNull,
    And,
    Or,
    Not,
    Relation,
    NotIn,
    IContains,
    ArrayContains,
    Exists,
}

[JsonConverter(typeof(StrictEnumConverter<SortDirection>))]
public enum SortDirection
{
    Asc,
    Desc,
}

[JsonConverter(typeof(StrictEnumConverter<AggregateFunction>))]
public enum AggregateFunction
{
    Count,
    Sum,
    Avg,
    Min,
    Max,
}

[JsonConverter(typeof(FilterNodeJsonConverter))]
public sealed record FilterNode(
    FilterOperator Op,
    string? Field = null,
    JsonElement? Value = null,
    IReadOnlyList<FilterNode>? Children = null,
    string? RelationName = null,
    FilterNode? RelationFilter = null);

[JsonConverter(typeof(SortSpecJsonConverter))]
public sealed record SortSpec(
    string Field,
    SortDirection Direction = SortDirection.Asc);

[JsonConverter(typeof(IncludeSpecJsonConverter))]
public sealed record IncludeSpec(
    string Relation,
    string? As = null,
    FilterNode? Where = null,
    IReadOnlyList<SortSpec>? Sort = null,
    int? Limit = null,
    IReadOnlyList<IncludeSpec>? Include = null);

public sealed record QueryRequest(
    FilterNode? Where = null,
    IReadOnlyList<SortSpec>? Sort = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    int Limit = 50,
    int Offset = 0,
    string? Cursor = null,
    bool IncludeTotal = true);

public sealed record AggregateMetric(
    string As,
    AggregateFunction Function,
    string? Field = null);

public sealed record AggregateRequest(
    FilterNode? Where = null,
    IReadOnlyList<string>? GroupBy = null,
    IReadOnlyList<AggregateMetric>? Metrics = null);

public sealed record SearchRequest(
    string Query,
    int Limit = 20,
    int Offset = 0,
    FilterNode? Where = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    bool IncludeTotal = true);

[JsonConverter(typeof(StrictEnumConverter<TransactionOpKind>))]
public enum TransactionOpKind
{
    Create,
    Update,
    Upsert,
    Delete,
}

public sealed record TransactionOperation(
    TransactionOpKind Op,
    string Collection,
    string? Id = null,
    JsonElement? Data = null);

public sealed record TransactionRequest(
    IReadOnlyList<TransactionOperation> Operations);

[JsonConverter(typeof(StoredDocumentJsonConverter))]
public sealed record StoredDocument(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonConverter(typeof(DocumentDataJsonConverter))] IReadOnlyDictionary<string, JsonElement> Data)
{
    internal string? PreSerializedSnapshot { get; init; }

    internal int PreSerializedDataStart { get; init; }

    internal IReadOnlyDictionary<string, JsonElement>? PreSerializedForData { get; init; }

    public bool TryGetPreSerializedDataJson(out ReadOnlySpan<char> json)
    {
        if (PreSerializedSnapshot is { } raw
            && ReferenceEquals(PreSerializedForData, Data)
            && PreSerializedDataStart > 0
            && PreSerializedDataStart < raw.Length - 1)
        {
            json = raw.AsSpan(PreSerializedDataStart, raw.Length - PreSerializedDataStart - 1);
            return true;
        }

        json = default;
        return false;
    }

    public bool Equals(StoredDocument? other) =>
        other is not null
        && string.Equals(Id, other.Id, StringComparison.Ordinal)
        && CreatedAt.Equals(other.CreatedAt)
        && UpdatedAt.Equals(other.UpdatedAt)
        && EqualityComparer<IReadOnlyDictionary<string, JsonElement>>.Default.Equals(Data, other.Data);

    public override int GetHashCode() => HashCode.Combine(Id, CreatedAt, UpdatedAt, Data);
}

[JsonConverter(typeof(QueryResponseJsonConverter))]
public sealed record QueryResponse(
    IReadOnlyList<StoredDocument> Items,
    long Total,
    int Limit,
    int Offset,
    string? NextCursor = null);

[JsonConverter(typeof(AggregateResponseJsonConverter))]
public sealed record AggregateResponse(
    [property: JsonConverter(typeof(AggregateRowsJsonConverter))] IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows);

public sealed record TransactionResultItem(
    TransactionOpKind Op,
    string Collection,
    string Id,
    StoredDocument? Document);

[JsonConverter(typeof(TransactionResponseJsonConverter))]
public sealed record TransactionResponse(
    IReadOnlyList<TransactionResultItem> Results);

public readonly record struct DirectJsonWritten(int ItemCount);

public readonly union DirectJsonReadOutcome(
    DirectJsonWritten,
    CollectionNotFound,
    DocumentNotFound,
    EngineValidationFailure,
    StorageFailure);

public sealed class AggregateResponseJsonConverter : JsonConverter<AggregateResponse>
{
    public override AggregateResponse? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for AggregateResponse.");
        }

        IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? rows = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new AggregateResponse(rows!);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in AggregateResponse.");
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON in AggregateResponse.");
            }

            if (string.Equals(name, "rows", StringComparison.OrdinalIgnoreCase))
            {
                rows = AggregateRowsJsonConverter.ReadRows(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Unexpected end of JSON in AggregateResponse.");
    }

    public override void Write(Utf8JsonWriter writer, AggregateResponse value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        var camelCase = ReferenceEquals(options.PropertyNamingPolicy, JsonNamingPolicy.CamelCase);
        var ignoreNull = StoredDocumentJsonConverter.IgnoreNull(options);
        writer.WriteStartObject();
        if (value.Rows is not null)
        {
            if (camelCase)
            {
                writer.WritePropertyName("rows"u8);
            }
            else
            {
                writer.WritePropertyName(StoredDocumentJsonConverter.PropertyName(options, "Rows"));
            }

            AggregateRowsJsonConverter.WriteRows(writer, value.Rows);
        }
        else if (!ignoreNull)
        {
            if (camelCase)
            {
                writer.WriteNull("rows"u8);
            }
            else
            {
                writer.WriteNull(StoredDocumentJsonConverter.PropertyName(options, "Rows"));
            }
        }

        writer.WriteEndObject();
    }
}

public sealed class TransactionResponseJsonConverter : JsonConverter<TransactionResponse>
{
    public override TransactionResponse? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for TransactionResponse.");
        }

        List<TransactionResultItem>? results = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new TransactionResponse(results!);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in TransactionResponse.");
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON in TransactionResponse.");
            }

            if (string.Equals(name, "results", StringComparison.OrdinalIgnoreCase))
            {
                results = ReadResults(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Unexpected end of JSON in TransactionResponse.");
    }

    public override void Write(Utf8JsonWriter writer, TransactionResponse value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        var camelCase = ReferenceEquals(options.PropertyNamingPolicy, JsonNamingPolicy.CamelCase);
        var ignoreNull = StoredDocumentJsonConverter.IgnoreNull(options);
        writer.WriteStartObject();
        if (value.Results is not null)
        {
            if (camelCase)
            {
                writer.WriteStartArray("results"u8);
            }
            else
            {
                writer.WriteStartArray(StoredDocumentJsonConverter.PropertyName(options, "Results"));
            }

            for (var i = 0; i < value.Results.Count; i++)
            {
                WriteResultItem(writer, value.Results[i], camelCase, ignoreNull, options);
            }

            writer.WriteEndArray();
        }
        else if (!ignoreNull)
        {
            if (camelCase)
            {
                writer.WriteNull("results"u8);
            }
            else
            {
                writer.WriteNull(StoredDocumentJsonConverter.PropertyName(options, "Results"));
            }
        }

        writer.WriteEndObject();
    }

    private static List<TransactionResultItem>? ReadResults(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected JSON array for TransactionResponse 'results'.");
        }

        var results = new List<TransactionResultItem>();
        while (true)
        {
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON in TransactionResponse 'results'.");
            }

            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return results;
            }

            results.Add(ReadResultItem(ref reader)!);
        }
    }

    private static TransactionResultItem? ReadResultItem(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for TransactionResultItem.");
        }

        TransactionOpKind op = default;
        string? collection = null;
        string? id = null;
        StoredDocument? document = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new TransactionResultItem(op, collection!, id!, document);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in TransactionResultItem.");
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON in TransactionResultItem.");
            }

            if (string.Equals(name, "op", StringComparison.OrdinalIgnoreCase))
            {
                op = ParseTransactionOp(ref reader);
            }
            else if (string.Equals(name, "collection", StringComparison.OrdinalIgnoreCase))
            {
                collection = StoredDocumentJsonConverter.ReadNullableString(ref reader, "collection");
            }
            else if (string.Equals(name, "id", StringComparison.OrdinalIgnoreCase))
            {
                id = StoredDocumentJsonConverter.ReadNullableString(ref reader, "id");
            }
            else if (string.Equals(name, "document", StringComparison.OrdinalIgnoreCase))
            {
                document = StoredDocumentJsonConverter.ReadDocument(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Unexpected end of JSON in TransactionResultItem.");
    }

    private static void WriteResultItem(
        Utf8JsonWriter writer,
        TransactionResultItem? item,
        bool camelCase,
        bool ignoreNull,
        JsonSerializerOptions options)
    {
        if (item is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        if (camelCase)
        {
            writer.WriteString("op"u8, FormatTransactionOp(item.Op));
            StoredDocumentJsonConverter.WriteNullableString(writer, "collection"u8, item.Collection, ignoreNull);
            StoredDocumentJsonConverter.WriteNullableString(writer, "id"u8, item.Id, ignoreNull);
            if (item.Document is not null)
            {
                writer.WritePropertyName("document"u8);
                StoredDocumentJsonConverter.WriteDocument(writer, item.Document, camelCase: true, options);
            }
            else if (!ignoreNull)
            {
                writer.WriteNull("document"u8);
            }
        }
        else
        {
            writer.WriteString(StoredDocumentJsonConverter.PropertyName(options, "Op"), FormatTransactionOp(item.Op));
            StoredDocumentJsonConverter.WriteNullableString(
                writer,
                StoredDocumentJsonConverter.PropertyName(options, "Collection"),
                item.Collection,
                ignoreNull);
            StoredDocumentJsonConverter.WriteNullableString(
                writer,
                StoredDocumentJsonConverter.PropertyName(options, "Id"),
                item.Id,
                ignoreNull);
            var docProp = StoredDocumentJsonConverter.PropertyName(options, "Document");
            if (item.Document is not null)
            {
                writer.WritePropertyName(docProp);
                StoredDocumentJsonConverter.WriteDocument(writer, item.Document, camelCase: false, options);
            }
            else if (!ignoreNull)
            {
                writer.WriteNull(docProp);
            }
        }

        writer.WriteEndObject();
    }

    private static ReadOnlySpan<byte> FormatTransactionOp(TransactionOpKind op) => op switch
    {
        TransactionOpKind.Create => "Create"u8,
        TransactionOpKind.Update => "Update"u8,
        TransactionOpKind.Upsert => "Upsert"u8,
        TransactionOpKind.Delete => "Delete"u8,
        _ => throw new JsonException($"Unknown TransactionOpKind value: {op}."),
    };

    private static TransactionOpKind ParseTransactionOp(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected string for TransactionOpKind.");
        }

        var text = reader.GetString();
        if (string.Equals(text, "Create", StringComparison.OrdinalIgnoreCase))
        {
            return TransactionOpKind.Create;
        }

        if (string.Equals(text, "Update", StringComparison.OrdinalIgnoreCase))
        {
            return TransactionOpKind.Update;
        }

        if (string.Equals(text, "Upsert", StringComparison.OrdinalIgnoreCase))
        {
            return TransactionOpKind.Upsert;
        }

        if (string.Equals(text, "Delete", StringComparison.OrdinalIgnoreCase))
        {
            return TransactionOpKind.Delete;
        }

        throw new JsonException($"Invalid TransactionOpKind '{text}'.");
    }
}
