using System.Text.Json;

namespace TerraScale;

internal delegate T? WireRead<out T>(ReadOnlySpan<byte> utf8)
    where T : class;

internal static class StoredDocumentReader
{
    public static StoredDocument? ReadDocument(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        reader.Read();
        var document = ReadDocument(ref reader, utf8);
        End(ref reader);
        return document;
    }

    public static QueryResponse? ReadPage(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!Open(ref reader))
        {
            return null;
        }
        List<StoredDocument>? items = null;
        long total = 0;
        var limit = 0;
        var offset = 0;
        string? nextCursor = null;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("items"u8))
            {
                items = ReadDocuments(ref reader, utf8);
            }
            else if (reader.ValueTextEquals("total"u8))
            {
                total = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("limit"u8))
            {
                limit = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("offset"u8))
            {
                offset = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("nextCursor"u8))
            {
                nextCursor = ReadText(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        End(ref reader);
        return new QueryResponse(items!, total, limit, offset) { NextCursor = nextCursor };
    }

    public static BulkInsertResponse? ReadBulkInsert(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!Open(ref reader))
        {
            return null;
        }
        List<StoredDocument>? items = null;
        var count = 0;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("items"u8))
            {
                items = ReadDocuments(ref reader, utf8);
            }
            else if (reader.ValueTextEquals("count"u8))
            {
                count = ReadInt32(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        End(ref reader);
        return new BulkInsertResponse(items!, count);
    }

    public static SearchHits? ReadHits(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!Open(ref reader))
        {
            return null;
        }
        List<SearchHit>? items = null;
        long total = 0;
        var limit = 0;
        var offset = 0;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("items"u8))
            {
                items = null;
                if (WireReader.Advance(ref reader) == JsonTokenType.Null)
                {
                    continue;
                }
                WireReader.Expect(ref reader, JsonTokenType.StartArray);
                items = [];
                while (WireReader.Advance(ref reader) != JsonTokenType.EndArray)
                {
                    items.Add(ReadHit(ref reader)!);
                }
            }
            else if (reader.ValueTextEquals("total"u8))
            {
                total = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("limit"u8))
            {
                limit = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("offset"u8))
            {
                offset = ReadInt32(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        End(ref reader);
        return new SearchHits(items!, total, limit, offset);
    }

    public static TransactionResponse? ReadTransaction(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!Open(ref reader))
        {
            return null;
        }
        List<TransactionResultItem>? results = null;
        while (WireReader.NextProperty(ref reader))
        {
            if (!reader.ValueTextEquals("results"u8))
            {
                reader.Skip();
                continue;
            }
            results = null;
            if (WireReader.Advance(ref reader) == JsonTokenType.Null)
            {
                continue;
            }
            WireReader.Expect(ref reader, JsonTokenType.StartArray);
            results = [];
            string? collection = null;
            while (WireReader.Advance(ref reader) != JsonTokenType.EndArray)
            {
                results.Add(ReadResult(ref reader, utf8, ref collection)!);
            }
        }
        End(ref reader);
        return new TransactionResponse(results!);
    }

    private static TransactionResultItem? ReadResult(ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8, ref string? lastCollection)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        var op = default(TransactionOpKind);
        string? collection = null;
        string? id = null;
        StoredDocument? document = null;
        DateTimeOffset? updatedAt = null;
        var missing = false;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("op"u8))
            {
                WireReader.Advance(ref reader);
                op = ReadOp(ref reader);
            }
            else if (reader.ValueTextEquals("collection"u8))
            {
                if (WireReader.Advance(ref reader) == JsonTokenType.String && lastCollection is not null && reader.ValueTextEquals(lastCollection))
                {
                    collection = lastCollection;
                    continue;
                }
                collection = lastCollection = CurrentText(ref reader);
            }
            else if (reader.ValueTextEquals("id"u8))
            {
                id = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("document"u8))
            {
                WireReader.Advance(ref reader);
                document = ReadDocument(ref reader, utf8);
            }
            else if (reader.ValueTextEquals("updatedAt"u8))
            {
                updatedAt = WireReader.Advance(ref reader) == JsonTokenType.Null ? null : WireReader.ReadInstant(ref reader);
            }
            else if (reader.ValueTextEquals("missing"u8))
            {
                missing = WireReader.Advance(ref reader) switch
                {
                    JsonTokenType.True => true,
                    JsonTokenType.False or JsonTokenType.Null => false,
                    var token => throw new JsonException($"Expected a boolean but found {token}."),
                };
            }
            else
            {
                reader.Skip();
            }
        }
        return new TransactionResultItem(op, collection!, id!, document) { UpdatedAt = updatedAt, Missing = missing };
    }

    private static TransactionOpKind ReadOp(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            if (reader.ValueTextEquals("Upsert"u8))
            {
                return TransactionOpKind.Upsert;
            }
            if (reader.ValueTextEquals("Update"u8))
            {
                return TransactionOpKind.Update;
            }
            if (reader.ValueTextEquals("Create"u8))
            {
                return TransactionOpKind.Create;
            }
            if (reader.ValueTextEquals("Delete"u8))
            {
                return TransactionOpKind.Delete;
            }
            if (reader.ValueTextEquals("Check"u8))
            {
                return TransactionOpKind.Check;
            }
        }
        return JsonSerializer.Deserialize(ref reader, SdkWireJsonContext.Default.TransactionOpKind);
    }

    private static SearchHit? ReadHit(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        string? id = null;
        double score = 0;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("id"u8))
            {
                id = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("score"u8))
            {
                WireReader.Advance(ref reader);
                score = ReadDouble(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        return new SearchHit(id!, score);
    }

    private static List<StoredDocument>? ReadDocuments(ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8)
    {
        if (WireReader.Advance(ref reader) == JsonTokenType.Null)
        {
            return null;
        }
        WireReader.Expect(ref reader, JsonTokenType.StartArray);
        List<StoredDocument> items = [];
        while (WireReader.Advance(ref reader) != JsonTokenType.EndArray)
        {
            items.Add(ReadDocument(ref reader, utf8)!);
        }
        return items;
    }

    private static StoredDocument? ReadDocument(ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        string? id = null;
        DateTimeOffset createdAt = default;
        DateTimeOffset updatedAt = default;
        double? score = null;
        LazyJsonObjectDictionary? data = null;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("id"u8))
            {
                id = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("createdAt"u8))
            {
                WireReader.Advance(ref reader);
                createdAt = WireReader.ReadInstant(ref reader);
            }
            else if (reader.ValueTextEquals("updatedAt"u8))
            {
                WireReader.Advance(ref reader);
                updatedAt = WireReader.ReadInstant(ref reader);
            }
            else if (reader.ValueTextEquals("score"u8))
            {
                score = WireReader.Advance(ref reader) == JsonTokenType.Null ? null : ReadDouble(ref reader);
            }
            else if (reader.ValueTextEquals("data"u8))
            {
                data = null;
                if (WireReader.Advance(ref reader) == JsonTokenType.Null)
                {
                    continue;
                }
                WireReader.Expect(ref reader, JsonTokenType.StartObject);
                var start = checked((int)reader.TokenStartIndex);
                reader.Skip();
                data = new LazyJsonObjectDictionary(utf8[start..checked((int)reader.BytesConsumed)].ToArray());
            }
            else
            {
                reader.Skip();
            }
        }
        return new StoredDocument(id!, createdAt, updatedAt, data!) { Score = score };
    }

    private static bool Open(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType == JsonTokenType.Null)
        {
            End(ref reader);
            return false;
        }
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        return true;
    }

    private static void End(ref Utf8JsonReader reader)
    {
        if (reader.Read())
        {
            throw new JsonException($"Expected the end of the answer but found {reader.TokenType}.");
        }
    }

    private static string? ReadText(ref Utf8JsonReader reader)
    {
        WireReader.Advance(ref reader);
        return CurrentText(ref reader);
    }

    private static string? CurrentText(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Null ? null : WireReader.ReadString(ref reader);

    private static long ReadNumber(ref Utf8JsonReader reader)
    {
        WireReader.Advance(ref reader);
        return WireReader.ReadInt64(ref reader);
    }

    private static int ReadInt32(ref Utf8JsonReader reader)
    {
        var value = ReadNumber(ref reader);
        return value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new JsonException("Expected a 32-bit integer number.");
    }

    private static double ReadDouble(ref Utf8JsonReader reader)
    {
        WireReader.Expect(ref reader, JsonTokenType.Number);
        return reader.TryGetDouble(out var value) ? value : throw new JsonException("Expected a number.");
    }
}
