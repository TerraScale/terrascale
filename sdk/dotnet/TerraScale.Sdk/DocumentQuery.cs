using System.Runtime.CompilerServices;

namespace TerraScale.Sdk;

public abstract class DocumentQueryBuilder<TSelf>
    where TSelf : DocumentQueryBuilder<TSelf>
{
    private List<SortSpec>? _sort;
    private List<IncludeSpec>? _include;
    private List<string>? _select;
    private FilterNode? _where;
    private WhereChain? _pending;
    private int _limit = 50;
    private int _offset;
    private string? _cursor;
    private bool? _includeTotal;

    private protected DocumentQueryBuilder()
    {
    }

    private TSelf Self => (TSelf)this;

    public TSelf Where(FilterNode filter)
    {
        ArgumentNullException.ThrowIfNull(filter, "next");
        if (_pending is { } pending)
        {
            _pending = new WhereChain(pending.Base, pending.Seed, pending, filter, pending.Count + 1);
        }
        else if (_where is { } current)
        {
            _pending = new WhereChain(current, WhereChain.Snapshot(current), null, filter, 1);
        }
        else
        {
            _where = filter;
        }
        return Self;
    }

    public TSelf Where(string field, FilterValue value) => Where(Filter.Eq(field, value));

    public TSelf WhereEq(string field, FilterValue value) => Where(Filter.Eq(field, value));

    public TSelf WhereNeq(string field, FilterValue value) => Where(Filter.Neq(field, value));

    public TSelf WhereGt(string field, FilterValue value) => Where(Filter.Gt(field, value));

    public TSelf WhereGte(string field, FilterValue value) => Where(Filter.Gte(field, value));

    public TSelf WhereLt(string field, FilterValue value) => Where(Filter.Lt(field, value));

    public TSelf WhereLte(string field, FilterValue value) => Where(Filter.Lte(field, value));

    public TSelf WhereIn(string field, params ReadOnlySpan<FilterValue> values) => Where(Filter.In(field, values));

    public TSelf WhereNotIn(string field, params ReadOnlySpan<FilterValue> values) => Where(Filter.NotIn(field, values));

    public TSelf WhereContains(string field, string text) => Where(Filter.Contains(field, text));

    public TSelf WhereIContains(string field, string text) => Where(Filter.IContains(field, text));

    public TSelf WhereStartsWith(string field, string text) => Where(Filter.StartsWith(field, text));

    public TSelf WhereIsNull(string field) => Where(Filter.IsNull(field));

    public TSelf WhereIsNotNull(string field) => Where(Filter.IsNotNull(field));

    public TSelf And(FilterNode filter) => Where(filter);

    public TSelf Or(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.Or, CurrentWhere(), filter);
        Volatile.Write(ref _pending, null);
        return Self;
    }

    public TSelf Not(FilterNode filter) => Where(Filter.Not(filter));

    public TSelf WhereRelation(string relation, FilterNode? filter = null) => Where(Filter.Relation(relation, filter));

    public TSelf SortBy(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        (_sort ??= []).Add(new SortSpec(field));
        return Self;
    }

    public TSelf SortByDesc(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        (_sort ??= []).Add(new SortSpec(field, SortDirection.Desc));
        return Self;
    }

    public TSelf Include(string relation, Func<IncludeBuilder, IncludeBuilder>? configure = null)
    {
        (_include ??= []).Add(IncludeBuilder.Build(relation, configure));
        return Self;
    }

    public TSelf Select(params ReadOnlySpan<string> fields)
    {
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
            (_select ??= []).Add(field);
        }
        return Self;
    }

    public TSelf Limit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
        return Self;
    }

    public TSelf Offset(int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        _offset = offset;
        return Self;
    }

    public TSelf After(string? cursor)
    {
        _cursor = cursor is { Length: > 0 } ? cursor : null;
        return Self;
    }

    public TSelf IncludeTotal(bool includeTotal = true)
    {
        _includeTotal = includeTotal;
        return Self;
    }

    public QueryRequest ToRequest() => new(
        CurrentWhere(),
        _sort is { Count: > 0 } sort ? sort.ToArray() : null,
        _include is { Count: > 0 } include ? include.ToArray() : null,
        _select is { Count: > 0 } select ? select.ToArray() : null,
        _limit,
        _offset)
    {
        Cursor = _cursor,
        IncludeTotal = _includeTotal,
    };

    private protected QueryRequest ToFirstRequest() => ToRequest() with { Limit = 1, IncludeTotal = false };

    private FilterNode? CurrentWhere() => Volatile.Read(ref _pending) is { } pending ? pending.Merge() : _where;
}

internal sealed class WhereChain(FilterNode root, FilterNode[] seed, WhereChain? previous, FilterNode item, int count)
{
    private FilterNode? _merged;

    public FilterNode Base { get; } = root;

    public FilterNode[] Seed { get; } = seed;

    public int Count { get; } = count;

    public static FilterNode[] Snapshot(FilterNode current)
    {
        if (current.Op != FilterOperator.And || current.Children is not { } children)
        {
            return [current];
        }
        var copy = new FilterNode[children.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = children[i];
        }
        return copy;
    }

