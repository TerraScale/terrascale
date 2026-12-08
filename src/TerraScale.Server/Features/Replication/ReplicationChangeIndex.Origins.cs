using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationChangeIndex
{
    private Action<string, int>? _originsWanted;

    public void OnOriginsWanted(Action<string, int> listener) => Volatile.Write(ref _originsWanted, listener);

    public void CompleteOrigins(string databaseKey, int version, IReadOnlyDictionary<string, long> read)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.OriginsVersion != version)
            {
                return;
            }

            entry.OriginsRequested = false;
            if (!entry.Held || entry.Removed || entry.Origins is not null)
            {
                return;
            }

            entry.Origins = MergeMax(read, entry.PendingOrigins);
            entry.PendingOrigins = null;
            foreach (var (_, seq) in entry.Origins)
            {
                entry.LastSeq = Math.Max(entry.LastSeq, seq);
            }
        }

        MarkDirty(entry);
    }

    public void ReleaseOrigins(string databaseKey, int version)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.OriginsVersion == version)
            {
                entry.OriginsRequested = false;
            }
        }
    }

    private static int? NoteOrigins(Entry entry, IReadOnlyList<OpLogEntry> entries)
    {
        var target = entry.Origins ?? (entry.PendingOrigins ??= new Dictionary<string, long>(StringComparer.Ordinal));
        for (var i = 0; i < entries.Count; i++)
        {
            var origin = entries[i].OriginNode;
            target[origin] = target.TryGetValue(origin, out var seq) ? Math.Max(seq, entries[i].Seq) : entries[i].Seq;
        }

        if (entry.Origins is not null || entry.OriginsRequested)
        {
            return null;
        }

        entry.OriginsRequested = true;
        return entry.OriginsVersion;
    }

    private static bool AdoptOrigins(Entry entry, IReadOnlyDictionary<string, long>? origins, bool replaced)
    {
        if (replaced)
        {
            var had = entry.Origins is not null || entry.PendingOrigins is not null;
            ForgetOrigins(entry);
            if (origins is null)
            {
                return !had;
            }
        }

        if (origins is null)
        {
            return true;
        }

        var merged = MergeMax(origins, entry.Origins ?? entry.PendingOrigins);
        var same = entry.Origins is { } known && SameOrigins(known, merged);
        entry.Origins = merged;
        entry.PendingOrigins = null;
        entry.OriginsRequested = false;
        return same;
    }

    private static int? RecheckOrigins(Entry entry)
    {
        if (entry.Origins is not { } known || entry.Cold || CoversThrough(known, entry.LastSeq))
        {
            return null;
        }

        entry.PendingOrigins = known;
        entry.Origins = null;
        entry.OriginsRequested = true;
        return entry.OriginsVersion;
    }

    private static int ForgetOrigins(Entry entry)
    {
        entry.Origins = null;
        entry.PendingOrigins = null;
        entry.OriginsRequested = false;
        return ++entry.OriginsVersion;
    }

    private void RequestOrigins(string databaseKey, int? version)
    {
        if (version is { } wanted)
        {
            Volatile.Read(ref _originsWanted)?.Invoke(databaseKey, wanted);
        }
    }

    private static bool CoversThrough(IReadOnlyDictionary<string, long> origins, long lastSeq)
    {
        var highest = 0L;
        foreach (var (_, seq) in origins)
        {
            highest = Math.Max(highest, seq);
        }

        return highest >= lastSeq;
    }

    private static Dictionary<string, long> MergeMax(IReadOnlyDictionary<string, long> first, Dictionary<string, long>? second)
    {
        var merged = new Dictionary<string, long>(first.Count + (second?.Count ?? 0), StringComparer.Ordinal);
        foreach (var (origin, seq) in first)
        {
            merged[origin] = seq;
        }

        if (second is not null)
        {
            foreach (var (origin, seq) in second)
            {
                merged[origin] = merged.TryGetValue(origin, out var known) ? Math.Max(known, seq) : seq;
            }
        }

        return merged;
    }

    private static bool SameOrigins(Dictionary<string, long> current, Dictionary<string, long> next)
    {
        if (current.Count != next.Count)
        {
            return false;
        }

        foreach (var (origin, seq) in next)
        {
            if (!current.TryGetValue(origin, out var known) || known != seq)
            {
                return false;
            }
        }

        return true;
    }
}
