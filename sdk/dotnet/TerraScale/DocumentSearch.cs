namespace TerraScale;

public abstract class DocumentSearchBuilder<TSelf>
    where TSelf : DocumentSearchBuilder<TSelf>
{
    private readonly string _query;
    private readonly List<IncludeSpec> _include = [];
    private readonly List<string> _select = [];
    private FilterNode? _where;
    private int _limit = 20;
    private int _offset;
    private bool _includeTotal = true;
    private SearchMatch? _match;
    private SearchLanguage[]? _languages;
    private bool? _scores;
    private SearchVector? _vector;

    private protected DocumentSearchBuilder(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        _query = query;
    }

    private TSelf Self => (TSelf)this;

    public TSelf Where(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.And, _where, filter);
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

    public TSelf WhereIsNull(string field) => Where(Filter.IsNull(field));

    public TSelf WhereIsNotNull(string field) => Where(Filter.IsNotNull(field));

    public TSelf And(FilterNode filter) => Where(filter);

    public TSelf Or(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.Or, _where, filter);
        return Self;
    }

    public TSelf Not(FilterNode filter) => Where(Filter.Not(filter));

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

    public TSelf IncludeTotal(bool includeTotal = true)
    {
        _includeTotal = includeTotal;
        return Self;
    }

    public TSelf Match(SearchMatch match)
    {
        _match = match;
        return Self;
    }

    public TSelf Languages(params ReadOnlySpan<SearchLanguage> languages)
    {
        _languages = languages.IsEmpty ? null : languages.ToArray();
        return Self;
    }

    public TSelf Scores(bool scores = true)
    {
        _scores = scores ? true : null;
        return Self;
    }

    public TSelf Vector(string field, IReadOnlyList<float> vector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(vector);
        _vector = new SearchVector(field, vector);
        return Self;
    }

    public SearchRequest ToRequest() => new(
        _query,
        _limit,
        _offset,
        _where,
        _include.Count > 0 ? [.. _include] : null,
        _select.Count > 0 ? [.. _select] : null,
        _includeTotal)
    {
        Match = _match,
        Languages = _languages,
        Scores = _scores,
        Vector = _vector,
    };
}

public sealed class DocumentSearch : DocumentSearchBuilder<DocumentSearch>
{
    private readonly CollectionClient _collection;

    internal DocumentSearch(CollectionClient collection, string query)
        : base(query) => _collection = collection;

    public Task<SearchDocumentsOutcome> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.SearchAsync(ToRequest(), cancellationToken);

    public Task<SearchIdsOutcome> RunIdsAsync(CancellationToken cancellationToken = default) =>
        _collection.SearchIdsAsync(ToRequest(), cancellationToken);
}

public sealed class DocumentSearch<T> : DocumentSearchBuilder<DocumentSearch<T>>
{
    private readonly CollectionClient<T> _collection;

    internal DocumentSearch(CollectionClient<T> collection, string query)
        : base(query) => _collection = collection;

    public Task<SearchTypedDocumentsOutcome<T>> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.SearchAsync(ToRequest(), cancellationToken);

    public Task<SearchIdsOutcome> RunIdsAsync(CancellationToken cancellationToken = default) =>
        _collection.SearchIdsAsync(ToRequest(), cancellationToken);
}
