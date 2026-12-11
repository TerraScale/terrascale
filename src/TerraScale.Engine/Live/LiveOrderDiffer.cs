namespace TerraScale.Engine.Live;

public static class LiveOrderDiffer
{
    public static IReadOnlyList<LiveRowMove> DiffOrder(IReadOnlyList<string> survivingOldOrder, IReadOnlyList<string> newOrder)
    {
        var stable = LongestStableRun(survivingOldOrder, newOrder);
        var moves = new List<LiveRowMove>();
        for (var i = 0; i < newOrder.Count; i++)
        {
            if (!stable.Contains(newOrder[i]))
            {
                moves.Add(new LiveRowMove(newOrder[i], i == 0 ? null : newOrder[i - 1]));
            }
        }

        return moves;
    }

    public static LiveQueryDelta? ComputeDelta(LiveQuerySnapshot? previous, LiveQuerySnapshot next, LiveResumeState? resume = null)
    {
        if (next.AggregateRows is not null)
        {
            var baseline = previous is not null ? previous.Digest : resume?.Digest;
            return string.Equals(baseline, next.Digest, StringComparison.Ordinal) ? null : Reset(next);
        }

        if (previous is not null)
        {
            if (string.Equals(previous.Digest, next.Digest, StringComparison.Ordinal))
            {
                return null;
            }

            return previous.AggregateRows is null ? DiffRows(previous, next) : Reset(next);
        }

        if (resume is null)
        {
            return Reset(next);
        }

        if (string.Equals(resume.Digest, next.Digest, StringComparison.Ordinal)
            && (resume.Rows is null || ResumeRowsMatch(resume.Rows, next.Rows)))
        {
            return null;
        }

        return resume.Rows is { Count: > 0 } known ? DiffResume(known, next) : Reset(next);
    }

    private static bool ResumeRowsMatch(IReadOnlyDictionary<string, string> known, IReadOnlyList<LiveRowSnapshot> nextRows)
    {
        if (known.Count != nextRows.Count)
        {
            return false;
        }

        for (var i = 0; i < nextRows.Count; i++)
        {
            var row = nextRows[i];
            if (!known.TryGetValue(row.Id, out var hash) || !string.Equals(hash, row.Hash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static LiveQueryDelta Reset(LiveQuerySnapshot next) =>
        new(next.Digest, true, [], next.Rows, [], [], next.Total, next.AggregateRows);

    private static LiveQueryDelta DiffRows(LiveQuerySnapshot previous, LiveQuerySnapshot next)
    {
        var previousById = new Dictionary<string, LiveRowSnapshot>(previous.Rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < previous.Rows.Count; i++)
        {
            previousById.TryAdd(previous.Rows[i].Id, previous.Rows[i]);
        }

        var nextIds = IdSet(next.Rows);
        var removed = new List<string>();
        var surviving = new List<string>(previous.Rows.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < previous.Rows.Count; i++)
        {
            var id = previous.Rows[i].Id;
            if (!seen.Add(id))
            {
                continue;
            }

            if (nextIds.Contains(id))
            {
                surviving.Add(id);
            }
            else
            {
                removed.Add(id);
            }
        }

        var put = new List<LiveRowSnapshot>();
        var changed = new List<LiveRowChange>();
        for (var i = 0; i < next.Rows.Count; i++)
        {
            var row = next.Rows[i];
            if (!previousById.TryGetValue(row.Id, out var before))
            {
                put.Add(row);
            }
            else if (!string.Equals(before.Hash, row.Hash, StringComparison.Ordinal))
            {
                changed.Add(new LiveRowChange(row.Id, row.Hash, LiveFieldDiffer.DiffRow(before, row)));
            }
        }

        var moved = DiffOrder(surviving, Ids(next.Rows));
        return new LiveQueryDelta(next.Digest, false, removed, put, changed, moved, next.Total);
    }

    private static LiveQueryDelta DiffResume(IReadOnlyDictionary<string, string> known, LiveQuerySnapshot next)
    {
        var nextIds = IdSet(next.Rows);
        var removed = new List<string>();
        foreach (var id in known.Keys)
        {
            if (!nextIds.Contains(id))
            {
                removed.Add(id);
            }
        }

        removed.Sort(StringComparer.Ordinal);
        var put = new List<LiveRowSnapshot>();
        for (var i = 0; i < next.Rows.Count; i++)
        {
            var row = next.Rows[i];
            if (!known.TryGetValue(row.Id, out var hash) || !string.Equals(hash, row.Hash, StringComparison.Ordinal))
            {
                put.Add(row);
            }
        }

        var moved = DiffOrder([], Ids(next.Rows));
        return new LiveQueryDelta(next.Digest, false, removed, put, [], moved, next.Total);
    }

    private static HashSet<string> LongestStableRun(IReadOnlyList<string> survivingOldOrder, IReadOnlyList<string> newOrder)
    {
        var newIndex = new Dictionary<string, int>(newOrder.Count, StringComparer.Ordinal);
        for (var i = 0; i < newOrder.Count; i++)
        {
            newIndex.TryAdd(newOrder[i], i);
        }

        var ids = new List<string>(survivingOldOrder.Count);
        var ranks = new List<int>(survivingOldOrder.Count);
        for (var i = 0; i < survivingOldOrder.Count; i++)
        {
            if (newIndex.TryGetValue(survivingOldOrder[i], out var rank))
            {
                ids.Add(survivingOldOrder[i]);
                ranks.Add(rank);
            }
        }

        var tails = new int[ranks.Count];
        var parents = new int[ranks.Count];
        var length = 0;
        for (var i = 0; i < ranks.Count; i++)
        {
            var low = 0;
            var high = length;
            while (low < high)
            {
                var mid = (low + high) >>> 1;
                if (ranks[tails[mid]] < ranks[i])
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            parents[i] = low > 0 ? tails[low - 1] : -1;
            tails[low] = i;
            if (low == length)
            {
                length++;
            }
        }

        var stable = new HashSet<string>(length, StringComparer.Ordinal);
        for (var cursor = length > 0 ? tails[length - 1] : -1; cursor >= 0; cursor = parents[cursor])
        {
            stable.Add(ids[cursor]);
        }

        return stable;
    }

    private static HashSet<string> IdSet(IReadOnlyList<LiveRowSnapshot> rows)
    {
        var ids = new HashSet<string>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            ids.Add(rows[i].Id);
        }

        return ids;
    }

    private static string[] Ids(IReadOnlyList<LiveRowSnapshot> rows)
    {
        var ids = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            ids[i] = rows[i].Id;
        }

        return ids;
    }
}
