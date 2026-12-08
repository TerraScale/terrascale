using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Analytics;

public readonly record struct RollupWrite(ClosedRollup Rollup, string Id, JsonElement? Payload);

public readonly union RollupWriteOutcome(RollupWrite, AnalyticsStorageFailure);

public sealed partial class AnalyticsRollupStore
{
    private const int MaxLatencyIndex = 7;

    private readonly union CellMapOutcome(CellMap, AnalyticsStorageFailure);

    private async ValueTask<RollupWriteOutcome> PrepareAsync(ClosedRollup rollup, CancellationToken cancellationToken)
    {
        var id = RollupId(rollup.ProjectId, rollup.Step, rollup.BucketEpoch, config.Node);
        var existing = await engine.GetDocumentAsync(Db, RollupsCollection, id, cancellationToken: cancellationToken);
        var published = existing switch
        {
            StoredDocument document => (CellMapOutcome)Cells(ToRollup(document)?.Cells ?? []),
            DocumentNotFound => new CellMap(),
            CollectionNotFound nf => new AnalyticsStorageFailure($"Collection '{nf.Name}' is missing."),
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
            (CellMap before, CellMap fresh) => Write(rollup, id, before, fresh),
        };
    }

    private RollupWrite Write(ClosedRollup rollup, string id, CellMap before, CellMap fresh)
    {
        var merged = Max(before, fresh);
        return Same(merged, before)
            ? new RollupWrite(rollup, id, null)
            : new RollupWrite(rollup, id, Payload(rollup.ProjectId, rollup.Step, rollup.BucketEpoch, merged));
    }

    private async ValueTask<CellMapOutcome> DayCellsAsync(ClosedRollup day, CancellationToken cancellationToken)
    {
        var hours = await ReadRollupsAsync(day.ProjectId, AnalyticsStore.HourStep, day.BucketEpoch, day.BucketEpoch + AnalyticsStore.DayStep, config.Node, cancellationToken);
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
            byHour[document.BucketEpoch] = Cells(document.Cells);
        }

        foreach (var hour in day.Hours)
        {
            var local = Cells(hour.Cells);
            byHour[hour.BucketEpoch] = byHour.TryGetValue(hour.BucketEpoch, out var known) ? Max(known, local) : local;
        }

        var total = new CellMap();
        foreach (var hour in byHour.Values)
        {
            foreach (var (key, values) in hour)
            {
                AddInto(total, key, values);
            }
        }

        return total;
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
            map[key] = (long[])values.Clone();
            return;
        }

        for (var i = 0; i < target.Length; i++)
        {
            target[i] = i == MaxLatencyIndex ? Math.Max(target[i], values[i]) : target[i] + values[i];
        }
    }

    private static CellMap Max(CellMap left, CellMap right)
    {
        var merged = new CellMap();
        foreach (var (key, values) in left)
        {
            merged[key] = (long[])values.Clone();
        }

        foreach (var (key, values) in right)
        {
            if (!merged.TryGetValue(key, out var target))
            {
                merged[key] = (long[])values.Clone();
                continue;
            }

            for (var i = 0; i < target.Length; i++)
            {
                target[i] = Math.Max(target[i], values[i]);
            }
        }

        return merged;
    }

    private static bool Same(CellMap left, CellMap right) =>
        left.Count == right.Count
        && left.All(pair => right.TryGetValue(pair.Key, out var other) && pair.Value.AsSpan().SequenceEqual(other));

    private sealed class CellMap : Dictionary<(string Database, string Group), long[]>;
}
