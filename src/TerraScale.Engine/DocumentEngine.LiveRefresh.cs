using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Live;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int UniquesSettledState = 1;

    private static readonly TimeSpan ShortestLiveCheck = TimeSpan.FromMilliseconds(2);

    private readonly byte[] _nodeIdUtf8 = Encoding.UTF8.GetBytes(nodeId);

    public async ValueTask<LiveBatchOutcome> RefreshLiveBatchAsync(
        string databaseKey,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        IReadOnlyDictionary<string, LiveBasis> bases,
        LiveLimits limits,
        Func<long, CancellationToken, ValueTask> onWatermark,
        CancellationToken cancellationToken)
    {
        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<LiveBatchOutcome>(
                conn,
                scope => RefreshAtWatermarkAsync(databaseKey, scope, specs, bases, limits, onWatermark, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent absent => absent,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<LiveBatchOutcome> RefreshAtWatermarkAsync(
        string databaseKey,
        ReadScope scope,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        IReadOnlyDictionary<string, LiveBasis> bases,
        LiveLimits limits,
        Func<long, CancellationToken, ValueTask> onWatermark,
        CancellationToken cancellationToken)
    {
        var source = CatalogSource.Of(_hot.Peek(databaseKey));
        var read = ReadLiveWatermark(scope, cancellationToken);
        if (read is not LiveWatermark watermark)
        {
            return read switch
            {
                StorageFailure f => f,
                LiveWatermark w => EmptyLiveBatch(w),
            };
        }

        await onWatermark(watermark.Seq, cancellationToken).ConfigureAwait(false);
        if (specs.Count == 0)
        {
            return EmptyLiveBatch(watermark);
        }

        var loaded = await LoadCatalogOfSnapshotAsync(source, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await RefreshLiveSpecsAsync(databaseKey, scope, watermark, specs, bases, limits, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<LiveBatchResult> RefreshLiveSpecsAsync(
        string databaseKey,
        ReadScope scope,
        LiveWatermark watermark,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        IReadOnlyDictionary<string, LiveBasis> bases,
        LiveLimits limits,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var db = SqliteRaw.GetHandle(scope.Conn);
        var source = new LiveRefreshSource(
            db,
            SqliteAdapter.GetPooledHandleState(db),
            _nodeIdUtf8,
            _hot.Peek(databaseKey)?.DisplacedUniquesState == UniquesSettledState);
        var refresher = new LiveRefresher(source, watermark, catalog, limits, specs, bases);
        var results = new Dictionary<string, LiveQueryItemOutcome>(specs.Count, StringComparer.Ordinal);
        var costs = new Dictionary<string, TimeSpan>(specs.Count, StringComparer.Ordinal);
        var evaluations = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var (key, spec) in specs)
        {
            if (limits.TickSlice is { } slice && results.Count > 0 && timeProvider.GetElapsedTime(started) >= slice)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var begun = timeProvider.GetTimestamp();
            if (bases.TryGetValue(key, out var basis) && StillCurrent(scope, refresher, spec, basis, cancellationToken))
            {
                results[key] = basis.Snapshot;
            }
            else
            {
                var evaluating = timeProvider.GetTimestamp();
                results[key] = limits.QueryBudget is { } budget
                    ? await EvaluateLiveSpecWithinAsync(scope, spec, limits, catalog.Schemas, budget, cancellationToken).ConfigureAwait(false)
                    : await EvaluateLiveSpecAsync(scope, spec, limits, catalog.Schemas, cancellationToken).ConfigureAwait(false);
                evaluations[key] = timeProvider.GetElapsedTime(evaluating);
            }

            costs[key] = timeProvider.GetElapsedTime(begun);
        }

        return new LiveBatchResult(watermark, results, costs, evaluations) { Schema = refresher.Schema };
    }

    private bool StillCurrent(ReadScope scope, LiveRefresher refresher, LiveQuerySpec spec, LiveBasis basis, CancellationToken cancellationToken)
    {
        var limit = basis.Evaluation > ShortestLiveCheck ? basis.Evaluation : ShortestLiveCheck;
        refresher.ReadChanges(spec.Collection);
        using var deadline = new CommandDeadline(scope.Conn, limit, timeProvider, cancellationToken);
        return refresher.StillCurrent(spec, basis, deadline.Token);
    }

    private static LiveBatchResult EmptyLiveBatch(LiveWatermark watermark) => new(
        watermark,
        new Dictionary<string, LiveQueryItemOutcome>(StringComparer.Ordinal),
        new Dictionary<string, TimeSpan>(StringComparer.Ordinal),
        new Dictionary<string, TimeSpan>(StringComparer.Ordinal));
}
