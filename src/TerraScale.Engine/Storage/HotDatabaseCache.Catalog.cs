using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public sealed partial class DbLeaseSlot
{
    private const string ReadCatalogSql = "SELECT 1 FROM _ts_catalog_version;";
    private static readonly TimeSpan SettleAfter = TimeSpan.FromMilliseconds(150);

    private int _settling;

    internal bool IsSettling => Volatile.Read(ref _settling) != 0;

    internal void TryInstallCatalog(int expectedVersion, CompiledSchemaCatalog catalog)
    {
        lock (_catalogLock)
        {
            if (_schemaVersion == expectedVersion)
            {
                Volatile.Write(ref _catalog, catalog);
            }
        }
    }

    internal void InvalidateCatalog()
    {
        lock (_catalogLock)
        {
            Volatile.Write(ref _catalog, null);
            Volatile.Write(ref _schemaVersion, _schemaVersion + 1);
        }

        CancelPendingGroupWrites();
    }

    internal void ChangeCatalog(CollectionDefinition? changed = null)
    {
        var stored = changed is null ? null : SharedDefinitions.Parse(EngineJson.SerializeSchema(changed)) switch
        {
            CollectionDefinition definition => definition,
            JsonParseFailed => null,
        };
        lock (_catalogLock)
        {
            Volatile.Write(ref _catalog, stored is null ? null : _catalog?.With(stored));
            Volatile.Write(ref _schemaVersion, _schemaVersion + 1);
            if (_settling == 0)
            {
                Volatile.Write(ref _settling, 1);
                _ = Task.Run(SettleAsync);
            }
        }

        CancelPendingGroupWrites();
        ReleaseLive();
    }

    internal void ReleaseLive()
    {
        while (true)
        {
            LiveConnectionEntry? entry;
            lock (_poolLock)
            {
                if (_overflowCount == 0)
                {
                    break;
                }

                entry = _overflowPool[--_overflowCount];
                _overflowPool[_overflowCount] = null;
            }

            Close(entry);
        }

        Close(Interlocked.Exchange(ref _fastLive, null));
    }

    private async Task SettleAsync()
    {
        try
        {
            while (true)
            {
                var seen = SchemaVersion;
                await Task.Delay(SettleAfter).ConfigureAwait(false);
                if (SchemaVersion != seen)
                {
                    continue;
                }

                RereadCatalog();
                lock (_catalogLock)
                {
                    if (_schemaVersion == seen)
                    {
                        Volatile.Write(ref _settling, 0);
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or ObjectDisposedException or InvalidOperationException)
        {
            Volatile.Write(ref _settling, 0);
        }
    }

    private void RereadCatalog()
    {
        if (!TryEnterHotReader())
        {
            return;
        }

        try
        {
            RawHotEntry? kept = null;
            for (var i = 0; i < _rawPool.Length; i++)
            {
                if (Interlocked.Exchange(ref _rawPool[i], null) is not { } reader)
                {
                    continue;
                }

                if (kept is null && raw.sqlite3_exec(reader.Handle, ReadCatalogSql) == raw.SQLITE_OK)
                {
                    kept = reader;
                    continue;
                }

                Close(reader);
            }

            if (kept is not null && Interlocked.CompareExchange(ref _rawPool[0], kept, null) is not null)
            {
                Close(kept);
            }

            if (Interlocked.Exchange(ref _rawWriter, null) is { } writer
                && (raw.sqlite3_exec(writer.Handle, ReadCatalogSql) != raw.SQLITE_OK || Interlocked.CompareExchange(ref _rawWriter, writer, null) is not null))
            {
                Close(writer);
            }
        }
        finally
        {
            ExitReader();
        }
    }
}
