namespace TerraScale.Sdk;

public abstract class DocumentQueryBuilder<TSelf>
    where TSelf : DocumentQueryBuilder<TSelf>
{
    private readonly List<SortSpec> _sort = [];
    private readonly List<IncludeSpec> _include = [];
    private readonly List<string> _select = [];
    private FilterNode? _where;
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
        _where = Filter.Combine(FilterOperator.And, _where, filter);
        return Self;
    }

    public TSelf Where(string field, FilterValue value) => Where(Filter.Eq(field, value));

    public TSelf And(FilterNode filter) => Where(filter);

    public TSelf Or(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.Or, _where, filter);
        return Self;
    }

    public TSelf Not(FilterNode filter) => Where(Filter.Not(filter));

    public TSelf WhereRelation(string relation, FilterNode? filter = null) => Where(Filter.Relation(relation, filter));

    public TSelf SortBy(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        _sort.Add(new SortSpec(field));
        return Self;
    }

    public TSelf SortByDesc(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        _sort.Add(new SortSpec(field, SortDirection.Desc));
        return Self;
    }

    public TSelf Include(string relation, Func<IncludeBuilder, IncludeBuilder>? configure = null)
    {
        _include.Add(IncludeBuilder.Build(relation, configure));
        return Self;
    }

    public TSelf Select(params ReadOnlySpan<string> fields)
    {
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
            _select.Add(field);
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
        _where,
        _sort.Count > 0 ? [.. _sort] : null,
        _include.Count > 0 ? [.. _include] : null,
        _select.Count > 0 ? [.. _select] : null,
        _limit,
        _offset)
    {
        Cursor = _cursor,
        IncludeTotal = _includeTotal,
    };

    private protected QueryRequest ToFirstRequest() => ToRequest() with { Limit = 1, IncludeTotal = false };
}

public sealed class DocumentQuery : DocumentQueryBuilder<DocumentQuery>
{
    private readonly CollectionClient _collection;

    internal DocumentQuery(CollectionClient collection) => _collection = collection;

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
