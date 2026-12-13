using System.Buffers;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct SnapshotDocumentsWritten(bool IndependentDeletes);

public readonly union SnapshotDocumentsOutcome(SnapshotDocumentsWritten, StorageFailure);

public sealed partial class DocumentEngine
{
    private Func<string, string, string, CancellationToken, ValueTask<GetDocumentOutcome?>>? _coldDocumentReader;

    public void SetColdDocumentReader(Func<string, string, string, CancellationToken, ValueTask<GetDocumentOutcome?>> reader) =>
        Volatile.Write(ref _coldDocumentReader, reader);

    private async ValueTask<GetDocumentOutcome?> ReadColdDocumentAsync(
        string databaseKey, string collection, string id, IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _coldDocumentReader) is not { } read || !Identifiers.IsValidDatabaseKey(databaseKey)
            || databaseKey == SystemDatabaseKey || DatabaseExists(databaseKey))
        {
            return null;
        }

        var result = await read(databaseKey, collection, id, cancellationToken).ConfigureAwait(false);
        return result is { } outcome && select is { Count: > 0 } ? ProjectSingle(outcome, select, null) : result;
    }

    public static async ValueTask<SnapshotDocumentsOutcome> StreamSnapshotDocumentsAsync(
        string path, Func<string, string, ReadOnlyMemory<byte>, ValueTask<bool>> append, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString();
        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var loaded = await LoadCatalogForSlotAsync(null, connection, null, cancellationToken).ConfigureAwait(false);
            if (loaded is not CompiledSchemaCatalog catalog)
            {
                return new StorageFailure("Cannot read the snapshot catalog.");
            }

            var db = SqliteRaw.GetHandle(connection);
            var buffer = new ArrayBufferWriter<byte>();
            foreach (var (name, collection) in catalog.Collections.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
            {
                var sql = $"SELECT {collection.SelectColumnsT0} FROM {collection.QuotedTable} t0 ORDER BY t0.id COLLATE BINARY;";
                if (SqliteRaw.Prepare(db, sql, out var stmt) is { } error)
                {
                    return new StorageFailure(SqliteRaw.ExtractErrorDetail(error));
                }

                using (stmt)
                {
                    if (!await append(name, string.Empty, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false))
                    {
                        return new StorageFailure("Snapshot index limit exceeded.");
                    }

                    int rc;
                    while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var document = DocumentCodec.ReadRowRaw(collection, stmt);
                        buffer.ResetWrittenCount();
                        StoredDocumentJsonConverter.WriteDocumentUtf8(buffer, document);
                        if (!await append(name, document.Id, buffer.WrittenMemory).ConfigureAwait(false))
                        {
                            return new StorageFailure("Snapshot index limit exceeded.");
                        }
                    }

                    if (rc != raw.SQLITE_DONE)
                    {
                        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
                    }
                }
            }

            var independent = !catalog.Schemas.Values.Any(static schema => schema.Fields.Any(static field =>
                field is { Type: FieldType.Ref, OnDelete: OnDeleteAction.Cascade or OnDeleteAction.SetNull }));
            return new SnapshotDocumentsWritten(independent);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or FormatException or InvalidDataException)
        {
            return new StorageFailure(ex.Message);
        }
    }
}
