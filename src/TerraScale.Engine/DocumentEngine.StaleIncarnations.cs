using System.Collections.Concurrent;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly ConcurrentDictionary<(string DatabaseKey, string Collection), StaleIncarnationCounter> _staleIncarnations = new();

    private sealed class StaleIncarnationCounter
    {
        public int Total;

        public int Unreported;
    }

    public IReadOnlyList<StaleIncarnationSupersedes> GetStaleIncarnationSupersedes()
    {
        var counts = new List<StaleIncarnationSupersedes>();
        foreach (var (key, counter) in _staleIncarnations)
        {
            counts.Add(new StaleIncarnationSupersedes(key.DatabaseKey, key.Collection, Volatile.Read(ref counter.Total)));
        }

        counts.Sort(CompareStaleIncarnations);
        return counts;
    }

    public IReadOnlyList<StaleIncarnationSupersedes> TakeUnreportedStaleIncarnations()
    {
        var counts = new List<StaleIncarnationSupersedes>();
        foreach (var (key, counter) in _staleIncarnations)
        {
            if (Interlocked.Exchange(ref counter.Unreported, 0) is var unreported and > 0)
            {
                counts.Add(new StaleIncarnationSupersedes(key.DatabaseKey, key.Collection, unreported));
            }
        }

        counts.Sort(CompareStaleIncarnations);
        return counts;
    }

    private void RecordStaleIncarnations(string databaseKey, RemoteBatchTally tally, StorageFailure? finalized)
    {
        if (finalized is not null || tally.StaleIncarnations is not { } counts)
        {
            return;
        }

        foreach (var (collection, count) in counts)
        {
            var counter = _staleIncarnations.GetOrAdd((databaseKey, collection), static _ => new StaleIncarnationCounter());
            Interlocked.Add(ref counter.Total, count);
            Interlocked.Add(ref counter.Unreported, count);
        }
    }

    private void ForgetStaleIncarnations(string databaseKey)
    {
        foreach (var key in _staleIncarnations.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                _staleIncarnations.TryRemove(key, out _);
            }
        }
    }

    private static int CompareStaleIncarnations(StaleIncarnationSupersedes left, StaleIncarnationSupersedes right)
    {
        var byDatabase = string.CompareOrdinal(left.DatabaseKey, right.DatabaseKey);
        return byDatabase != 0 ? byDatabase : string.CompareOrdinal(left.Collection, right.Collection);
    }
}
