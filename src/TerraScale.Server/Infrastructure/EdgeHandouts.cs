using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TerraScale.Server.Infrastructure;

public sealed class EdgeHandouts(ServerConfig config, TimeProvider timeProvider)
{
    private const int TagSlots = 1 << 18;
    private const int DatabaseSlots = 1 << 12;
    private const int StoringMarginSeconds = 60;
    private const long SavedFormat = 0x31_54_55_4F_44_4E_41_48;
    private const long SavedTrustedMs = 60_000;
    private const int SavedHeaderBytes = 4 * sizeof(long);
    private const int SavedBytes = SavedHeaderBytes + (TagSlots * sizeof(uint)) + SHA256.HashSizeInBytes;
    private readonly string _savedPath = Path.Combine(config.DataDirectory, "edge-handouts.bin");
    private readonly long? _serverRanAtMs = LastServerRunMs(config.DataDirectory);
    private readonly long _started = timeProvider.GetTimestamp();
    private readonly uint[] _handedOutMs = new uint[TagSlots];
    private readonly long[] _changes = new long[DatabaseSlots];
    private long _startedAtMs;
    private bool _ready;
    private bool _closed;

    public long NowMs => _startedAtMs + (long)timeProvider.GetElapsedTime(_started).TotalMilliseconds;

    public long CacheLifetimeMs => (config.ReadCdnTtlSeconds + (long)config.ReadCdnSwrSeconds + StoringMarginSeconds) * 1000;

    public long Changes(string databaseKey) => Volatile.Read(ref _changes[Slot(databaseKey, DatabaseSlots)]);

    public void NoteChange(string databaseKey) => Interlocked.Increment(ref _changes[Slot(databaseKey, DatabaseSlots)]);

    public bool TryHandOut(DatabaseInfo database, string databaseKey, long changesBeforeRead, string[] tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (EdgeCacheRules.NeverCached(database))
        {
            return false;
        }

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
        return Changes(databaseKey) == changesBeforeRead && !Volatile.Read(ref _closed);
    }

    public void Restore()
    {
        if (!config.CloudflarePurgeEnabled)
        {
            return;
        }

        _ready = true;
        if (TakeSaved() is not { Length: SavedBytes } saved
            || !SHA256.HashData(saved.AsSpan(..^SHA256.HashSizeInBytes)).AsSpan().SequenceEqual(saved.AsSpan(^SHA256.HashSizeInBytes..))
            || Header(saved, 0) != SavedFormat
            || Header(saved, 1) != CacheLifetimeMs
            || _serverRanAtMs is not { } ranAtMs
            || ranAtMs > Header(saved, 2))
        {
            return;
        }

        var awayMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - Header(saved, 2);
        if (awayMs is >= 0 and < SavedTrustedMs)
        {
            _startedAtMs = Header(saved, 3) + awayMs;
            saved.AsSpan(SavedHeaderBytes..^SHA256.HashSizeInBytes).CopyTo(MemoryMarshal.AsBytes(_handedOutMs.AsSpan()));
        }
    }

    public void Save()
    {
        if (!_ready)
        {
            return;
        }

        Volatile.Write(ref _closed, true);
        Interlocked.MemoryBarrier();
        var saved = new byte[SavedBytes];
        long[] header = [SavedFormat, CacheLifetimeMs, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), NowMs];
        for (var i = 0; i < header.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(saved.AsSpan(i * sizeof(long)), header[i]);
        }

        MemoryMarshal.AsBytes(_handedOutMs.AsSpan()).CopyTo(saved.AsSpan(SavedHeaderBytes));
        SHA256.HashData(saved.AsSpan(..^SHA256.HashSizeInBytes), saved.AsSpan(^SHA256.HashSizeInBytes..));
        try
        {
            using var file = new FileStream(_savedPath, FileMode.Create, FileAccess.Write, FileShare.None);
            file.Write(saved);
            file.Flush(flushToDisk: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static long? LastServerRunMs(string dataDirectory)
    {
        var catalog = Path.Combine(dataDirectory, "files.sqlite");
        return File.Exists(catalog)
            ? Math.Max(WrittenMs(catalog), WrittenMs($"{catalog}-wal"))
            : null;

        static long WrittenMs(string path) => new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
    }

    private byte[]? TakeSaved()
    {
        try
        {
            if (!File.Exists(_savedPath))
            {
                return null;
            }

            byte[] saved;
            using (var file = new FileStream(_savedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                saved = new byte[Math.Min(file.Length, SavedBytes + 1)];
                file.ReadExactly(saved);
                file.SetLength(0);
                file.Flush(flushToDisk: true);
            }

            File.Delete(_savedPath);
            return saved;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long Header(byte[] saved, int index) => BinaryPrimitives.ReadInt64LittleEndian(saved.AsSpan(index * sizeof(long)));

    public bool HandedOutWithin(long ms, string tag) =>
        unchecked((uint)NowMs - Volatile.Read(ref _handedOutMs[Slot(tag, TagSlots)])) <= ms;

    public bool HandedOutWithin(long ms, string projectId, string database, string collection, string? documentId) =>
        HandedOutWithin(ms, ReadCacheHeaders.CollectionTag(projectId, database, collection))
        || HandedOutWithin(ms, documentId is { Length: > 0 }
            ? ReadCacheHeaders.DocumentTag(projectId, database, collection, documentId)
            : ReadCacheHeaders.AllDocumentsTag(projectId, database, collection));

    private static int Slot(string key, int slots)
    {
        var hash = 2166136261u;
        foreach (var letter in key)
        {
            hash = unchecked((hash ^ letter) * 16777619u);
        }

        return (int)((hash ^ (hash >> 15)) & (uint)(slots - 1));
    }
}
