using System.Runtime.CompilerServices;

namespace TerraScale;

public abstract class DocumentQueryBuilder<TSelf>
    where TSelf : DocumentQueryBuilder<TSelf>
{
    private SortSpec? _sort0;
    private SortSpec? _sort1;
    private List<SortSpec>? _sortOverflow;
    private int _sortCount;
    private List<IncludeSpec>? _include;
    private List<string>? _select;
    private List<ComputedField>? _computed;
    private FilterNode? _where0;
    private FilterNode? _where1;
    private FilterNode? _where2;
    private FilterNode? _where3;
    private List<FilterNode>? _andOverflow;
    private int _whereCount;
    private int _limit = 50;
    private int _offset;
    private string? _cursor;
    private bool? _includeTotal;

    private protected DocumentQueryBuilder()
    {
    }

    private TSelf Self => (TSelf)this;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf Where(FilterNode filter)
    {
        ArgumentNullException.ThrowIfNull(filter, "next");
        return AddWhere(filter);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TSelf AddWhere(FilterNode filter)
    {
        switch (_whereCount)
        {
            case 0:
                _where0 = filter;
                _whereCount = 1;
                break;
            case 1:
                _where1 = filter;
                _whereCount = 2;
                break;
            case 2:
                _where2 = filter;
                _whereCount = 3;
                break;
            case 3:
                _where3 = filter;
                _whereCount = 4;
                break;
            default:
                (_andOverflow ??= []).Add(filter);
                _whereCount++;
                break;
        }
        return Self;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TSelf AddSort(SortSpec spec)
    {
        switch (_sortCount)
        {
            case 0:
                _sort0 = spec;
                _sortCount = 1;
                break;
            case 1:
                _sort1 = spec;
                _sortCount = 2;
                break;
            default:
                (_sortOverflow ??= []).Add(spec);
                _sortCount++;
                break;
        }
        return Self;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf Where(string field, FilterValue value) => AddWhere(Filter.Eq(field, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereEq(string field, FilterValue value) => AddWhere(Filter.Eq(field, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereNeq(string field, FilterValue value) => AddWhere(Filter.Neq(field, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereGt(string field, FilterValue value) => AddWhere(Filter.Gt(field, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereGte(string field, FilterValue value) => AddWhere(Filter.Gte(field, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereLt(string field, FilterValue value) => AddWhere(Filter.Lt(field, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereLte(string field, FilterValue value) => AddWhere(Filter.Lte(field, value));

    public TSelf WhereIn(string field, params ReadOnlySpan<FilterValue> values) => AddWhere(Filter.In(field, values));

    public TSelf WhereNotIn(string field, params ReadOnlySpan<FilterValue> values) => AddWhere(Filter.NotIn(field, values));

    public TSelf WhereContains(string field, string text) => AddWhere(Filter.Contains(field, text));

    public TSelf WhereIContains(string field, string text) => AddWhere(Filter.IContains(field, text));

    public TSelf WhereStartsWith(string field, string text) => AddWhere(Filter.StartsWith(field, text));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereIsNull(string field) => AddWhere(Filter.IsNull(field));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf WhereIsNotNull(string field) => AddWhere(Filter.IsNotNull(field));

    public TSelf And(FilterNode filter) => Where(filter);

    public TSelf Or(FilterNode filter)
    {
        var combined = Filter.Combine(FilterOperator.Or, CurrentWhere(), filter);
        _where0 = combined;
        _where1 = null;
        _where2 = null;
        _where3 = null;
        _andOverflow = null;
        _whereCount = 1;
        return Self;
    }

    public TSelf Not(FilterNode filter) => AddWhere(Filter.Not(filter));

    public TSelf WhereRelation(string relation, FilterNode? filter = null) => AddWhere(Filter.Relation(relation, filter));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf SortBy(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return AddSort(new SortSpec(field));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf SortByDesc(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return AddSort(new SortSpec(field, SortDirection.Desc));
    }

    public TSelf SortBy(ExprNode expression) => AddSort(SortSpec.ByExpr(expression));

    public TSelf SortByDesc(ExprNode expression) => AddSort(SortSpec.ByExpr(expression, SortDirection.Desc));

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

    public TSelf WhereBetween(string field, FilterValue low, FilterValue high) => AddWhere(Filter.Between(field, low, high));

    public TSelf WhereIsEmpty(string field) => AddWhere(Filter.IsEmpty(field));

    public TSelf WhereFields(FilterOperator op, string left, string right) => AddWhere(Filter.CompareFields(op, left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TSelf Limit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
        return Self;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
        CurrentSort(),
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SortSpec[]? CurrentSort() => _sortCount switch
    {
        0 => null,
        1 => [_sort0!],
        2 => [_sort0!, _sort1!],
        _ => BuildSortArray(),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SortSpec[] BuildSortArray()
    {
        var overflow = _sortOverflow!;
        var result = new SortSpec[2 + overflow.Count];
        result[0] = _sort0!;
        result[1] = _sort1!;
        overflow.CopyTo(result, 2);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private FilterNode? CurrentWhere()
    {
        var count = _whereCount;
        if (count == 0)
        {
            return null;
        }
        var root = _where0!;
        if (count == 1)
        {
            return root;
        }
        if (root.Op == FilterOperator.And && root.Children is not null)
        {
            return BuildFlattenedWhere(root);
        }
        return count switch
        {
            2 => new FilterNode(FilterOperator.And, Children: [root, _where1!]),
            3 => new FilterNode(FilterOperator.And, Children: [root, _where1!, _where2!]),
            4 => new FilterNode(FilterOperator.And, Children: [root, _where1!, _where2!, _where3!]),
            _ => BuildOverflowWhere(root),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private FilterNode BuildOverflowWhere(FilterNode root)
    {
        var overflow = _andOverflow!;
        var children = new FilterNode[4 + overflow.Count];
        children[0] = root;
        children[1] = _where1!;
        children[2] = _where2!;
        children[3] = _where3!;
        overflow.CopyTo(children, 4);
        return new FilterNode(FilterOperator.And, Children: children);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private FilterNode BuildFlattenedWhere(FilterNode root)
    {
        var existing = root.Children!;
        var extraCount = _whereCount - 1;
        var children = new FilterNode[existing.Count + extraCount];
        var idx = 0;
        for (var i = 0; i < existing.Count; i++)
        {
            children[idx++] = existing[i];
        }
        children[idx++] = _where1!;
        if (extraCount >= 2)
        {
            children[idx++] = _where2!;
        }
        if (extraCount >= 3)
        {
            children[idx++] = _where3!;
        }
        if (_andOverflow is { } overflow)
        {
            overflow.CopyTo(children, idx);
        }
        return root with { Children = children };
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
