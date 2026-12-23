using System.Runtime.CompilerServices;

namespace TerraScale;

public abstract class DocumentQueryBuilder<TSelf>
    where TSelf : DocumentQueryBuilder<TSelf>
{
    private List<SortSpec>? _sort;
    private List<IncludeSpec>? _include;
    private List<string>? _select;
    private List<ComputedField>? _computed;
    private FilterNode? _where;
    private List<FilterNode>? _and;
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
        if (_where is null)
        {
            _where = filter;
        }
        else
        {
            (_and ??= []).Add(filter);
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
        _and = null;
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

    public TSelf SortBy(ExprNode expression)
    {
        (_sort ??= []).Add(SortSpec.ByExpr(expression));
        return Self;
    }

    public TSelf SortByDesc(ExprNode expression)
    {
        (_sort ??= []).Add(SortSpec.ByExpr(expression, SortDirection.Desc));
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

    public TSelf Select(string alias, ExprNode expression)
    {
        ArgumentException.ThrowIfNullOrEmpty(alias);
        ArgumentNullException.ThrowIfNull(expression);
        (_computed ??= []).Add(new ComputedField(alias, expression));
        return Self;
    }

    public TSelf WhereBetween(string field, FilterValue low, FilterValue high) => Where(Filter.Between(field, low, high));

    public TSelf WhereIsEmpty(string field) => Where(Filter.IsEmpty(field));

    public TSelf WhereFields(FilterOperator op, string left, string right) => Where(Filter.CompareFields(op, left, right));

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
        Computed = _computed is { Count: > 0 } computed ? computed.ToArray() : null,
    };

    private protected QueryRequest ToFirstRequest() => ToRequest() with { Limit = 1, IncludeTotal = false };

    private FilterNode? CurrentWhere()
    {
        if (_where is not { } root || _and is not { Count: > 0 } extra)
        {
            return _where;
        }
        return root.Op == FilterOperator.And && root.Children is { } children
            ? root with { Children = [.. children, .. extra] }
            : new FilterNode(FilterOperator.And, Children: [root, .. extra]);
    }
}

public sealed class DocumentQuery : DocumentQueryBuilder<DocumentQuery>
{
    private readonly CollectionClient _collection;

    internal DocumentQuery(CollectionClient collection) => _collection = collection;

    internal CollectionClient Collection => _collection;

    internal static QueryRequest? NextPage(QueryRequest current, string? nextCursor) =>
        nextCursor is { Length: > 0 } cursor ? current with { Cursor = cursor, Offset = 0 } : null;

    internal static ApiFailure? RepeatedCursor(HashSet<string> sent, QueryRequest? request) =>
        request?.Cursor is { } cursor && !sent.Add(cursor)
            ? new UnexpectedResponse(
                200,
                ApiErrorCodes.InvalidCursor,
                $"The server returned cursor '{cursor}' a second time, so the page stream stopped instead of looping. The pages read so far are not the complete result.")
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
        HashSet<string> sent = request.Cursor is { } first ? new(StringComparer.Ordinal) { first } : new(StringComparer.Ordinal);
        while (request is not null)
        {
            var outcome = await _collection.QueryAsync(request, cancellationToken).ConfigureAwait(false);
            yield return outcome;
            request = NextRequest(request, outcome);
            if (DocumentQuery.RepeatedCursor(sent, request) is { } repeated)
            {
                yield return repeated;
                yield break;
            }
        }
    }

    public IAsyncEnumerable<LiveResult> WatchAsync(CancellationToken cancellationToken = default) =>
        WatchAsync(null, cancellationToken);

    public IAsyncEnumerable<LiveResult> WatchAsync(LiveSessionOptions? options, CancellationToken cancellationToken = default)
    {
        var request = ToRequest();
        LiveSpecs.Rows(_collection.Name, request);
        return WatchCoreAsync(request, options, cancellationToken);
    }

    private async IAsyncEnumerable<LiveResult> WatchCoreAsync(
        QueryRequest request,
        LiveSessionOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var session = new LiveClient(_collection.Database, options ?? new LiveSessionOptions()) { EndsOnRejection = true };
        try
        {
            using var query = session.Watch(_collection, request, null);
            await foreach (var snapshot in query.SnapshotsAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return snapshot;
            }
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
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

    internal CollectionClient<T> Collection => _collection;

    public Task<QueryTypedDocumentsOutcome<T>> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.QueryAsync(ToRequest(), cancellationToken);

    public async Task<FirstTypedDocumentOutcome<T>> FirstAsync(CancellationToken cancellationToken = default)
    {
        var outcome = await _collection.QueryAsync(ToFirstRequest(), cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            TypedQueryPage<T> { Items: [var first, ..] } => first,
            TypedQueryPage<T> { Undecodable: [var invalid, ..] } => (ApiFailure)new UnexpectedResponse(
                200,
                ApiErrorCodes.InvalidDocument,
                $"Document '{invalid.Id}' does not match the requested type: {invalid.Detail}"),
            TypedQueryPage<T> => new NoDocumentFound(_collection.Name),
            ApiFailure failure => failure,
        };
    }

    public async IAsyncEnumerable<QueryTypedDocumentsOutcome<T>> StreamPagesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        QueryRequest? request = ToRequest();
        HashSet<string> sent = request.Cursor is { } first ? new(StringComparer.Ordinal) { first } : new(StringComparer.Ordinal);
        while (request is not null)
        {
            var outcome = await _collection.QueryAsync(request, cancellationToken).ConfigureAwait(false);
            yield return outcome;
            request = NextRequest(request, outcome);
            if (DocumentQuery.RepeatedCursor(sent, request) is { } repeated)
            {
                yield return repeated;
                yield break;
            }
        }
    }

    public IAsyncEnumerable<LiveResult<T>> WatchAsync(CancellationToken cancellationToken = default) =>
        WatchAsync(null, cancellationToken);

    public IAsyncEnumerable<LiveResult<T>> WatchAsync(LiveSessionOptions? options, CancellationToken cancellationToken = default)
    {
        var request = ToRequest();
        LiveSpecs.Rows(_collection.Name, request);
        return WatchCoreAsync(request, options, cancellationToken);
    }

    private async IAsyncEnumerable<LiveResult<T>> WatchCoreAsync(
        QueryRequest request,
        LiveSessionOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var session = new LiveClient(_collection.Untyped.Database, options ?? new LiveSessionOptions()) { EndsOnRejection = true };
        try
        {
            using var query = session.Watch(_collection, request, null);
            await foreach (var snapshot in query.SnapshotsAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return snapshot;
            }
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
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
