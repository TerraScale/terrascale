using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public interface IDatabaseOpeningGate
{
    ValueTask<IDatabaseOpening> EnterAsync(long likelyBytes, CancellationToken cancellationToken);
}

public interface IDatabaseOpening : IDisposable
{
    void Needs(long bytes);
}

public sealed partial class DocumentEngine
{
    private const long LeastOpeningBytes = 512 * 1024;
    private const long MostOpeningBytes = 24 * 1024 * 1024;
    private const int OpeningBytesPerSchemaByte = 16;
    private const int OpeningBytesPerFileByte = 3;

    private readonly ConcurrentDictionary<string, long> _openingBytes = new(StringComparer.Ordinal);
    private IDatabaseOpeningGate? _openingGate;

    public int OpenDatabases => _hot.Count;

    public bool IsOpen(string databaseKey) => _hot.IsHot(databaseKey);

    public void UseOpeningGate(IDatabaseOpeningGate? gate) => Volatile.Write(ref _openingGate, gate);

    public int CloseLeastUsed(int max, TimeSpan unusedFor, Func<string, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var unusedSince = timeProvider.GetTimestamp() - (long)(unusedFor.TotalSeconds * timeProvider.TimestampFrequency);
        var evicted = new List<DbLeaseSlot>();
        _hot.CloseLeastUsed(max, unusedSince, key => IsPlatformDatabaseKey(key) || keep(key), evicted);
        ReleaseEvicted(evicted);
        return evicted.Count;
    }

    public static void ReturnFreeMemory() => NativeAllocator.ReturnFreeMemory();

    private async ValueTask<IDatabaseOpening?> EnterOpeningAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _openingGate) is { } gate && !IsPlatformDatabaseKey(databaseKey)
            ? await gate.EnterAsync(LikelyOpeningBytes(databaseKey), cancellationToken).ConfigureAwait(false)
            : null;

    private long LikelyOpeningBytes(string databaseKey) =>
        _openingBytes.TryGetValue(databaseKey, out var known)
            ? known
            : Math.Clamp(ApproximateDiskBytes(DatabasePath(databaseKey)) * OpeningBytesPerFileByte, LeastOpeningBytes, MostOpeningBytes);

    private SqliteConnection Opened(string databaseKey, SqliteConnection connection, IDatabaseOpening? opening)
    {
        if (opening is not null
            && raw.sqlite3_db_status(connection.Handle, raw.SQLITE_DBSTATUS_SCHEMA_USED, out var schemaBytes, out _, 0) == raw.SQLITE_OK)
        {
            var bytes = Math.Clamp((long)schemaBytes * OpeningBytesPerSchemaByte, LeastOpeningBytes, MostOpeningBytes);
            _openingBytes[databaseKey] = bytes;
            opening.Needs(bytes);
        }

        return connection;
    }
}
