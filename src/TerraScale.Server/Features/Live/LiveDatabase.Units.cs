using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed partial class LiveDatabase
{
    private void CollectLight(LiveTick tick, List<LiveSharedQuery> due, HashSet<LiveSharedQuery>? opening)
    {
        if (due.Count == 0)
        {
            return;
        }

        var round = _round == 0 ? _dirtyOrder : _round;
        var light = due.FindAll(query => Urgent(query, opening) || query.DirtyOrder <= round);
        if (light.Count == 0)
        {
            round = _dirtyOrder;
            light = due;
        }

        _round = round;
        var budget = _config.TickSlice.TotalMilliseconds;
        var total = 0.0;
        foreach (var query in due)
        {
            total += Estimate(query);
        }

        if (total <= budget)
        {
            foreach (var query in due)
            {
                Add(tick, query);
            }

            return;
        }

        light.Sort((a, b) => Urgent(a, opening) != Urgent(b, opening) ? (Urgent(a, opening) ? -1 : 1) : a.DirtyOrder.CompareTo(b.DirtyOrder));
        var pool = new HashSet<LiveSharedQuery>(due, ReferenceEqualityComparer.Instance);
        var unit = new List<LiveSharedQuery>();
        var spent = 0.0;
        foreach (var seed in light)
        {
            if (spent >= budget)
            {
                break;
            }

            if (!pool.Contains(seed))
            {
                continue;
            }

            if (!_subscribers.TryGetValue(seed, out var streams) || streams.Count == 0)
            {
                if (tick.Members.Count == 0 || spent + Estimate(seed) <= budget)
                {
                    spent += Take(tick, pool, seed);
                }

                continue;
            }

            foreach (var stream in streams)
            {
                spent += TakeUnit(tick, pool, unit, stream, budget - spent);
                if (spent >= budget)
                {
                    break;
                }
            }
        }

        tick.RoundOpen = light.Exists(pool.Contains);
        tick.Carried = pool.Count > 0;
    }

    private double TakeUnit(LiveTick tick, HashSet<LiveSharedQuery> pool, List<LiveSharedQuery> unit, LiveStreamSession stream, double room)
    {
        unit.Clear();
        var cost = 0.0;
        var steady = 0.0;
        foreach (var query in stream.Shared)
        {
            if (pool.Contains(query))
            {
                unit.Add(query);
                cost += Estimate(query);
                steady += Steady(query);
            }
        }

        if (unit.Count == 0)
        {
            return 0;
        }

        if (steady <= _config.UnitBound.TotalMilliseconds)
        {
            if (tick.Members.Count > 0 && cost > room)
            {
                return 0;
            }

            if (cost > _config.TickSlice.TotalMilliseconds)
            {
                tick.Expanded = true;
            }

            foreach (var query in unit)
            {
                Take(tick, pool, query);
            }

            return cost;
        }

        unit.Sort(static (a, b) => a.DirtyOrder.CompareTo(b.DirtyOrder));
        var spent = 0.0;
        foreach (var query in unit)
        {
            if (tick.Members.Count > 0 && spent + Estimate(query) > room)
            {
                break;
            }

            spent += Take(tick, pool, query);
        }

        return spent;
    }

    private bool Spread(IReadOnlyList<LiveSharedQuery> shared, long[] fresh, long[] changed)
    {
        var cost = 0.0;
        for (var i = 0; i < shared.Count; i++)
        {
            var query = shared[i];
            fresh[i] = long.MaxValue;
            changed[i] = -1;
            if (Heavy(query))
            {
                continue;
            }

            cost += Steady(query);
            if (query.Latest is not { Outcome: LiveQuerySnapshot })
            {
                continue;
            }

            changed[i] = query.ChangedSeq;
            if (Pending(query))
            {
                fresh[i] = query.MinDirtySeq - 1;
            }
        }

        return cost > _config.UnitBound.TotalMilliseconds;
    }

    private static bool Holds(long[] fresh, long[] changed)
    {
        var first = long.MaxValue;
        var second = long.MaxValue;
        var firstAt = -1;
        for (var i = 0; i < fresh.Length; i++)
        {
            if (fresh[i] < first)
            {
                second = first;
                first = fresh[i];
                firstAt = i;
            }
            else if (fresh[i] < second)
            {
                second = fresh[i];
            }
        }

        for (var i = 0; i < changed.Length; i++)
        {
            if (changed[i] > (i == firstAt ? second : first))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Pending(LiveSharedQuery query) =>
        query.Dirty && !query.Failing && query.Latest is { Outcome: LiveQuerySnapshot };

    private HashSet<LiveStreamSession>? Unhold(LiveSharedQuery query, HashSet<LiveStreamSession>? notify)
    {
        if (!_subscribers.TryGetValue(query, out var streams))
        {
            return notify;
        }

        foreach (var stream in streams)
        {
            if (stream.Holding)
            {
                notify ??= new HashSet<LiveStreamSession>(ReferenceEqualityComparer.Instance);
                notify.Add(stream);
            }
        }

        return notify;
    }
}
