using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Hosting;

public sealed record AppDatabaseLocation(string Id, string EngineKey);
public readonly union AppLocationResult(AppDatabaseLocation, HostingError);
public delegate ValueTask<AppLocationResult> ResolveAppDatabase(AppKey key, string name, CancellationToken ct);
public sealed record AppCondition(string Field, string Op, JsonElement? Value = null);
public sealed record AppOrder(string Field, bool Descending = false);
public sealed record AppQuery(string Collection, string? Field = null, string? Value = null,
    int Limit = 20, int Offset = 0, string? Id = null,
    IReadOnlyList<AppCondition>? Where = null, IReadOnlyList<AppOrder>? Sort = null, string? Cursor = null,
    bool Count = false, string? Search = null, IReadOnlyList<string>? GroupBy = null, IReadOnlyList<AppMetric>? Metrics = null);
public sealed record AppMetric(string As, string Function, string? Field = null);
public sealed record AppWrite(string Op, string Collection, string Id, JsonElement? Data = null, string? Expected = null);
public sealed record AppDocument(string Id, string UpdatedAt, IReadOnlyDictionary<string, JsonElement> Data);
public sealed record AppDocuments(string Collection, IReadOnlyList<AppDocument> Rows, bool HasMore, string? Next = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Count = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? Groups = null);
public sealed record AppRead(AppDocuments Documents, string DatabaseKey);
public readonly union AppReadResult(AppRead, HostingError);
public sealed record AppReads(IReadOnlyList<AppDocuments> Results, string DatabaseKey);
public readonly union AppReadsResult(AppReads, HostingError);

