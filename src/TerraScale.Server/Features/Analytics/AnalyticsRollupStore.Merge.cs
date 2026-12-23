using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Analytics;

public readonly record struct RollupWrite(ClosedRollup Rollup, string Id, JsonElement? Payload, IReadOnlyList<string> Stale);

public readonly union RollupWriteOutcome(RollupWrite, AnalyticsStorageFailure);

public sealed partial class AnalyticsRollupStore
{
    private const int MaxLatencyIndex = 7;

    private readonly union CellMapOutcome(CellMap, AnalyticsStorageFailure);

    private async ValueTask<RollupWriteOutcome> PrepareAsync(ClosedRollup rollup, CancellationToken cancellationToken)
    {
        var id = RollupId(rollup.ProjectId, rollup.Step, rollup.BucketEpoch, config.Node);
        var existing = await engine.QueryAsync(
            Db,
            RollupsCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    new FilterNode(FilterOperator.Eq, "project_id", Json(rollup.ProjectId)),
                    new FilterNode(FilterOperator.Eq, "step", Json(rollup.Step)),
                    new FilterNode(FilterOperator.Eq, "bucket", Json(rollup.BucketEpoch)),
                    new FilterNode(FilterOperator.Eq, "node_id", Json(config.Node)),
                ]),
                Sort: [new SortSpec("id")],
                Limit: PageSize,
                IncludeTotal: false),
            cancellationToken);
        var stale = existing is QueryResponse found
            ? found.Items.Select(static item => item.Id).Where(other => !string.Equals(other, id, StringComparison.Ordinal)).ToArray()
            : [];
        var published = existing switch
        {
            QueryResponse response => (CellMapOutcome)Cells(CurrentParts([.. response.Items.Select(static item => ToRollup(item)).OfType<RollupDocument>()]).SelectMany(static document => document.Cells)),
            CollectionNotFound => new CellMap(),
            EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
        var local = rollup.Step == AnalyticsStore.DayStep
            ? await DayCellsAsync(rollup, cancellationToken)
            : Cells(rollup.Hours.SelectMany(static hour => hour.Cells));
        return (published, local) switch
        {
            (AnalyticsStorageFailure failure, _) => failure,
            (_, AnalyticsStorageFailure failure) => failure,
            (CellMap before, CellMap fresh) => Write(rollup, id, before, fresh, stale),
        };
    }

    private RollupWrite Write(ClosedRollup rollup, string id, CellMap before, CellMap fresh, IReadOnlyList<string> stale)
    {
        var floor = FoldOf(before);
        fresh = Folded(fresh, Max(floor, FoldOf(fresh)));
        MergePublished(fresh, before);
        fresh = Fit(fresh, floor);
        return Same(fresh, before)
            ? new RollupWrite(rollup, id, null, [])
            : new RollupWrite(rollup, id, Payload(rollup.ProjectId, rollup.Step, rollup.BucketEpoch, fresh), stale);
    }

    private async ValueTask<CellMapOutcome> DayCellsAsync(ClosedRollup day, CancellationToken cancellationToken)
    {
        var hours = await ReadRollupsAsync(day.ProjectId, AnalyticsStore.HourStep, day.BucketEpoch, day.BucketEpoch + AnalyticsStore.DayStep, config.Node, null, cancellationToken);
        return hours switch
        {
            IReadOnlyList<RollupDocument> published => SumDay(day, published),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private static CellMap SumDay(ClosedRollup day, IReadOnlyList<RollupDocument> published)
    {
        var byHour = new Dictionary<long, CellMap>();
        foreach (var document in published)
        {
            if (!byHour.TryGetValue(document.BucketEpoch, out var hourCells))
            {
                byHour[document.BucketEpoch] = hourCells = new CellMap();
            }

            foreach (var (key, values) in Cells(document.Cells))
            {
                SumInto(hourCells, key, values);
            }
        }

        foreach (var hour in day.Hours)
        {
            var local = Cells(hour.Cells);
            if (byHour.TryGetValue(hour.BucketEpoch, out var known))
            {
                local = Folded(local, Max(FoldOf(known), FoldOf(local)));
                MergePublished(local, known);
            }

            byHour[hour.BucketEpoch] = local;
        }

        var total = new CellMap();
        foreach (var hour in byHour.Values)
        {
            foreach (var (key, values) in hour)
            {
                SumInto(total, key, values);
            }
        }

        return total;
    }

    private static List<RollupDocument> CurrentParts(List<RollupDocument> documents)
    {
        var parts = new Dictionary<(string Node, long Bucket), long>();
        foreach (var document in documents)
        {
            if (document.Part == 0)
            {
                parts[(document.Node, document.BucketEpoch)] = document.Parts;
            }
        }

        return documents.FindAll(document => !parts.TryGetValue((document.Node, document.BucketEpoch), out var count) || document.Part < count);
    }

    private static CellMap Cells(IEnumerable<RollupCell> cells)
    {
        var map = new CellMap();
        foreach (var cell in cells)
        {
            AddInto(map, (cell.Database, cell.EndpointGroup), RollupValues.FromTotals(cell.Totals));
        }

        return map;
    }

    private static void AddInto(CellMap map, (string Database, string Group) key, long[] values)
    {
        if (!map.TryGetValue(key, out var target))
        {
            map[key] = values;
            return;
        }

        for (var i = 0; i < target.Length; i++)
        {
            target[i] = i == MaxLatencyIndex ? Math.Max(target[i], values[i]) : target[i] + values[i];
        }
    }

    private static void MergePublished(CellMap local, CellMap published)
    {
        foreach (var (key, values) in published)
        {
            if (!local.TryGetValue(key, out var fresh) || Prefers(values, fresh))
            {
                local[key] = values;
            }
        }
    }

    private static bool Prefers(long[] published, long[] fresh) =>
        !Covers(fresh, published) && (Covers(published, fresh) || published[0] > fresh[0]);

    private static bool Covers(long[] larger, long[] smaller)
    {
        for (var i = 0; i < smaller.Length; i++)
        {
            if (i != MaxLatencyIndex && (i < larger.Length ? larger[i] : 0) < smaller[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool Same(CellMap left, CellMap right) =>
        left.Count == right.Count
        && left.All(pair => right.TryGetValue(pair.Key, out var other) && pair.Value.AsSpan().SequenceEqual(other));

    private sealed class CellMap : Dictionary<(string Database, string Group), long[]>;
}