    public FilterNode Merge()
    {
        if (Volatile.Read(ref _merged) is { } merged)
        {
            return merged;
        }
        var children = new FilterNode[Seed.Length + Count];
        Seed.CopyTo(children, 0);
        var link = this;
        for (var i = children.Length - 1; i >= Seed.Length; i--)
        {
            children[i] = link!.Item;
            link = link.Previous;
        }
        var built = Base.Op == FilterOperator.And && Base.Children is not null
            ? Base with { Children = children }
            : new FilterNode(FilterOperator.And, Children: children);
        return Interlocked.CompareExchange(ref _merged, built, null) ?? built;
    }

    private WhereChain? Previous { get; } = previous;

    private FilterNode Item { get; } = item;
}

public sealed class DocumentQuery : DocumentQueryBuilder<DocumentQuery>
{
    private readonly CollectionClient _collection;

    internal DocumentQuery(CollectionClient collection) => _collection = collection;

    internal static QueryRequest? NextPage(QueryRequest current, string? nextCursor) =>
        nextCursor is { Length: > 0 } cursor && !string.Equals(cursor, current.Cursor, StringComparison.Ordinal)
            ? current with { Cursor = cursor, Offset = 0 }
            : null;

    public Task<QueryDocumentsOutcome> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.QueryAsync(ToRequest(), cancellationToken);

    public async Task<FirstDocumentOutcome> FirstAsync(CancellationToken cancellationToken = default)
    {
        var outcome = await _collection.QueryAsync(ToFirstRequest(), cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse page => page.Items.Count > 0 ? page.Items[0] : new NoDocumentFound(_collection.Name),
            ApiFailure failure => failure,
        };
    }

    public async IAsyncEnumerable<QueryDocumentsOutcome> StreamPagesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        QueryRequest? request = ToRequest();
        while (request is not null)
        {
            var outcome = await _collection.QueryAsync(request, cancellationToken).ConfigureAwait(false);
            yield return outcome;
            request = NextRequest(request, outcome);
        }
    }

    private static QueryRequest? NextRequest(QueryRequest current, QueryDocumentsOutcome outcome) => outcome switch
    {
        QueryResponse page => NextPage(current, page.NextCursor),
        ApiFailure => null,
    };
}

public sealed class DocumentQuery<T> : DocumentQueryBuilder<DocumentQuery<T>>
{
    private readonly CollectionClient<T> _collection;

    internal DocumentQuery(CollectionClient<T> collection) => _collection = collection;

    public Task<QueryTypedDocumentsOutcome<T>> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.QueryAsync(ToRequest(), cancellationToken);

    public async Task<FirstTypedDocumentOutcome<T>> FirstAsync(CancellationToken cancellationToken = default)
    {
        var outcome = await _collection.QueryAsync(ToFirstRequest(), cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            TypedQueryPage<T> page => page.Items.Count > 0 ? page.Items[0] : new NoDocumentFound(_collection.Name),
            ApiFailure failure => failure,
        };
    }

    public async IAsyncEnumerable<QueryTypedDocumentsOutcome<T>> StreamPagesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        QueryRequest? request = ToRequest();
        while (request is not null)
        {
            var outcome = await _collection.QueryAsync(request, cancellationToken).ConfigureAwait(false);
            yield return outcome;
            request = NextRequest(request, outcome);
        }
    }

    private static QueryRequest? NextRequest(QueryRequest current, QueryTypedDocumentsOutcome<T> outcome) => outcome switch
    {
        TypedQueryPage<T> page => DocumentQuery.NextPage(current, page.NextCursor),
        ApiFailure => null,
    };
}

public sealed class IncludeBuilder
{
    private readonly string _relation;
    private readonly List<SortSpec> _sort = [];
    private readonly List<IncludeSpec> _include = [];
    private string? _as;
    private FilterNode? _where;
    private int? _limit;

    private IncludeBuilder(string relation) => _relation = relation;

    public IncludeBuilder As(string alias)
    {
        ArgumentException.ThrowIfNullOrEmpty(alias);
        _as = alias;
        return this;
    }

    public IncludeBuilder Where(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.And, _where, filter);
        return this;
    }

    public IncludeBuilder SortBy(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        _sort.Add(new SortSpec(field));
        return this;
    }

    public IncludeBuilder SortByDesc(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        _sort.Add(new SortSpec(field, SortDirection.Desc));
        return this;
    }

    public IncludeBuilder Limit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
        return this;
    }

    public IncludeBuilder Include(string relation, Func<IncludeBuilder, IncludeBuilder>? configure = null)
    {
        _include.Add(Build(relation, configure));
        return this;
    }

    internal static IncludeSpec Build(string relation, Func<IncludeBuilder, IncludeBuilder>? configure)
    {
        ArgumentException.ThrowIfNullOrEmpty(relation);
        var builder = new IncludeBuilder(relation);
        var configured = configure is { } apply ? apply(builder) : builder;
        return configured.ToSpec();
    }

    private IncludeSpec ToSpec() => new(
        _relation,
        _as,
        _where,
        _sort.Count > 0 ? [.. _sort] : null,
        _limit,
        _include.Count > 0 ? [.. _include] : null);
}
