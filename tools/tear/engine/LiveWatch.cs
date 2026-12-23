using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;

namespace TerraScale.TearHost;

internal sealed class LiveWatch(IReadOnlyDictionary<string, LiveQuerySpec> specs)
{
    private static readonly LiveLimits Limits = new();

    private readonly Dictionary<string, LiveBasis> _bases = new(StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, LiveQuerySpec> ItemQueries { get; } = new Dictionary<string, LiveQuerySpec>(StringComparer.Ordinal)
    {
        ["all"] = new(EngineHelpers.CollectionName, Query: EngineHelpers.ItemsQuery()),
        ["flagged"] = new(EngineHelpers.CollectionName, Query: new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "flag", EngineHelpers.ParseElement("true")),
            Sort: [new SortSpec("score", SortDirection.Desc)],
            Limit: 2), IncludeTotal: true),
        ["high"] = new(EngineHelpers.CollectionName, Query: new QueryRequest(
            Where: new FilterNode(FilterOperator.Gte, "score", EngineHelpers.ParseElement("3")))),
        ["one"] = new(EngineHelpers.CollectionName, DocumentId: EngineHelpers.Pool[0]),
        ["count"] = new(EngineHelpers.CollectionName, Aggregate: new AggregateRequest(
            Metrics: [new AggregateMetric("documents", AggregateFunction.Count)])),
    };

    public long Kept { get; private set; }

    public void Forget() => _bases.Clear();

    public async Task<LiveBatchResult> RefreshAsync(DocumentEngine engine, Func<string, bool>? selects = null)
    {
        var chosen = selects is null
            ? specs
            : specs.Where(spec => selects(spec.Key)).ToDictionary(StringComparer.Ordinal);
        var answer = await engine.RefreshLiveBatchAsync(
            EngineHelpers.DatabaseKey, chosen, _bases, Limits, static (_, _) => ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(false);
        if (answer is StorageFailure stopped)
        {
            throw new AssertFailureException("live-refresh-answers", $"{engine.NodeId} cannot refresh its live queries", "a result for each query", stopped.Detail);
        }

        var refreshed = RequireBatch(answer);
        var full = RequireBatch(await engine.ExecuteLiveBatchAsync(EngineHelpers.DatabaseKey, chosen, Limits).ConfigureAwait(false));
        if (refreshed.Watermark.Seq != full.Watermark.Seq)
        {
            throw new DefectException($"{engine.NodeId} moved from {refreshed.Watermark.Seq} to {full.Watermark.Seq} between two live batches");
        }

        foreach (var key in chosen.Keys)
        {
            var kept = !refreshed.Evaluations.ContainsKey(key);
            Kept += kept ? 1 : 0;
            RequireSame(engine.NodeId, key, chosen[key], kept, refreshed.Results[key], full.Results[key]);
            Hold(key, refreshed, refreshed.Results[key]);
        }

        return refreshed;
    }

    private void Hold(string key, LiveBatchResult batch, LiveQueryItemOutcome item)
    {
        if (item is LiveQuerySnapshot snapshot)
        {
            var evaluation = batch.Evaluations.TryGetValue(key, out var taken) ? taken : _bases[key].Evaluation;
            _bases[key] = new LiveBasis(batch.Watermark, snapshot, batch.Schema, evaluation);
        }
        else
        {
            _ = _bases.Remove(key);
        }
    }

    private static LiveBatchResult RequireBatch(LiveBatchOutcome outcome) => outcome switch
    {
        LiveBatchResult result => result,
        DatabaseAbsent => throw new DefectException("live batch: database absent"),
        StorageFailure failure => throw new DefectException("live batch: " + failure.Detail),
    };

    private static void RequireSame(string node, string key, LiveQuerySpec spec, bool kept, LiveQueryItemOutcome refreshed, LiveQueryItemOutcome full)
    {
        var expected = Describe(full);
        var observed = Describe(refreshed);
        if (!string.Equals(expected, observed, StringComparison.Ordinal))
        {
            throw new AssertFailureException(
                "live-refresh-equals-full",
                $"{node} answers {key} {(kept ? "without a new evaluation" : "after a new evaluation")} differently from a full evaluation: {JsonSerializer.Serialize(spec)}",
                expected,
                observed);
        }
    }

    private static string Describe(LiveQueryItemOutcome item) => item switch
    {
        LiveQuerySnapshot snapshot =>
            $"{snapshot.Digest} total={snapshot.Total} rows=[{string.Join(",", snapshot.Rows.Select(static row => row.Id + ":" + row.Hash))}] aggregates={JsonSerializer.Serialize(snapshot.AggregateRows)}",
        LiveQueryError error => $"{error.Code}: {error.Message}",
    };
}
