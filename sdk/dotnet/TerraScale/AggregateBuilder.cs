namespace TerraScale;

public sealed class AggregateBuilder
{
    private readonly CollectionClient _collection;
    private readonly List<string> _groupBy = [];
    private readonly List<AggregateMetric> _metrics = [];
    private FilterNode? _where;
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
        }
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
        _groupBy.Count > 0 ? [.. _groupBy] : null,
        _metrics.Count > 0 ? [.. _metrics] : null)
    {
        Explain = _explain,
        Numbers = _numbers,
    };

    public Task<AggregateDocumentsOutcome> RunAsync(CancellationToken cancellationToken = default) =>
        _collection.AggregateAsync(ToRequest(), cancellationToken);

    private AggregateBuilder FieldMetric(AggregateFunction function, string field, string alias)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return Metric(new AggregateMetric(alias, function, field));
    }
}
