using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public sealed record Document(string Id, string CreatedAt, string UpdatedAt, JsonElement Data)
{
    public string this[string field] =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(field, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString()
            : "";

    public DecodedResult<T> Decode<T>(JsonTypeInfo<T> typeInfo) =>
        GuestJson.Deserialize(Data, typeInfo);

    internal static Document FromJson(JsonElement el) =>
        new(
            GuestJson.GetString(el, "id"),
            GuestJson.GetString(el, "createdAt"),
            GuestJson.GetString(el, "updatedAt"),
            GuestJson.GetElement(el, "data"));
}

public sealed record DocumentPage(IReadOnlyList<Document> Items, string? NextCursor, long? Total);
public sealed record BulkInsertResponse(int Count, IReadOnlyList<string> Ids);
public sealed record BulkCountResponse(int Count);
public sealed record TransactionResponse(IReadOnlyList<JsonElement> Results);
public sealed record TenantBinding(string TenantId, string ExternalId, string Database);

public readonly union DocumentResult(Document, HostError);
public readonly union OptionalDocumentResult(Document, NotFound, HostError);
public readonly union DocumentListResult(IReadOnlyList<Document?>, HostError);
public readonly union QueryResult(DocumentPage, HostError);
public readonly union BulkInsertResult(BulkInsertResponse, HostError);
public readonly union BulkCountResult(BulkCountResponse, HostError);
public readonly union TransactionResult(TransactionResponse, HostError);
public readonly union TenantResult(TenantBinding, HostError);

public sealed class DbFilter
{
    private readonly Action<Utf8JsonWriter> write;

    private DbFilter(Action<Utf8JsonWriter> write) => this.write = write;

    public static DbFilter Eq(string field, JsonValue value) => Field("Eq", field, value);
    public static DbFilter Neq(string field, JsonValue value) => Field("Neq", field, value);
    public static DbFilter Gt(string field, JsonValue value) => Field("Gt", field, value);
    public static DbFilter Gte(string field, JsonValue value) => Field("Gte", field, value);
    public static DbFilter Lt(string field, JsonValue value) => Field("Lt", field, value);
    public static DbFilter Lte(string field, JsonValue value) => Field("Lte", field, value);
    public static DbFilter Contains(string field, string value, bool ignoreCase = false) =>
        Field(ignoreCase ? "IContains" : "Contains", field, value);
    public static DbFilter StartsWith(string field, string value) => Field("StartsWith", field, value);
    public static DbFilter EndsWith(string field, string value) => Field("EndsWith", field, value);
    public static DbFilter ArrayContains(string field, JsonValue value) => Field("ArrayContains", field, value);
    public static DbFilter IsNull(string field, bool isNull = true) => Field("IsNull", field, isNull);
    public static DbFilter Exists(string field, bool exists = true) => Field("Exists", field, exists);

    public static DbFilter In(string field, params JsonValue[] values) => ArrayField("In", field, values);
    public static DbFilter NotIn(string field, params JsonValue[] values) => ArrayField("NotIn", field, values);

    public static DbFilter And(params DbFilter[] children) => Group("And", children);
    public static DbFilter Or(params DbFilter[] children) => Group("Or", children);
    public static DbFilter Not(DbFilter child) => Group("Not", [child]);

    internal void WriteTo(Utf8JsonWriter writer) => write(writer);

    private static DbFilter Field(string op, string field, JsonValue value) => new(w =>
    {
        w.WriteStartObject();
        w.WriteString("op", op);
        w.WriteString("field", field);
        w.WritePropertyName("value");
        value.WriteTo(w);
        w.WriteEndObject();
    });

    private static DbFilter ArrayField(string op, string field, JsonValue[] values)
    {
        var copy = values.ToArray();
        return new(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", op);
            w.WriteString("field", field);
            w.WriteStartArray("value");
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i].WriteTo(w);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private static DbFilter Group(string op, DbFilter[] children)
    {
        var copy = children.ToArray();
        return new(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", op);
            w.WriteStartArray("children");
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i].WriteTo(w);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }
}

public sealed class DbQuery
{
    private DbFilter? where;
    private readonly List<(string Field, bool Descending)> sort = [];
    private int? limit;
    private string? cursor;
    private string[]? select;
    private string[]? include;
    private bool includeTotal;

    public DbQuery Where(DbFilter filter)
    {
        where = filter;
        return this;
    }

    public DbQuery OrderBy(string field, bool descending = false)
    {
        sort.Add((field, descending));
        return this;
    }

    public DbQuery Limit(int value)
    {
        limit = value;
        return this;
    }

    public DbQuery Cursor(string? value)
    {
        cursor = string.IsNullOrEmpty(value) ? null : value;
        return this;
    }

    public DbQuery Select(params string[] fields)
    {
        select = fields;
        return this;
    }

    public DbQuery Include(params string[] relations)
    {
        include = relations;
        return this;
    }

    public DbQuery WithTotal(bool value = true)
    {
        includeTotal = value;
        return this;
    }

    internal void WriteProperties(Utf8JsonWriter writer)
    {
        if (where is not null)
        {
            writer.WritePropertyName("where");
            where.WriteTo(writer);
        }

        if (sort.Count > 0)
        {
            writer.WriteStartArray("sort");
            for (var i = 0; i < sort.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("field", sort[i].Field);
                writer.WriteString("direction", sort[i].Descending ? "desc" : "asc");
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (limit is { } l)
        {
            writer.WriteNumber("limit", l);
        }

        if (cursor is not null)
        {
            writer.WriteString("cursor", cursor);
        }

        if (select is { Length: > 0 })
        {
            writer.WriteStartArray("select");
            for (var i = 0; i < select.Length; i++)
            {
                writer.WriteStringValue(select[i]);
            }

            writer.WriteEndArray();
        }

        if (include is { Length: > 0 })
        {
            writer.WriteStartArray("include");
            for (var i = 0; i < include.Length; i++)
            {
                writer.WriteStringValue(include[i]);
            }

            writer.WriteEndArray();
        }

        if (includeTotal)
        {
            writer.WriteBoolean("total", true);
        }
    }
}

public sealed class DbTransactionBuilder
{
    private readonly List<Action<Utf8JsonWriter>> ops = [];

    public DbTransactionBuilder Insert<T>(string collection, T value, JsonTypeInfo<T> type, string? id = null) =>
        Insert(collection, w => JsonSerializer.Serialize(w, value, type), id);

    public DbTransactionBuilder Update<T>(string collection, string id, T value, JsonTypeInfo<T> type, string? expectedUpdatedAt = null) =>
        Update(collection, id, w => JsonSerializer.Serialize(w, value, type), expectedUpdatedAt);

    public DbTransactionBuilder Upsert<T>(string collection, string id, T value, JsonTypeInfo<T> type) =>
        Upsert(collection, id, w => JsonSerializer.Serialize(w, value, type));

    public DbTransactionBuilder Insert(string collection, Action<Utf8JsonWriter> writeData, string? id = null)
    {
        ops.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "insert");
            w.WriteString("collection", collection);
            if (id is not null)
            {
                w.WriteString("id", id);
            }

            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        });
        return this;
    }

    public DbTransactionBuilder Update(string collection, string id, Action<Utf8JsonWriter> writeData, string? expectedUpdatedAt = null)
    {
        ops.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "update");
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            if (expectedUpdatedAt is not null)
            {
                w.WriteString("expectedUpdatedAt", expectedUpdatedAt);
            }

            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        });
        return this;
    }

    public DbTransactionBuilder Upsert(string collection, string id, Action<Utf8JsonWriter> writeData)
    {
        ops.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "upsert");
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        });
        return this;
    }

    public DbTransactionBuilder Delete(string collection, string id, string? expectedUpdatedAt = null)
    {
        ops.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "delete");
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            if (expectedUpdatedAt is not null)
            {
                w.WriteString("expectedUpdatedAt", expectedUpdatedAt);
            }

            w.WriteEndObject();
        });
        return this;
    }

    internal void WriteOperations(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("operations");
        for (var i = 0; i < ops.Count; i++)
        {
            ops[i](writer);
        }

        writer.WriteEndArray();
    }
}

