using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly ConcurrentDictionary<string, StrongBox<long>> _readCacheEpochs = new(StringComparer.Ordinal);

    public long GetDatabaseWriteEpoch(string databaseKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseKey);
        return _readCacheEpochs.TryGetValue(databaseKey, out var box) ? Interlocked.Read(ref box.Value) : 0L;
    }

    public void BumpDatabaseWriteEpoch(string databaseKey)
    {
        if (string.IsNullOrEmpty(databaseKey))
        {
            return;
        }

        var box = _readCacheEpochs.GetOrAdd(databaseKey, static _ => new StrongBox<long>(0L));
        Interlocked.Increment(ref box.Value);
    }
}
