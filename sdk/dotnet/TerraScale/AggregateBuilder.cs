namespace TerraScale;

public sealed class AggregateBuilder
{
    public const int MaxLimit = 10000;

    private readonly CollectionClient _collection;
    private readonly List<string> _groupBy = [];
    private readonly List<AggregateGroup> _groups = [];
    private readonly List<AggregateMetric> _metrics = [];
    private readonly List<SortSpec> _sort = [];
    private FilterNode? _where;
    private FilterNode? _having;
    private int? _limit;
    private string? _cursor;
    private bool _computedGroups;
    private bool _explain;
    private AggregateNumbers? _numbers;

    internal AggregateBuilder(CollectionClient collection) => _collection = collection;

    public AggregateBuilder Where(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.And, _where, filter);
        return this;
    }

    public AggregateBuilder Where(string field, FilterValue value) => Where(Filter.Eq(field, value));

    public AggregateBuilder GroupBy(params ReadOnlySpan<string> fields)
    {
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
            _groupBy.Add(field);
            _groups.Add(AggregateGroup.ByField(field));
        }
        return this;
    }

    public AggregateBuilder GroupBy(string alias, ExprNode expression)
    {
        _groups.Add(AggregateGroup.ByExpr(alias, expression));
        _computedGroups = true;
        return this;
    }

    public AggregateBuilder Count(ExprNode expression, string alias) => ExprMetric(AggregateFunction.Count, expression, alias);

    public AggregateBuilder Sum(ExprNode expression, string alias) => ExprMetric(AggregateFunction.Sum, expression, alias);

    public AggregateBuilder Avg(ExprNode expression, string alias) => ExprMetric(AggregateFunction.Avg, expression, alias);

    public AggregateBuilder Min(ExprNode expression, string alias) => ExprMetric(AggregateFunction.Min, expression, alias);

    public AggregateBuilder Max(ExprNode expression, string alias) => ExprMetric(AggregateFunction.Max, expression, alias);

    public AggregateBuilder Having(FilterNode filter)
    {
        _having = Filter.Combine(FilterOperator.And, _having, filter);
        return this;
    }

    public AggregateBuilder SortBy(string output)
    {
        ArgumentException.ThrowIfNullOrEmpty(output);
        _sort.Add(new SortSpec(output));
        return this;
    }

    public AggregateBuilder SortByDesc(string output)
    {
        ArgumentException.ThrowIfNullOrEmpty(output);
        _sort.Add(new SortSpec(output, SortDirection.Desc));
        return this;
    }

    public AggregateBuilder Limit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxLimit);
        _limit = limit;
        return this;
    }

    public AggregateBuilder After(string? cursor)
    {
        _cursor = cursor is { Length: > 0 } ? cursor : null;
        return this;
    }

    public AggregateBuilder Count(string alias = "count") => Metric(new AggregateMetric(alias, AggregateFunction.Count));

    public AggregateBuilder Count(string field, string alias) => FieldMetric(AggregateFunction.Count, field, alias);

    public AggregateBuilder Sum(string field, string alias) => FieldMetric(AggregateFunction.Sum, field, alias);

    public AggregateBuilder Avg(string field, string alias) => FieldMetric(AggregateFunction.Avg, field, alias);

    public AggregateBuilder Min(string field, string alias) => FieldMetric(AggregateFunction.Min, field, alias);

    public AggregateBuilder Max(string field, string alias) => FieldMetric(AggregateFunction.Max, field, alias);

    public AggregateBuilder Explain()
    {
        _explain = true;
        return this;
    }

    public AggregateBuilder WholeNumbersAsText()
    {
        _numbers = AggregateNumbers.Text;
        return this;
    }

    public AggregateBuilder Metric(AggregateMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        ArgumentException.ThrowIfNullOrEmpty(metric.As);
        _metrics.Add(metric);
        return this;
    }

    public AggregateRequest ToRequest() => new(
        _where,
        !_computedGroups && _groupBy.Count > 0 ? [.. _groupBy] : null,
        _metrics.Count > 0 ? [.. _metrics] : null)
    {
        Explain = _explain,
        Numbers = _numbers,
        Groups = _computedGroups ? [.. _groups] : null,
        Having = _having,
        Sort = _sort.Count > 0 ? [.. _sort] : null,
        Limit = _limit,
        Cursor = _cursor,
    };

    public Task<AggregateDocumentsOutcome> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.AggregateAsync(ToRequest(), cancellationToken);

    private AggregateBuilder ExprMetric(AggregateFunction function, ExprNode expression, string alias)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return Metric(new AggregateMetric(alias, function) { Expr = expression });
    }

    private AggregateBuilder FieldMetric(AggregateFunction function, string field, string alias)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return Metric(new AggregateMetric(alias, function, field));
    }
}
