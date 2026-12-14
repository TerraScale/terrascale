using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PlatformSyncMarked(string DatabaseKey);

public readonly record struct PlatformSyncCleared(string DatabaseKey);

public readonly record struct PlatformSyncWriteFailed(string DatabaseKey, string Detail);

public readonly union PlatformSyncLedgerOutcome(PlatformSyncMarked, PlatformSyncCleared, PlatformSyncWriteFailed);

public sealed class PlatformSyncLedger(string stateDirectory)
{
    public const string FilePrefix = "platform-sync-";
    public const string FileSuffix = ".pending";

    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);

    public bool IsPending(string databaseKey)
    {
        if (_pending.ContainsKey(databaseKey))
        {
            return true;
        }

        if (!File.Exists(PathFor(databaseKey)))
        {
            return false;
        }

        _pending[databaseKey] = 0;
        return true;
    }

    public PlatformSyncLedgerOutcome MarkPending(string databaseKey, DateTimeOffset at)
    {
        var path = PathFor(databaseKey);
        try
        {
            Directory.CreateDirectory(stateDirectory);
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(Encoding.UTF8.GetBytes(at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
                stream.Flush(flushToDisk: true);
            }

            _pending[databaseKey] = 0;
            return new PlatformSyncMarked(databaseKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _pending[databaseKey] = 0;
            return new PlatformSyncWriteFailed(databaseKey, ex.Message);
        }
    }

    public PlatformSyncLedgerOutcome Clear(string databaseKey)
    {
        if (!_pending.ContainsKey(databaseKey))
        {
            return new PlatformSyncCleared(databaseKey);
        }

        try
        {
            File.Delete(PathFor(databaseKey));
            _pending.TryRemove(databaseKey, out _);
            return new PlatformSyncCleared(databaseKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PlatformSyncWriteFailed(databaseKey, ex.Message);
        }
    }

    private string PathFor(string databaseKey) => Path.Combine(stateDirectory, $"{FilePrefix}{databaseKey.TrimStart('_')}{FileSuffix}");
}
