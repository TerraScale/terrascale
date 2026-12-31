using System.Buffers;
using System.ComponentModel;
using System.Text;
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
    Between,
    IsEmpty,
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
    FilterNode? RelationFilter = null,
    IReadOnlyList<string>? Fields = null,
    IReadOnlyList<ExprNode>? Args = null);

[JsonConverter(typeof(SortSpecJsonConverter))]
public sealed record SortSpec(
    string Field,
    SortDirection Direction = SortDirection.Asc,
    ExprNode? Expr = null);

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
    [property: JsonConverter(typeof(SelectEntriesJsonConverter))] IReadOnlyList<string>? Select = null,
    int Limit = 50,
    int Offset = 0,
    string? Cursor = null,
    bool IncludeTotal = true);

public sealed record AggregateMetric(
    string As,
    AggregateFunction Function,
    string? Field = null,
    ExprNode? Expr = null);

public sealed record AggregateRequest(
    FilterNode? Where = null,
    [property: JsonConverter(typeof(GroupByEntriesJsonConverter))] IReadOnlyList<string>? GroupBy = null,
    IReadOnlyList<AggregateMetric>? Metrics = null,
    bool Explain = false,
    AggregateNumbers Numbers = AggregateNumbers.Json,
    FilterNode? Having = null,
    IReadOnlyList<SortSpec>? Sort = null,
    int? Limit = null,
    string? Cursor = null)
{
    public bool UsesExpressions() =>
        GroupByEntries.HasExpressions(GroupBy) || Having is not null || Sort is { Count: > 0 } || Limit is not null || Cursor is not null
        || (Metrics?.Any(static m => m?.Expr is not null) ?? false);
}

[JsonConverter(typeof(StrictEnumConverter<TransactionOpKind>))]
public enum TransactionOpKind
{
    Create,
    Update,
    Upsert,
    Delete,
    Enqueue,
    Ack,
    Check,
    Publish,
}

public sealed record TransactionOperation(
    [property: JsonRequired] TransactionOpKind Op,
    string Collection,
    string? Id = null,
    JsonElement? Data = null,
    [property: Description("For Delete: a document that is not there is no error. The result item then has missing: true. Default false.")] bool IfExists = false,
    [property: Description("For Update, Upsert and Delete, and required for Check: the updatedAt you last read. When the document has another version, the whole transaction is refused with 412. Checked on the receiving server before any operation runs.")] string? IfUpdatedAt = null)
{
    [JsonIgnore] public string? QueueTenant { get; init; }
}

public sealed record TransactionRequest(
    IReadOnlyList<TransactionOperation> Operations,
    [property: Description("Send false to leave the written documents out of the response. Default true.")] bool ReturnDocuments = true)
{
    public IReadOnlyList<TransactionOperation>? Prepare { get; init; }
    public Guid? CommitTicket { get; init; }
}

[JsonConverter(typeof(StoredDocumentJsonConverter))]
public sealed record StoredDocument(
    string Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonConverter(typeof(DocumentDataJsonConverter))] IReadOnlyDictionary<string, JsonElement> Data)
{
    [Description("Only in search answers that ask for scores: how well the document matches, higher is better.")]
    public double? Score { get; init; }

    internal bool IsHitOnly { get; private init; }

    internal static StoredDocument Hit(string id, double score) => new(id, default, default, EmptyData) { Score = score, IsHitOnly = true };

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyData = new Dictionary<string, JsonElement>();

    public bool Equals(StoredDocument? other) =>
        other is not null
        && string.Equals(Id, other.Id, StringComparison.Ordinal)
        && CreatedAt.Equals(other.CreatedAt)
        && UpdatedAt.Equals(other.UpdatedAt)
        && Nullable.Equals(Score, other.Score)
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
    [property: JsonConverter(typeof(AggregateRowsJsonConverter))] IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> Rows,
    ReadPlan? Plan = null,
    AggregateNumbers Numbers = AggregateNumbers.Json,
    string? NextCursor = null);

