using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record DocumentVersion(long Hlc, string OriginNode);

public sealed record VersionedDocument(StoredDocument Document, DocumentVersion? Version);

public readonly union VersionedDocumentsOutcome(IReadOnlyList<VersionedDocument>, CollectionNotFound, EngineValidationFailure, StorageFailure);

public readonly union DeleteMarkOutcome(bool, StorageFailure);

public sealed partial class DocumentEngine
{
    public async ValueTask<DeleteMarkOutcome> HasDeleteMarkAsync(string databaseKey, string collectionName, string documentId, CancellationToken cancellationToken = default)
    {
        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunReadAsync<DeleteMarkOutcome>(
                conn,
                async scope => await SqliteAdapter.ScalarAsync(
                    scope.Conn,
                    scope.Tx,
                    "SELECT EXISTS (SELECT 1 FROM _ts_doc_versions WHERE collection = @collection AND doc_id = @id AND deleted = 1);",
                    [("@collection", collectionName), ("@id", documentId)],
                    scope.Token).ConfigureAwait(false) switch
                {
                    SqliteScalarValue found => found.Value is long and not 0,
                    SqliteUniqueViolation u => new StorageFailure(u.Detail),
                    SqliteForeignKeyViolation k => new StorageFailure(k.Detail),
                    SqliteConstraintViolation c => new StorageFailure(c.Detail),
                    SqliteBusy b => StorageFailure.Busy(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => false,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public const int MaxVersionedDocumentsPerRead = QueryLimits.MaxInValues;

    public async ValueTask<VersionedDocumentsOutcome> ReadVersionedDocumentsAsync(
        string databaseKey,
        string collectionName,
        IReadOnlyList<string> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentNullException.ThrowIfNull(documentIds);
        if (documentIds.Count == 0)
        {
            return Array.Empty<VersionedDocument>();
        }

        if (documentIds.Count > MaxVersionedDocumentsPerRead)
        {
            return new EngineValidationFailure($"At most {MaxVersionedDocumentsPerRead} documents can be read at once; got {documentIds.Count}.");
        }

        if (documentIds.Any(static id => !Identifiers.IsValidDocumentId(id)))
        {
            return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage);
        }

        var opened = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunReadAsync<VersionedDocumentsOutcome>(
                conn,
                scope => LoadAndReadVersionedAsync(scope, collectionName, documentIds, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => Array.Empty<VersionedDocument>(),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<VersionedDocumentsOutcome> LoadAndReadVersionedAsync(
        ReadScope scope,
        string collectionName,
        IReadOnlyList<string> documentIds,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            Dictionary<string, CollectionDefinition> schemas when schemas.TryGetValue(collectionName, out var schema) =>
                await ReadVersionedRowsAsync(scope, schema, documentIds, cancellationToken).ConfigureAwait(false),
            Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
        };
    }

    private static async ValueTask<VersionedDocumentsOutcome> ReadVersionedRowsAsync(
        ReadScope scope,
        CollectionDefinition schema,
        IReadOnlyList<string> documentIds,
        CancellationToken cancellationToken)
    {
        var names = new string[documentIds.Count];
        var idParameters = new List<(string Name, object? Value)>(documentIds.Count);
        for (var i = 0; i < documentIds.Count; i++)
        {
            names[i] = $"@id{i}";
            idParameters.Add((names[i], documentIds[i]));
        }

        var inList = string.Join(", ", names);
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var documents = await SqliteAdapter.QueryAsync(
            scope.Conn,
            scope.Tx,
            $"SELECT {DocumentCodec.BuildSelectColumns(schema, "t0")} FROM {table} t0 WHERE t0.id IN ({inList}) ORDER BY t0.id;",
            idParameters,
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);
        return documents switch
        {
            IReadOnlyList<StoredDocument> { Count: 0 } => Array.Empty<VersionedDocument>(),
            IReadOnlyList<StoredDocument> rows => await ReadVersionsAsync(scope, schema.Name, rows, inList, idParameters, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<VersionedDocumentsOutcome> ReadVersionsAsync(
        ReadScope scope,
        string collectionName,
        IReadOnlyList<StoredDocument> rows,
        string inList,
        IReadOnlyList<(string Name, object? Value)> idParameters,
        CancellationToken cancellationToken)
    {
        var versions = await SqliteAdapter.QueryAsync(
            scope.Conn,
            scope.Tx,
            $"SELECT doc_id, hlc, origin_node FROM _ts_doc_versions WHERE collection = @collection AND deleted = 0 AND doc_id IN ({inList});",
            [("@collection", collectionName), .. idParameters],
            static reader => (Id: reader.GetString(0), Version: new DocumentVersion(reader.GetInt64(1), reader.GetString(2))),
            cancellationToken).ConfigureAwait(false);
        return versions switch
        {
            IReadOnlyList<(string Id, DocumentVersion Version)> found => Pair(rows, found),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static VersionedDocument[] Pair(IReadOnlyList<StoredDocument> documents, IReadOnlyList<(string Id, DocumentVersion Version)> versions)
    {
        var byId = versions.ToDictionary(static pair => pair.Id, static pair => pair.Version, StringComparer.Ordinal);
        return [.. documents.Select(document => new VersionedDocument(document, byId.GetValueOrDefault(document.Id)))];
    }
}
