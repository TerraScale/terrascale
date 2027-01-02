using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct ForkSnapshotRead(long Documents, int Collections, string Versions);
public readonly union ForkSnapshotOutcome(ForkSnapshotRead, StorageFailure);

public sealed partial class DocumentEngine
{
    public async ValueTask<CountDocumentsOutcome> CountForkDocumentsAsync(string databaseKey, IReadOnlyList<CollectionDefinition> collections, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(collections);
        if (await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection connection)
        {
            return new StorageFailure("Could not open the source database.");
        }

        await using var owned = connection;
        Dictionary<string, long> counts = new(StringComparer.Ordinal);
        long total = 0;
        foreach (var collection in collections)
        {
            var result = await CountRowsAsync(connection, Identifiers.CollectionTable(collection.Name), counts, cancellationToken).ConfigureAwait(false);
            if (result is not long count)
            {
                return new StorageFailure("Could not count the source documents.");
            }
            total += count;
        }
        return total;
    }

    public async ValueTask<ForkSnapshotOutcome> ReadForkSnapshotAsync(
        string databaseKey,
        bool includeDocuments,
        Func<IReadOnlyList<CreateCollectionRequest>, CancellationToken, ValueTask<bool>> acceptSchema,
        string? destinationKey,
        Func<int, CancellationToken, ValueTask<bool>> acceptBatch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acceptSchema);
        ArgumentNullException.ThrowIfNull(acceptBatch);
        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection connection => await ReadForkAsync(connection, databaseKey, includeDocuments, acceptSchema, destinationKey, acceptBatch, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new StorageFailure("The database is unavailable."),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    private async ValueTask<ForkSnapshotOutcome> ReadForkAsync(
        SqliteConnection connection,
        string databaseKey,
        bool includeDocuments,
        Func<IReadOnlyList<CreateCollectionRequest>, CancellationToken, ValueTask<bool>> acceptSchema,
        string? destinationKey,
        Func<int, CancellationToken, ValueTask<bool>> acceptBatch,
        CancellationToken cancellationToken)
    {
        await using var owned = connection;
        var db = SqliteRaw.GetHandle(connection);
        var state = SqliteAdapter.GetPooledHandleState(db);
        if (!TryBeginDeferredRaw(db, state, out var refused))
        {
            return refused;
        }

        try
        {
            var loaded = await LoadCatalogSnapshotAsync(connection, null, cancellationToken).ConfigureAwait(false);
            if (loaded is not Dictionary<string, CollectionDefinition> schemas)
            {
                return new StorageFailure("The schema could not be read.");
            }

            var requests = schemas.Values.OrderBy(static schema => schema.Name, StringComparer.Ordinal).Select(static s => new CreateCollectionRequest(s.Name, s.Mode, s.Fields, s.Indexes, s.Relations, s.Description)).ToArray();
            var ordered = CollectionOrder.TargetsFirst(requests) switch
            {
                IReadOnlyList<CreateCollectionRequest> sorted => sorted,
                CollectionCircle => requests,
            };
            if (!await acceptSchema(ordered, cancellationToken).ConfigureAwait(false))
            {
                return new StorageFailure("The schema could not be copied.");
            }

            var wal = connection.DataSource + "-wal";
            var initialBytes = FileLength(wal);
            using var versions = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long count = 0;
            if (includeDocuments)
            {
                EnsureDictionariesLoadedRaw(db, databaseKey);
                foreach (var request in ordered)
                {
                    var schema = schemas[request.Name];
                    var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
                    var columns = destinationKey is null ? "t0.id, t0._created_at, t0._updated_at" : DocumentCodec.BuildSelectColumns(schema, "t0");
                    var sql = $"SELECT {columns} FROM {table} t0 WHERE t0.id > @after ORDER BY t0.id LIMIT 500;";
                    var after = string.Empty;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (destinationKey is not null && FileLength(wal) - initialBytes > 256L * 1024 * 1024)
                        {
                            return new StorageFailure("The source write log grew too quickly.");
                        }

                        var bytes = 0L;
                        var page = await SqliteAdapter.QueryAsync(connection, null, sql, [("@after", after)],
                            reader => ForkRow(db, schema, reader, destinationKey is null), row => (bytes += ForkRowBytes(row)) < 2 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
                        if (page is not IReadOnlyList<StoredDocument> rows)
                        {
                            return new StorageFailure("A collection could not be read.");
                        }

                        if (rows.Count == 0)
                        {
                            break;
                        }

                        foreach (var row in rows)
                        {
                            HashVersion(versions, schema.Name, row);
                        }

                        if (destinationKey is not null && !await WriteForkPageAsync(destinationKey, schema.Name, rows, cancellationToken).ConfigureAwait(false)
                            || !await acceptBatch(rows.Count, cancellationToken).ConfigureAwait(false))
                        {
                            return new StorageFailure("A batch could not be copied.");
                        }

                        count += rows.Count;
                        after = rows[^1].Id;
                    }
                }
            }

            return new ForkSnapshotRead(count, schemas.Count, Convert.ToHexString(versions.GetHashAndReset()));
        }
        finally
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
        }
    }

    private static StoredDocument ForkRow(sqlite3 db, CollectionDefinition schema, SqliteDataReader reader, bool versionsOnly)
    {
        if (!versionsOnly && schema.Mode != CollectionMode.Schemaless)
        {
            return DocumentCodec.ReadRow(schema, reader, db);
        }

        if (versionsOnly)
        {
            return new StoredDocument(reader.GetString(0), QueryCompiler.ParseTimestamp(reader.GetString(1)),
                QueryCompiler.ParseTimestamp(reader.GetString(2)), RawJsonDocumentData.Empty);
        }

        var rawBytes = reader.GetFieldValue<byte[]>(3);
        var decoded = DocumentCodec.DecodeSpanIfEncoded(rawBytes, db, out var owner);
        var jsonBytes = owner ?? (decoded.Length == rawBytes.Length ? rawBytes : decoded.ToArray());
        return new StoredDocument(reader.GetString(0), QueryCompiler.ParseTimestamp(reader.GetString(1)),
            QueryCompiler.ParseTimestamp(reader.GetString(2)), new RawJsonDocumentData(jsonBytes));
    }

    private static long ForkRowBytes(StoredDocument row)
    {
        if (row.Data is RawJsonDocumentData raw)
        {
            return raw.Utf8Json.Length + row.Id.Length + 64;
        }

        long bytes = row.Id.Length + 64;
        foreach (var field in row.Data)
        {
            bytes += Encoding.UTF8.GetByteCount(field.Key) + Encoding.UTF8.GetByteCount(field.Value.GetRawText()) + 4;
        }
        return bytes;
    }

    private static void HashVersion(IncrementalHash versions, string collection, StoredDocument row)
    {
        Span<byte> buffer = stackalloc byte[256];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, row.CreatedAt.UtcTicks);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[8..], row.UpdatedAt.UtcTicks);
        var offset = 16 + Encoding.UTF8.GetBytes(collection, buffer[16..]);
        buffer[offset++] = 0;
        offset += Encoding.UTF8.GetBytes(row.Id, buffer[offset..]);
        buffer[offset++] = 0;
        versions.AppendData(buffer[..offset]);
    }
}
