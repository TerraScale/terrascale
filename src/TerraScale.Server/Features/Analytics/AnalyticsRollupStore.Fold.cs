namespace TerraScale.Server.Features.Analytics;

public enum RollupFold
{
    Unfolded = 0,
    AreaPerDatabase = 1,
    TotalPerDatabase = 2,
    ProjectOnly = 3,
}

public sealed partial class AnalyticsRollupStore
{
    public const int FoldBudgetBytes = 1024 * 1024;

    private const string ProjectOnlyMarker = "~";

    private static CellMap Fit(CellMap cells, RollupFold floor)
    {
        var fold = Max(floor, FoldOf(cells));
        var folded = Folded(cells, fold);
        while (fold < RollupFold.ProjectOnly && EstimatedBytes(folded) > FoldBudgetBytes)
        {
            fold++;
            folded = Folded(folded, fold);
        }

        return folded;
    }

    private static RollupFold Max(RollupFold left, RollupFold right) => left >= right ? left : right;

    private static RollupFold FoldOf(CellMap cells)
    {
        var fold = RollupFold.Unfolded;
        foreach (var (database, key) in cells.Keys)
        {
            if (key.Length == 0 || key[0] != EndpointNames.SummaryPrefix)
            {
                continue;
            }

            var found = database == EndpointNames.WholeProject
                ? RollupFold.ProjectOnly
                : key.Length == 1 ? RollupFold.TotalPerDatabase : RollupFold.AreaPerDatabase;
            fold = Max(fold, found);
        }

        return fold;
    }

    private static CellMap Folded(CellMap cells, RollupFold fold)
    {
        if (fold == RollupFold.Unfolded)
        {
            return cells;
        }

        var result = new CellMap();
        foreach (var ((database, key), values) in cells)
        {
            if (database.Length == 0 || database == EndpointNames.WholeProject)
            {
                SumInto(result, (database, key), values);
                continue;
            }

            var summary = key.Length > 0 && key[0] == EndpointNames.SummaryPrefix;
            var named = key.Length > 0 && key[0] == EndpointNames.RoutePrefix;
            if (!summary && fold == RollupFold.AreaPerDatabase && !named)
            {
                SumInto(result, (database, key), values);
                continue;
            }

            if (!summary)
            {
                SumInto(result, (EndpointNames.WholeProject, key), values);
            }

            (string Database, string Key) target = fold switch
            {
                RollupFold.AreaPerDatabase => (database, summary ? key : EndpointNames.SummaryPrefix + EndpointNames.GroupInKey(key)),
                RollupFold.TotalPerDatabase => (database, ProjectOnlyMarker),
                _ => (EndpointNames.WholeProject, ProjectOnlyMarker),
            };
            SumInto(result, target, values);
        }

        return result;
    }

    private static void SumInto(CellMap map, (string Database, string Group) key, long[] values)
    {
        if (!map.TryGetValue(key, out var target))
        {
            map[key] = [.. values];
            return;
        }

        if (target.Length < values.Length)
        {
            Array.Resize(ref target, values.Length);
            map[key] = target;
        }

        for (var i = 0; i < values.Length; i++)
        {
            target[i] = i == MaxLatencyIndex ? Math.Max(target[i], values[i]) : target[i] + values[i];
        }
    }

    private static long EstimatedBytes(CellMap cells)
    {
        var total = 64L;
        foreach (var ((database, key), values) in cells)
        {
            total += database.Length + key.Length + 8;
            foreach (var value in values)
            {
                total += value == 0 ? 2 : (long)Math.Floor(Math.Log10(Math.Abs((double)value))) + 3;
            }
        }

        return total;
    }
}
