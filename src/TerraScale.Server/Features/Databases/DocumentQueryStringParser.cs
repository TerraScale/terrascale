using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct DocumentQueryInvalid(string Message);

public readonly union DocumentQueryParseOutcome(QueryRequest, DocumentQueryInvalid);

public readonly union DocumentSearchParseOutcome(SearchRequest, DocumentQueryInvalid);

public sealed record DocumentReadOptions(IReadOnlyList<IncludeSpec>? Include, IReadOnlyList<string>? Select)
{
    public static readonly DocumentReadOptions Empty = new(null, null);
}

public readonly union DocumentReadParseOutcome(DocumentReadOptions, DocumentQueryInvalid);

public static class DocumentQueryStringParser
{
    public const int MaxWhereLength = 16_384;

    private readonly record struct Absent;

    private readonly record struct TextValue(string Value);

    private readonly union TextParse(TextValue, Absent, DocumentQueryInvalid);

    public static DocumentQueryParseOutcome ParseQuery(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var request = new QueryRequest();
        var invalid = Int(query, "limit", value => request = request with { Limit = value })
            ?? Int(query, "offset", value => request = request with { Offset = value })
            ?? Text(query, "cursor", value => request = request with { Cursor = value })
            ?? Bool(query, "includeTotal", value => request = request with { IncludeTotal = value })
            ?? Sort(query, value => request = request with { Sort = value })
            ?? Include(query, value => request = request with { Include = value })
            ?? Select(query, value => request = request with { Select = value })
            ?? Where(query, value => request = request with { Where = value });
        if (invalid is { } failed)
        {
            return failed;
        }

        return request;
    }

    public static DocumentQueryParseOutcome ParseQuery(ListDocumentsRequest query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrEmpty(query.Cursor)
            && string.IsNullOrEmpty(query.Sort)
            && string.IsNullOrEmpty(query.Include)
            && string.IsNullOrEmpty(query.Select)
            && string.IsNullOrEmpty(query.Where))
        {
            return new QueryRequest(
                Limit: query.Limit ?? 50,
                Offset: query.Offset ?? 0,
                IncludeTotal: query.IncludeTotal ?? true);
        }

        var request = new QueryRequest();
        request = request with
        {
            Limit = query.Limit ?? request.Limit,
            Offset = query.Offset ?? request.Offset,
            IncludeTotal = query.IncludeTotal ?? request.IncludeTotal,
        };
        var invalid = Optional(query.Cursor, raw => Applied(() => request = request with { Cursor = raw }))
            ?? Optional(query.Sort, raw => CollectSorts(raw, value => request = request with { Sort = value }))
            ?? Optional(query.Include, raw => CollectIncludes(raw, value => request = request with { Include = value }))
            ?? Optional(query.Select, raw => CollectFields(raw, value => request = request with { Select = value }))
            ?? Optional(query.Where, raw => ParseWhere(raw, value => request = request with { Where = value }));
        if (invalid is { } failed)
        {
            return failed;
        }