public sealed partial class AppDocumentStore(DocumentEngine engine, HostingDatabase hosting, AppQuota quota, ResolveAppDatabase? resolve = null,
    CheckPersonalAppDatabase? checkPersonal = null, ResolvePersonalAppDatabase? resolvePersonal = null)
{
    public const int MaxQueries = 4;
    public const int MaxConditions = 8;
    public const int MaxSorts = 3;
    public const int MaxListValues = 20;
    public const int MaxValueChars = 512;
    public const int MaxCursorChars = 1024;

    private static readonly HostingError Unavailable = new(409, "database_unavailable", "The release needs its original project database.");
    private static readonly HostingError Missing = new(404, "collection_not_found", "Create the collection in the connected database first.");
    private static readonly HostingError InvalidQuery = HostingError.Invalid(
        "Use a valid document id or a page of 1 to 50 documents with up to 8 conditions and 3 sort fields.");
    private static readonly HostingError TooLarge = HostingError.Invalid("Use a smaller document page. A result may contain up to 128 KiB.");

    private static readonly FrozenDictionary<string, FilterOperator> Operators = new Dictionary<string, FilterOperator>(StringComparer.Ordinal)
    {
        ["eq"] = FilterOperator.Eq,
        ["neq"] = FilterOperator.Neq,
        ["gt"] = FilterOperator.Gt,
        ["gte"] = FilterOperator.Gte,
        ["lt"] = FilterOperator.Lt,
        ["lte"] = FilterOperator.Lte,
        ["in"] = FilterOperator.In,
        ["notIn"] = FilterOperator.NotIn,
        ["startsWith"] = FilterOperator.StartsWith,
        ["contains"] = FilterOperator.Contains,
        ["iContains"] = FilterOperator.IContains,
        ["arrayContains"] = FilterOperator.ArrayContains,
        ["isNull"] = FilterOperator.IsNull,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public ValueTask<AppLocationResult> ResolveAsync(AppKey key, string name, CancellationToken ct)
    {
        if (AppPersonalDatabase.IsSelector(name))
        {
            return CheckPersonalAsync(key, ct);
        }
        if (!Identifiers.IsValidName(name))
        {
            return ValueTask.FromResult<AppLocationResult>(HostingError.Invalid("Use a valid project database name."));
        }
        if (resolve is not null)
        {
            return resolve(key, name, ct);
        }
        return hosting.LinkProjects
            ? ValueTask.FromResult<AppLocationResult>(Unavailable)
            : ValueTask.FromResult<AppLocationResult>(new AppDatabaseLocation(name, $"local_{key.Id}_{name}"));
    }

    private async ValueTask<AppLocationResult> CheckPersonalAsync(AppKey key, CancellationToken ct)
    {
        if (checkPersonal is null)
        {
            return hosting.LinkProjects ? Unavailable : new AppDatabaseLocation(AppPersonalDatabase.Selector, "");
        }
        return await checkPersonal(key, ct) switch
        {
            HostingSuccess => new AppDatabaseLocation(AppPersonalDatabase.Selector, ""),
            HostingError error => error,
        };
    }

    private async ValueTask<AppLocationResult> LocateAsync(AppKey key, AppDatabase database, string userId, bool write, CancellationToken ct)
    {
        if (AppPersonalDatabase.IsSelector(database.Name))
        {
            if (!AppPersonalDatabase.IsBinding(database))
            {
                return Unavailable;
            }
            if (!AppFiles.IsId(userId))
            {
                return AppPersonalDatabase.SignInRequired;
            }
            if (resolvePersonal is not null)
            {
                return await resolvePersonal(key, userId, write, ct);
            }
            return hosting.LinkProjects
                ? Unavailable
                : new AppDatabaseLocation(AppPersonalDatabase.Selector, AppPersonalDatabase.LocalKey(key, userId));
        }
        return await ResolveAsync(key, database.Name, ct) switch
        {
            AppDatabaseLocation location when location.Id == database.Id => location,
            AppDatabaseLocation => Unavailable,
            HostingError error => error,
        };
    }

    internal async ValueTask<AppReadResult> ReadAsync(AppKey key, AppDatabase? database, string userId, AppQuery query, CancellationToken ct) =>
        await ReadManyAsync(key, database, userId, [query], ct) switch
        {
            AppReads reads => new AppRead(reads.Results[0], reads.DatabaseKey),
            HostingError error => error,
        };

    internal async ValueTask<AppReadsResult> ReadManyAsync(AppKey key, AppDatabase? database, string userId, IReadOnlyList<AppQuery> queries, CancellationToken ct)
    {
        if (database is null)
        {
            return Unavailable;
        }
        if (queries is not { Count: > 0 and <= MaxQueries })
        {
            return HostingError.Invalid("Request 1 to 4 document queries at a time.");
        }
        var requests = new QueryRequest?[queries.Count];
        for (var i = 0; i < queries.Count; i++)
        {
            if (queries[i] is not { } query || !IsValid(query))
            {
                return queries[i] is { } computed && IsComputed(computed) ? InvalidComputed : InvalidQuery;
            }
            if (query.Id is null)
            {
                if (Compile(query) is not { } request)
                {
                    return InvalidQuery;
                }
                requests[i] = request;
            }
        }
        return await LocateAsync(key, database, userId, false, ct) switch
        {
            AppDatabaseLocation location => await ReadPagesAsync(location.EngineKey, queries, requests, ct),
            HostingError error => error,
        };
    }

    private static bool IsValid(AppQuery query)
    {
        if (!Identifiers.IsValidName(query.Collection) || query.Limit is < 1 or > 50 || query.Offset is < 0 or > 100000
            || (query.Field is null) != (query.Value is null) || query.Value?.Length > MaxValueChars
            || query.Field is not null && !Identifiers.IsValidFieldPath(query.Field)
            || query.Where is { Count: > MaxConditions } || query.Sort is { Count: > MaxSorts }
            || query.Cursor is not null && (query.Cursor.Length is 0 or > MaxCursorChars || query.Offset != 0
                || query.Cursor.AsSpan().ContainsAnyExceptInRange((char)0x21, (char)0x7e))
            || !IsValidComputed(query))
        {
            return false;
        }
        if (query.Id is not null)
        {
            return Identifiers.IsValidDocumentId(query.Id) && query.Field is null && query.Offset == 0
                && query.Where is null && query.Sort is null && query.Cursor is null;
        }
        if ((query.Field is null ? 0 : 1) + (query.Where?.Count ?? 0) > MaxConditions)
        {
            return false;
        }
        foreach (var order in query.Sort ?? [])
        {
            if (order is null || !Identifiers.IsValidFieldPath(order.Field))
            {
                return false;
            }
        }
        return query.Sort is null || query.Sort.Select(x => x.Field).Distinct(StringComparer.Ordinal).Count() == query.Sort.Count;
    }

    private static QueryRequest? Compile(AppQuery query)
    {
        var filters = new List<FilterNode>();
        if (query.Field is not null)
        {
            filters.Add(new FilterNode(FilterOperator.Eq, query.Field, JsonSerializer.SerializeToElement(query.Value, HostingJson.Options)));
        }
        foreach (var condition in query.Where ?? [])
        {
            if (Condition(condition) is not { } node)
            {
                return null;
            }
            filters.Add(node);
        }
        var where = filters.Count switch
        {
            0 => null,
            1 => filters[0],
            _ => new FilterNode(FilterOperator.And, Children: filters),
        };
        var paged = query.Where is not null || query.Sort is not null || query.Cursor is not null;
        var sort = query.Sort is { Count: > 0 } orders
            ? orders.Select(x => new SortSpec(x.Field, x.Descending ? SortDirection.Desc : SortDirection.Asc)).ToArray()
            : [new SortSpec("id")];
        return new QueryRequest(Where: where, Sort: sort, Limit: paged ? query.Limit : query.Limit + 1,
            Offset: query.Offset, Cursor: query.Cursor, IncludeTotal: false);
    }

    private static FilterNode? Condition(AppCondition? condition)
    {
        if (condition is null || !Identifiers.IsValidFieldPath(condition.Field)
            || !Operators.TryGetValue(condition.Op, out var op))
        {
            return null;
        }
        var value = condition.Value;
        var valid = op switch
        {
            FilterOperator.IsNull => value is null or { ValueKind: JsonValueKind.True or JsonValueKind.False },
            FilterOperator.In or FilterOperator.NotIn => value is { ValueKind: JsonValueKind.Array } list
                && list.GetArrayLength() is > 0 and <= MaxListValues && list.EnumerateArray().All(IsScalar),
            FilterOperator.StartsWith or FilterOperator.Contains or FilterOperator.IContains =>
                value is { ValueKind: JsonValueKind.String } text && text.GetString()!.Length is > 0 and <= MaxValueChars,
            _ => value is { } scalar && IsScalar(scalar),
        };
        return valid ? new FilterNode(op, condition.Field, value) : null;
    }

    private static bool IsScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Length <= MaxValueChars,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => true,
        _ => false,
    };

    private async ValueTask<AppReadsResult> ReadPagesAsync(string db, IReadOnlyList<AppQuery> queries, QueryRequest?[] requests, CancellationToken ct)
    {
        var results = new AppDocuments[queries.Count];
        var bytes = 0L;
        for (var i = 0; i < queries.Count; i++)
        {
            var outcome = requests[i] is { } request
                ? IsComputed(queries[i]) ? await ComputeAsync(db, queries[i], request.Where, ct) : await QueryPageAsync(db, queries[i], request, ct)
                : await FindAsync(db, queries[i], ct);
            if (outcome is not AppDocuments page)
            {
                return outcome is HostingError error ? error : HostingError.Storage();
            }
            var remaining = HostingLimits.MaxStateBytes - bytes;
            var pageBytes = SerializedLength(page);
            if (pageBytes > remaining)
            {
                if (requests[i] is not { } queryRequest || IsComputed(queries[i]) || page.Rows.Count <= 1)
                {
                    return TooLarge;
                }
                var shrunk = await ShrinkPageToBudgetAsync(db, queries[i], queryRequest, page, remaining, ct);
                if (shrunk is not AppDocuments fitted)
                {
                    return shrunk is HostingError error ? error : HostingError.Storage();
                }
                page = fitted;
                pageBytes = SerializedLength(page);
                if (pageBytes > remaining)
                {
                    return TooLarge;
                }
            }
            results[i] = page;
            bytes += pageBytes;
        }
        return new AppReads(results, db);
    }

    private static int SerializedLength(AppDocuments page) =>
        JsonSerializer.SerializeToUtf8Bytes(page, HostingJson.Options).Length;

    private async ValueTask<PageResult> ShrinkPageToBudgetAsync(
        string db, AppQuery query, QueryRequest request, AppDocuments initial, long budgetBytes, CancellationToken ct)
    {
        const long EnvelopeReserveBytes = 256 + MaxCursorChars;
        var rowLimit = EstimateRowLimit(initial.Rows, Math.Max(0, budgetBytes - EnvelopeReserveBytes));
        var paged = request.Limit == query.Limit;
        while (rowLimit >= 1)
        {
            var resizedQuery = query with { Limit = rowLimit };
            var resizedRequest = request with { Limit = paged ? rowLimit : rowLimit + 1 };
            var outcome = await QueryPageAsync(db, resizedQuery, resizedRequest, ct);
            if (outcome is not AppDocuments candidate)
            {
                return outcome;
            }
            if (SerializedLength(candidate) <= budgetBytes)
            {
                return candidate;
            }
            if (rowLimit == 1)
            {
                return TooLarge;
            }
            rowLimit = Math.Min(rowLimit - 1, Math.Max(1, rowLimit / 2));
        }
        return TooLarge;
    }

    private static int EstimateRowLimit(IReadOnlyList<AppDocument> rows, long targetBytes)
    {
        var used = 0L;
        var count = 0;
        for (var i = 0; i < rows.Count - 1; i++)
        {
            var rowBytes = JsonSerializer.SerializeToUtf8Bytes(rows[i], HostingJson.Options).Length + 1;
            if (used + rowBytes > targetBytes)
            {
                break;
            }
            used += rowBytes;
            count++;
        }
        return Math.Max(1, count);
    }

    private readonly union PageResult(AppDocuments, HostingError);

    private async ValueTask<PageResult> FindAsync(string db, AppQuery query, CancellationToken ct) =>
        await engine.GetDocumentAsync(db, query.Collection, query.Id!, cancellationToken: ct) switch
        {
            StoredDocument item => Page(query, [item], false, null),
            DocumentNotFound => Page(query, [], false, null),
            CollectionNotFound => hosting.LinkProjects ? Missing : Page(query, [], false, null),
            EngineValidationFailure => HostingError.Invalid("Invalid document lookup."),
            StorageFailure => HostingError.Storage(),
        };

    private async ValueTask<PageResult> QueryPageAsync(string db, AppQuery query, QueryRequest request, CancellationToken ct)
    {
        var paged = request.Limit == query.Limit;
        return await engine.QueryAsync(db, query.Collection, request, ct) switch
        {
            QueryResponse page when paged => Page(query, page.Items,
                page.Items.Count >= query.Limit && page.NextCursor is not null, page.Items.Count >= query.Limit ? page.NextCursor : null),
            QueryResponse page => Page(query, page.Items, page.Items.Count > query.Limit, null),
            CollectionNotFound => hosting.LinkProjects ? Missing : Page(query, [], false, null),
            EngineValidationFailure => HostingError.Invalid("Invalid document query."),
            StorageFailure => HostingError.Storage(),
        };
    }

    private static PageResult Page(AppQuery query, IReadOnlyList<StoredDocument> items, bool hasMore, string? next)
    {
        if (next is { Length: > MaxCursorChars })
        {
            return TooLarge;
        }
        var rows = items.Take(query.Limit).Select(x => new AppDocument(
            x.Id, Version(x), x.Data)).ToArray();
        return new AppDocuments(query.Collection, rows, hasMore, hasMore ? next : null);
    }

    private static string Version(StoredDocument document) => document.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
}