public sealed record TransactionResultItem(
    TransactionOpKind Op,
    string Collection,
    string Id,
    StoredDocument? Document,
    [property: Description("True for a Delete with ifExists that found no document. Left out otherwise.")] bool Missing = false,
    [property: Description("With returnDocuments: false, the version of the written document, to send as ifUpdatedAt or expectedUpdatedAt. Left out otherwise.")] DateTimeOffset? UpdatedAt = null);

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

    public static bool TryWriteDirect(IBufferWriter<byte> destination, TransactionResponse value, bool ignoreNull = true)
    {
        if (value is not { Results: { } results } || !CanWriteDirect(results))
        {
            return false;
        }

        WriteDirect(destination, results, ignoreNull);
        return true;
    }

    public override void Write(Utf8JsonWriter writer, TransactionResponse value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        var camelCase = ReferenceEquals(options.PropertyNamingPolicy, JsonNamingPolicy.CamelCase);
        var ignoreNull = StoredDocumentJsonConverter.IgnoreNull(options);
        if (camelCase && !options.WriteIndented && value.Results is { } results && CanWriteDirect(results))
        {
            var buf = EngineJson.AcquireBuffer();
            try
            {
                WriteDirect(buf, results, ignoreNull);
                writer.WriteRawValue(buf.WrittenSpan, skipInputValidation: true);
            }
            finally
            {
                EngineJson.ReleaseBuffer(buf);
            }

            return;
        }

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

    private static bool CanWriteDirect(IReadOnlyList<TransactionResultItem> results)
    {
        for (var i = 0; i < results.Count; i++)
        {
            var item = results[i];
            if (item is null || (uint)item.Op > (uint)TransactionOpKind.Check)
            {
                return false;
            }

            if (item.Collection is { } col && col.AsSpan().ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars))
            {
                return false;
            }

            if (item.Id is { } id && id.AsSpan().ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars))
            {
                return false;
            }

            if (item.Document is { } doc && !StoredDocumentJsonConverter.CanWriteDocumentDirect(doc))
            {
                return false;
            }
        }

        return true;
    }

    private static void WriteDirect(IBufferWriter<byte> destination, IReadOnlyList<TransactionResultItem> results, bool ignoreNull)
    {
        var dst = destination.GetSpan(results.Count > 0 ? Math.Min(Math.Max(results.Count * 256, 512), 32768) : 32);
        "{\"results\":["u8.CopyTo(dst);
        var pos = 12;
        Span<byte> cachedTsBuf = stackalloc byte[35];
        DateTimeOffset cachedTs = default;
        var cachedTsLen = 0;

        for (var i = 0; i < results.Count; i++)
        {
            var item = results[i];
            var col = item.Collection;
            var id = item.Id;
            StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 160 + (col?.Length ?? 0) + (id?.Length ?? 0));
            if (i > 0)
            {
                dst[pos++] = (byte)',';
            }

            "{\"op\":\""u8.CopyTo(dst.Slice(pos));
            pos += 7;
            var opBytes = FormatTransactionOp(item.Op);
            opBytes.CopyTo(dst.Slice(pos));
            pos += opBytes.Length;
            dst[pos++] = (byte)'"';

            if (col is not null)
            {
                ",\"collection\":\""u8.CopyTo(dst.Slice(pos));
                pos += 15;
                if (col.Length > 0)
                {
                    Ascii.FromUtf16(col.AsSpan(), dst.Slice(pos, col.Length), out _);
                    pos += col.Length;
                }

                dst[pos++] = (byte)'"';
            }
            else if (!ignoreNull)
            {
                ",\"collection\":null"u8.CopyTo(dst.Slice(pos));
                pos += 18;
            }

            if (id is not null)
            {
                ",\"id\":\""u8.CopyTo(dst.Slice(pos));
                pos += 7;
                if (id.Length > 0)
                {
                    Ascii.FromUtf16(id.AsSpan(), dst.Slice(pos, id.Length), out _);
                    pos += id.Length;
                }

                dst[pos++] = (byte)'"';
            }
            else if (!ignoreNull)
            {
                ",\"id\":null"u8.CopyTo(dst.Slice(pos));
                pos += 10;
            }

            if (item.Missing)
            {
                ",\"missing\":true"u8.CopyTo(dst.Slice(pos));
                pos += 15;
            }

            if (item.UpdatedAt is { } version)
            {
                ",\"updatedAt\":"u8.CopyTo(dst.Slice(pos));
                pos += 13;
                pos += StoredDocumentJsonConverter.WriteCachedUtcTimestampQuoted(version, dst.Slice(pos), ref cachedTs, cachedTsBuf, ref cachedTsLen);
            }

            if (item.Document is { } doc)
            {
                ",\"document\":"u8.CopyTo(dst.Slice(pos));
                pos += 12;
                StoredDocumentJsonConverter.WriteDocumentDirect(destination, ref dst, ref pos, doc, ref cachedTs, cachedTsBuf, ref cachedTsLen);
                StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 1);
                dst[pos++] = (byte)'}';
            }
            else if (!ignoreNull)
            {
                ",\"document\":null}"u8.CopyTo(dst.Slice(pos));
                pos += 17;
            }
            else
            {
                dst[pos++] = (byte)'}';
            }
        }

        StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 2);
        dst[pos++] = (byte)']';
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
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
        var missing = false;
        DateTimeOffset? updatedAt = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new TransactionResultItem(op, collection!, id!, document, missing, updatedAt);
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
            else if (string.Equals(name, "missing", StringComparison.OrdinalIgnoreCase))
            {
                missing = reader.TokenType == JsonTokenType.True;
            }
            else if (string.Equals(name, "updatedAt", StringComparison.OrdinalIgnoreCase))
            {
                updatedAt = reader.TokenType == JsonTokenType.Null ? null : reader.GetDateTimeOffset();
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
            if (item.Missing)
            {
                writer.WriteBoolean("missing"u8, true);
            }

            if (item.UpdatedAt is { } version)
            {
                writer.WriteString("updatedAt"u8, version);
            }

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
            if (item.Missing)
            {
                writer.WriteBoolean(StoredDocumentJsonConverter.PropertyName(options, "Missing"), true);
            }

            if (item.UpdatedAt is { } version)
            {
                writer.WriteString(StoredDocumentJsonConverter.PropertyName(options, "UpdatedAt"), version);
            }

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
        TransactionOpKind.Enqueue => "Enqueue"u8,
        TransactionOpKind.Ack => "Ack"u8,
        TransactionOpKind.Publish => "Publish"u8,
        TransactionOpKind.Check => "Check"u8,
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

        if (string.Equals(text, "Enqueue", StringComparison.OrdinalIgnoreCase)) { return TransactionOpKind.Enqueue; }
        if (string.Equals(text, "Ack", StringComparison.OrdinalIgnoreCase)) { return TransactionOpKind.Ack; }
        if (string.Equals(text, "Publish", StringComparison.OrdinalIgnoreCase)) { return TransactionOpKind.Publish; }
        if (string.Equals(text, "Check", StringComparison.OrdinalIgnoreCase)) { return TransactionOpKind.Check; }
        throw new JsonException($"Invalid TransactionOpKind '{text}'.");
    }
}

public sealed class AggregateRowsJsonConverter : JsonConverter<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>
{
    public override IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ReadRows(ref reader);

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        WriteRows(writer, value);
    }

    internal static IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? ReadRows(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        if (reader.TokenType != JsonTokenType.StartArray) { throw new JsonException("Expected JSON array for AggregateResponse 'rows'."); }
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        while (true)
        {
            if (!reader.Read()) { throw new JsonException("Unexpected end of JSON in AggregateResponse 'rows'."); }
            if (reader.TokenType == JsonTokenType.EndArray) { return rows; }
            rows.Add(DocumentDataJsonConverter.ReadData(ref reader)!);
        }
    }

    internal static void WriteRows(Utf8JsonWriter writer, IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> value)
    {
        writer.WriteStartArray();
        for (var i = 0; i < value.Count; i++)
        {
            var row = value[i];
            if (row is null) { writer.WriteNullValue(); }
            else if (row is RawJsonDocumentData raw) { writer.WriteRawValue(raw.Utf8Json, skipInputValidation: true); }
            else
            {
                writer.WriteStartObject();
                foreach (var field in row) { writer.WritePropertyName(field.Key); field.Value.WriteTo(writer); }
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
    }
}