        return request;
    }

    public static DocumentQueryParseOutcome ParseCount(CountDocumentsRequest query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var request = new QueryRequest();
        var invalid = Optional(query.Where, raw => ParseWhere(raw, value => request = request with { Where = value }));
        if (invalid is { } failed)
        {
            return failed;
        }

        return request;
    }

    public static DocumentSearchParseOutcome ParseSearch(SearchDocumentsGetRequest query, IQueryCollection supplied)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(supplied);
        if (supplied.ContainsKey("cursor"))
        {
            return new DocumentQueryInvalid("cursor is not supported for search; page with offset instead.");
        }

        if (supplied.ContainsKey("sort"))
        {
            return new DocumentQueryInvalid("sort is not supported for search; results are ranked by relevance.");
        }

        var request = new SearchRequest(query.Q ?? query.Query ?? string.Empty);
        request = request with
        {
            Limit = query.Limit ?? request.Limit,
            Offset = query.Offset ?? request.Offset,
            IncludeTotal = query.IncludeTotal ?? request.IncludeTotal,
            Scores = query.Scores ?? request.Scores,
            IdsOnly = query.IdsOnly ?? request.IdsOnly,
        };
        var invalid = Optional(query.Include, raw => CollectIncludes(raw, value => request = request with { Include = value }))
            ?? Optional(query.Select, raw => CollectFields(raw, value => request = request with { Select = value }))
            ?? Optional(query.Match, raw => ParseMatch(raw, value => request = request with { Match = value }))
            ?? Optional(query.Languages, raw => ParseLanguages(raw, value => request = request with { Languages = value }))
            ?? Optional(query.Where, raw => ParseWhere(raw, value => request = request with { Where = value }));
        if (invalid is { } failed)
        {
            return failed;
        }

        return request;
    }

    private static DocumentQueryInvalid? ParseMatch(string raw, Action<SearchMatch> apply)
    {
        if (string.Equals(raw, "all", StringComparison.OrdinalIgnoreCase)) { return Applied(() => apply(SearchMatch.All)); }
        return string.Equals(raw, "any", StringComparison.OrdinalIgnoreCase)
            ? Applied(() => apply(SearchMatch.Any))
            : new DocumentQueryInvalid("match must be all or any.");
    }

    private static DocumentQueryInvalid? ParseLanguages(string raw, Action<IReadOnlyList<SearchLanguage>> apply)
    {
        var languages = new List<SearchLanguage>();
        foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, "pt", StringComparison.OrdinalIgnoreCase)) { languages.Add(SearchLanguage.Pt); }
            else if (string.Equals(part, "en", StringComparison.OrdinalIgnoreCase)) { languages.Add(SearchLanguage.En); }
            else { return new DocumentQueryInvalid("languages accepts pt and en, separated by a comma."); }
        }
        return Applied(() => apply(languages));
    }

    public static DocumentReadParseOutcome ParseRead(GetDocumentRequest query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrEmpty(query.Include))
        {
            return string.IsNullOrEmpty(query.Select) || Entries(query.Select) is not { Length: > 0 } fields
                ? DocumentReadOptions.Empty
                : new DocumentReadOptions(null, fields);
        }

        return ParseReadWithIncludes(query.Include, query.Select);
    }

    private static DocumentReadParseOutcome ParseReadWithIncludes(string relations, string? fields)
    {
        IReadOnlyList<IncludeSpec>? include = null;
        if (CollectIncludes(relations, value => include = value) is { } failed)
        {
            return failed;
        }

        return new DocumentReadOptions(include, !string.IsNullOrEmpty(fields) && Entries(fields) is { Length: > 0 } select ? select : null);
    }

    private static TextParse Single(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out var values) || StringValues.IsNullOrEmpty(values))
        {
            return new Absent();
        }

        return values.Count > 1
            ? new DocumentQueryInvalid($"{name} may only be specified once.")
            : new TextValue(values.ToString());
    }

    private static DocumentQueryInvalid? Optional(string? raw, Func<string, DocumentQueryInvalid?> parse) =>
        string.IsNullOrEmpty(raw) ? null : parse(raw);

    private static DocumentQueryInvalid? Applied(Action apply)
    {
        apply();
        return null;
    }

    private static DocumentQueryInvalid? Added<T>(List<T> items, T item)
    {
        items.Add(item);
        return null;
    }

    private static DocumentQueryInvalid? Text(IQueryCollection query, string name, Action<string> apply) => Single(query, name) switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => Applied(() => apply(text.Value)),
    };

    private static DocumentQueryInvalid? Int(IQueryCollection query, string name, Action<int> apply) => Single(query, name) switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => int.TryParse(text.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Applied(() => apply(value))
            : new DocumentQueryInvalid($"{name} must be an integer."),
    };

    private static DocumentQueryInvalid? Bool(IQueryCollection query, string name, Action<bool> apply) => Single(query, name) switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => bool.TryParse(text.Value, out var value)
            ? Applied(() => apply(value))
            : new DocumentQueryInvalid($"{name} must be true or false."),
    };

    private static DocumentQueryInvalid? Sort(IQueryCollection query, Action<IReadOnlyList<SortSpec>> apply) => Single(query, "sort") switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => CollectSorts(text.Value, apply),
    };

    private static DocumentQueryInvalid? Include(IQueryCollection query, Action<IReadOnlyList<IncludeSpec>> apply) => Single(query, "include") switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => CollectIncludes(text.Value, apply),
    };

    private static DocumentQueryInvalid? Select(IQueryCollection query, Action<IReadOnlyList<string>> apply) => Single(query, "select") switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => CollectFields(text.Value, apply),
    };

    private static DocumentQueryInvalid? Where(IQueryCollection query, Action<FilterNode?> apply) => Single(query, "where") switch
    {
        DocumentQueryInvalid failed => failed,
        Absent => null,
        TextValue text => ParseWhere(text.Value, apply),
    };

    private static DocumentQueryInvalid? CollectFields(string raw, Action<IReadOnlyList<string>> apply) =>
        Entries(raw) is { Length: > 0 } fields ? Applied(() => apply(fields)) : null;

    private static DocumentQueryInvalid? ParseWhere(string raw, Action<FilterNode?> apply) =>
        raw.Length > MaxWhereLength
            ? new DocumentQueryInvalid($"where may be at most {MaxWhereLength} characters.")
            : DeserializeWhere(raw, apply);

    private static DocumentQueryInvalid? CollectSorts(string raw, Action<IReadOnlyList<SortSpec>> apply)
    {
        var sorts = new List<SortSpec>();
        foreach (var entry in Entries(raw))
        {
            var failure = QueryShorthand.ParseSort(entry) switch
            {
                SortSpec spec => Added(sorts, spec),
                QueryShorthandInvalid invalid => new DocumentQueryInvalid(invalid.Message),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return sorts.Count > 0 ? Applied(() => apply(sorts)) : null;
    }

    private static DocumentQueryInvalid? CollectIncludes(string raw, Action<IReadOnlyList<IncludeSpec>> apply)
    {
        var includes = new List<IncludeSpec>();
        foreach (var entry in Entries(raw))
        {
            var failure = QueryShorthand.ParseInclude(entry) switch
            {
                IncludeSpec spec => Added(includes, spec),
                QueryShorthandInvalid invalid => new DocumentQueryInvalid(invalid.Message),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return includes.Count > 0 ? Applied(() => apply(includes)) : null;
    }

    private static DocumentQueryInvalid? DeserializeWhere(string raw, Action<FilterNode?> apply)
    {
        FilterNode? filter;
        try
        {
            filter = JsonSerializer.Deserialize<FilterNode>(raw, ServerJson.Options);
        }
        catch (JsonException exception)
        {
            return new DocumentQueryInvalid($"where is not a valid filter: {exception.Message}");
        }

        apply(filter);
        return null;
    }

    private static string[] Entries(string raw) =>
        raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
