using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DatabaseExportPosition(string Collection, string Id);

public readonly record struct DatabaseExported(
    int Count,
    DatabaseExportPosition? Next,
    long Queues = 0,
    long QueueMessages = 0,
    long QueueDedupKeys = 0);

public readonly union DatabaseExportOutcome(DatabaseExported, StorageFailure);

public sealed partial class DocumentEngine
{
    private sealed class ExportFrame(string collection, int limit)
    {
        private readonly byte[] _open = Encoding.UTF8.GetBytes($"{{\"collection\":\"{collection}\",");

        public string Collection => collection;

        public string? LastId { get; private set; }

        public int Open(PipeWriter destination, ref ReadOnlySpan<byte> document, int count)
        {
            if (count + 1 == limit)
            {
                var id = document["{\"id\":\""u8.Length..];
                Note(id[..id.IndexOf((byte)'"')], count);
            }

            destination.Write(_open);
            document = document[1..];
            return _open.Length;
        }

        public void Note(ReadOnlySpan<byte> id, int count)
        {
            if (count + 1 == limit)
            {
                LastId = Encoding.UTF8.GetString(id);
            }
        }
    }

    public async ValueTask<DatabaseExportOutcome> ExportDatabaseAsync(
        string databaseKey,
        DatabaseExportPosition? after,
        int limit,
        PipeWriter destination,
        CancellationToken cancellationToken = default) =>
        await ExportDatabaseAsync(databaseKey, after, limit, destination, includeQueues: false, cancellationToken).ConfigureAwait(false);

    public async ValueTask<DatabaseExportOutcome> ExportDatabaseAsync(
        string databaseKey,
        DatabaseExportPosition? after,
        int limit,
        PipeWriter destination,
        bool includeQueues,
        CancellationToken cancellationToken = default) =>
        await ExportDatabaseCoreAsync(databaseKey, after, limit, destination, includeQueues, false, cancellationToken).ConfigureAwait(false);

    public ValueTask<DatabaseExportOutcome> ExportQueuesAsync(string databaseKey, PipeWriter destination, CancellationToken cancellationToken = default) =>
        ExportDatabaseCoreAsync(databaseKey, null, MaxExportLimit, destination, true, true, cancellationToken);

    private async ValueTask<DatabaseExportOutcome> ExportDatabaseCoreAsync(
        string databaseKey,
        DatabaseExportPosition? after,
        int limit,
        PipeWriter destination,
        bool includeQueues,
        bool queuesOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxExportLimit);
        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ExportSnapshotAsync(conn, databaseKey, after, limit, destination, includeQueues, queuesOnly, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new DatabaseExported(0, null),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<DatabaseExportOutcome> ExportSnapshotAsync(
        SqliteConnection conn,
        string databaseKey,
        DatabaseExportPosition? after,
        int limit,
        PipeWriter destination,
        bool includeQueues,
        bool queuesOnly,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var db = SqliteRaw.GetHandle(conn);
            var state = SqliteAdapter.GetPooledHandleState(db);
            if (!TryBeginDeferredRaw(db, state, out var refused))
            {
                return refused;
            }

            try
            {
                EnsureDictionariesLoadedRaw(db, databaseKey);
                DatabaseExportOutcome outcome = queuesOnly ? new DatabaseExported(0, null) : await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false) switch
                {
                    StorageFailure f => f,
                    CompiledSchemaCatalog catalog => await ExportCollectionsAsync(conn, catalog, after, limit, destination, cancellationToken).ConfigureAwait(false),
                };
                if (!includeQueues || outcome is not DatabaseExported { Next: null } done || IsPlatformDatabaseKey(databaseKey))
                {
                    return outcome;
                }

                try
                {
                    var store = new QueueStore(db, state, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
                    var (counts, error) = await store.ExportSnapshotAsync(destination, cancellationToken).ConfigureAwait(false);
                    return error is { } fail
                        ? fail
                        : done with { Queues = counts.Queues, QueueMessages = counts.Messages, QueueDedupKeys = counts.DedupKeys };
                }
                catch (SqliteException ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var primary = ex.SqliteErrorCode & 0xFF;
                    return primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED
                        ? StorageFailure.Busy(ex.Message)
                        : new StorageFailure(ex.Message);
                }
            }
            finally
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
            }
        }
    }

    private static async ValueTask<DatabaseExportOutcome> ExportCollectionsAsync(
        SqliteConnection conn,
        CompiledSchemaCatalog catalog,
        DatabaseExportPosition? after,
        int limit,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        var written = 0;
        foreach (var compiled in catalog.Collections.Values.OrderBy(static collection => collection.Schema.Name, StringComparer.Ordinal))
        {
            var name = compiled.Schema.Name;
            var order = after is { } position ? string.CompareOrdinal(name, position.Collection) : 1;
            if (order < 0)
            {
                continue;
            }

            var remaining = limit - written;
            var frame = new ExportFrame(name, remaining);
            var parameters = new List<(string Name, object? Value)>(3) { ("@_limit", remaining), ("@_offset", 0) };
            var predicate = "1 = 1";
            if (order == 0 && after is { } resumed)
            {
                predicate = "t0.id > @_after";
                parameters.Add(("@_after", resumed.Id));
            }

            var exported = TryBuildNativeExportSelect(compiled, projection: null, out var select, out var hasExtra, out var typedFields)
                ? await ExecuteNativeJsonExportAsync(conn, compiled, projection: null, select, predicate, "t0.id ASC", parameters, hasExtra, typedFields, ndjson: true, frame, destination, cancellationToken).ConfigureAwait(false)
                : await ExecuteWideExportAsync(conn, compiled, projection: null, predicate, "t0.id ASC", parameters, ndjson: true, frame, destination, cancellationToken).ConfigureAwait(false);
            switch (exported)
            {
                case ExportCompleted done:
                    written += done.Count;
                    break;
                case StorageFailure failure:
                    return failure;
                case CollectionNotFound:
                case EngineValidationFailure:
                    return new StorageFailure($"Collection '{name}' could not be exported.");
            }

            if (written == limit && frame.LastId is { } last)
            {
                return new DatabaseExported(written, new DatabaseExportPosition(name, last));
            }
        }

        return new DatabaseExported(written, null);
    }
}
