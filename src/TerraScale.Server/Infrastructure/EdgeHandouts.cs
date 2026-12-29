namespace TerraScale.Server.Infrastructure;

public sealed class EdgeHandouts(ServerConfig config, TimeProvider timeProvider)
{
    private const int TagSlots = 1 << 18;
    private const int DatabaseSlots = 1 << 12;
    private const int StoringMarginSeconds = 60;
    private readonly long _started = timeProvider.GetTimestamp();
    private readonly uint[] _handedOutMs = new uint[TagSlots];
    private readonly long[] _changes = new long[DatabaseSlots];

    public long NowMs => (long)timeProvider.GetElapsedTime(_started).TotalMilliseconds;

    public long CacheLifetimeMs => (config.ReadCdnTtlSeconds + (long)config.ReadCdnSwrSeconds + StoringMarginSeconds) * 1000;

    public long Changes(string databaseKey) => Volatile.Read(ref _changes[Slot(databaseKey, DatabaseSlots)]);

    public void NoteChange(string databaseKey) => Interlocked.Increment(ref _changes[Slot(databaseKey, DatabaseSlots)]);

    public bool TryHandOut(string databaseKey, long changesBeforeRead, string[] tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (!config.CloudflarePurgeEnabled)
        {
            return true;
        }

        var nowMs = unchecked((uint)NowMs);
        foreach (var tag in tags)
        {
            Volatile.Write(ref _handedOutMs[Slot(tag, TagSlots)], nowMs);
        }

        Interlocked.MemoryBarrier();
        return Changes(databaseKey) == changesBeforeRead;
    }

    public bool HandedOutWithin(long ms, string tag) =>
        unchecked((uint)NowMs - Volatile.Read(ref _handedOutMs[Slot(tag, TagSlots)])) <= ms;

    public bool HandedOutWithin(long ms, string projectId, string database, string collection, string? documentId) =>
        HandedOutWithin(ms, ReadCacheHeaders.CollectionTag(projectId, database, collection))
        || HandedOutWithin(ms, documentId is { Length: > 0 }
            ? ReadCacheHeaders.DocumentTag(projectId, database, collection, documentId)
            : ReadCacheHeaders.AllDocumentsTag(projectId, database, collection));

    private static int Slot(string key, int slots) => key.GetHashCode(StringComparison.Ordinal) & (slots - 1);
}