public sealed partial class DbClient
{
    private readonly string database;

    public bool TraceOperations { get; set; }
    public int RecordedSpans { get; private set; }

    private HostRawResult Call(Action<Utf8JsonWriter> write, [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        if (!TraceOperations) return GuestAbi.Call(HostModule.Db, write);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = GuestAbi.Call(HostModule.Db, write);
        if (Telemetry.RecordSpan("db." + operation, start, result is HostError) is HostRawOk) RecordedSpans++;
        return result;
    }

    public DbClient(string database = "main")
    {
        this.database = database;
    }

    public DbClient Database(string bindingName) => new(bindingName);
    public DbClient TenantDatabase() => new("tenant");

    public OptionalDocumentResult Get(string collection, string id, string[]? select = null, string[]? include = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "get");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            WriteStringArray(w, "select", select);
            WriteStringArray(w, "include", include);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ok.Result.ValueKind == JsonValueKind.Object
                ? Document.FromJson(ok.Result)
                : NotFound.Value,
            HostError err => err,
        };
    }

    public DocumentListResult GetMany(string collection, IReadOnlyList<string> ids, string[]? select = null, string[]? include = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "getMany");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WriteStartArray("ids");
            for (var i = 0; i < ids.Count; i++)
            {
                w.WriteStringValue(ids[i]);
            }

            w.WriteEndArray();
            WriteStringArray(w, "select", select);
            WriteStringArray(w, "include", include);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ParseNullableDocs(ok.Result),
            HostError err => err,
        };
    }

    public QueryResult Query(string collection, DbQuery? query = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "query");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            query?.WriteProperties(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ParsePage(ok.Result),
            HostError err => err,
        };
    }

    public DocumentResult Insert(string collection, Action<Utf8JsonWriter> writeData, string? id = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "insert");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            if (id is not null)
            {
                w.WriteString("id", id);
            }

            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => Document.FromJson(ok.Result),
            HostError err => err,
        };
    }

    public DocumentResult Insert<T>(string collection, T data, JsonTypeInfo<T> typeInfo, string? id = null) =>
        Insert(collection, w => JsonSerializer.Serialize(w, data, typeInfo), id);

    public DocumentResult Update(
        string collection,
        string id,
        Action<Utf8JsonWriter> writeData,
        bool replace = false,
        string? expectedUpdatedAt = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "update");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            if (replace)
            {
                w.WriteBoolean("replace", true);
            }

            if (expectedUpdatedAt is not null)
            {
                w.WriteString("expectedUpdatedAt", expectedUpdatedAt);
            }

            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => Document.FromJson(ok.Result),
            HostError err => err,
        };
    }

    public DocumentResult Update<T>(
        string collection,
        string id,
        T data,
        JsonTypeInfo<T> typeInfo,
        bool replace = false,
        string? expectedUpdatedAt = null) =>
        Update(collection, id, w => JsonSerializer.Serialize(w, data, typeInfo), replace, expectedUpdatedAt);

    public DocumentResult Upsert(string collection, string id, Action<Utf8JsonWriter> writeData)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "upsert");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => Document.FromJson(ok.Result),
            HostError err => err,
        };
    }

    public DocumentResult Upsert<T>(string collection, string id, T data, JsonTypeInfo<T> typeInfo) =>
        Upsert(collection, id, w => JsonSerializer.Serialize(w, data, typeInfo));

    public DeleteResult Delete(string collection, string id, string? expectedUpdatedAt = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "delete");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WriteString("id", id);
            if (expectedUpdatedAt is not null)
            {
                w.WriteString("expectedUpdatedAt", expectedUpdatedAt);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new DeletedFlag(GuestJson.GetBool(ok.Result, "deleted", true)),
            HostError err => err,
        };
    }

    public BulkInsertResult BulkInsert(string collection, Action<Utf8JsonWriter> writeItemsArray)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "bulkInsert");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WritePropertyName("items");
            writeItemsArray(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ParseBulkInsert(ok.Result),
            HostError err => err,
        };
    }

    public BulkCountResult BulkUpdate(string collection, DbFilter where, Action<Utf8JsonWriter> writeData)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "bulkUpdate");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WritePropertyName("where");
            where.WriteTo(w);
            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new BulkCountResponse(GuestJson.GetInt32(ok.Result, "count")),
            HostError err => err,
        };
    }

    public BulkCountResult BulkDelete(string collection, DbFilter where)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "bulkDelete");
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            w.WritePropertyName("where");
            where.WriteTo(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new BulkCountResponse(GuestJson.GetInt32(ok.Result, "count")),
            HostError err => err,
        };
    }

    public TransactionResult Transaction(DbTransactionBuilder builder)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "transaction");
            w.WriteString("database", database);
            builder.WriteOperations(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ParseTransaction(ok.Result),
            HostError err => err,
        };
    }

    public JsonResult Aggregate(string collection, Action<Utf8JsonWriter> writeBodyProperties) =>
        RawCollectionOp("aggregate", collection, writeBodyProperties);

    public JsonResult Search(string collection, Action<Utf8JsonWriter> writeBodyProperties) =>
        RawCollectionOp("search", collection, writeBodyProperties);

    public JsonResult VectorSearch(string collection, Action<Utf8JsonWriter> writeBodyProperties) =>
        RawCollectionOp("vectorSearch", collection, writeBodyProperties);

    public TenantResult Tenant(string? externalId = null)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "tenant");
            if (externalId is not null)
            {
                w.WriteString("externalId", externalId);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new TenantBinding(
                GuestJson.GetString(ok.Result, "tenantId"),
                GuestJson.GetString(ok.Result, "externalId"),
                GuestJson.GetString(ok.Result, "database", "tenant")),
            HostError err => err,
        };
    }

    private JsonResult RawCollectionOp(string op, string collection, Action<Utf8JsonWriter> writeBodyProperties)
    {
        return Call(w =>
        {
            w.WriteStartObject();
            w.WriteString("op", op);
            w.WriteString("database", database);
            w.WriteString("collection", collection);
            writeBodyProperties(w);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ok.Result,
            HostError err => err,
        };
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string name, string[]? values)
    {
        if (values is not { Length: > 0 })
        {
            return;
        }

        writer.WriteStartArray(name);
        for (var i = 0; i < values.Length; i++)
        {
            writer.WriteStringValue(values[i]);
        }

        writer.WriteEndArray();
    }

    private static IReadOnlyList<Document?> ParseNullableDocs(JsonElement el)
    {
        var list = new List<Document?>();
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                list.Add(item.ValueKind == JsonValueKind.Object ? Document.FromJson(item) : null);
            }
        }

        return list;
    }

    private static DocumentPage ParsePage(JsonElement el)
    {
        var items = new List<Document>();
        if (el.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    items.Add(Document.FromJson(item));
                }
            }
        }

        return new DocumentPage(
            items,
            GuestJson.GetOptionalString(el, "nextCursor"),
            GuestJson.GetOptionalInt64(el, "total"));
    }

    private static BulkInsertResponse ParseBulkInsert(JsonElement el)
    {
        var ids = new List<string>();
        if (el.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } id)
                {
                    ids.Add(id);
                }
            }
        }

        return new BulkInsertResponse(GuestJson.GetInt32(el, "count"), ids);
    }

    private static TransactionResponse ParseTransaction(JsonElement el)
    {
        var results = new List<JsonElement>();
        if (el.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                results.Add(item.Clone());
            }
        }

        return new TransactionResponse(results);
    }
}
