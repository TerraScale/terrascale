using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct SnapshotSegment(long Offset, byte[] Data, int CompressedBytes);

public sealed record ColdDocumentLookup(string Id, IReadOnlyList<IncludeSpec>? Include);

public readonly union ColdReadOperation(ColdDocumentLookup, QueryRequest);

public sealed record ColdReadRequest(string Collection, ColdReadOperation Operation);

public readonly union ColdReadOutcome(GetDocumentOutcome, QueryDocumentsOutcome);

public sealed partial class DocumentEngine
{
    private Func<string, ColdReadRequest, CancellationToken, ValueTask<ColdReadOutcome?>>? _coldReader;

    public void SetColdReader(Func<string, ColdReadRequest, CancellationToken, ValueTask<ColdReadOutcome?>> reader) =>
        Volatile.Write(ref _coldReader, reader);

    private async ValueTask<GetDocumentOutcome?> ReadColdDocumentAsync(
        string databaseKey, string collection, string id, IReadOnlyList<IncludeSpec>? include,
        IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        var result = await TryReadColdAsync(databaseKey, new ColdReadRequest(collection, new ColdDocumentLookup(id, include)),
            cancellationToken).ConfigureAwait(false);
        if (result is not { } read || read is not GetDocumentOutcome outcome)
        {
            return null;
        }

        return select is { Count: > 0 } ? ProjectSingle(outcome, select, include) : outcome;
    }

    private async ValueTask<QueryDocumentsOutcome?> ReadColdQueryAsync(
        string databaseKey, string collection, QueryRequest request, CancellationToken token)
    {
        var bounded = request.Where switch
        {
            { Op: FilterOperator.Eq, Field: "id" } => true,
            { Op: FilterOperator.In, Field: "id", Value: { ValueKind: JsonValueKind.Array } ids } => ids.GetArrayLength() <= 8,
            null => request is { IncludeTotal: false, Offset: 0, Limit: > 0 and <= 16, Sort: null or [] or [{ Field: "id" }] },
            FilterNode => false,
        };
        if (!bounded)
        {
            return null;
        }

        var result = await TryReadColdAsync(databaseKey, new ColdReadRequest(collection, request), token).ConfigureAwait(false);
        if (result is not { } read || read is not QueryDocumentsOutcome outcome)
        {
            return null;
        }

        return outcome;
    }

    private ValueTask<ColdReadOutcome?> TryReadColdAsync(string databaseKey, ColdReadRequest request, CancellationToken token) =>
        Volatile.Read(ref _coldReader) is { } read && Identifiers.IsValidDatabaseKey(databaseKey)
            && !IsPlatformDatabaseKey(databaseKey) && !DatabaseExists(databaseKey)
                ? read(databaseKey, request, token)
                : ValueTask.FromResult<ColdReadOutcome?>(null);

    public async ValueTask<ColdReadOutcome?> ReadSnapshotAsync(
        ColdReadRequest request, long rawBytes, long expectedEpoch,
        Func<long, int, int, CancellationToken, ValueTask<SnapshotSegment?>> fetch, Action<bool> rememberDeletes, CancellationToken token,
        SnapshotNavigation? navigation = null)
    {
        if (!SnapshotFile.Available || rawBytes <= 0)
        {
            return null;
        }

        var file = new SnapshotFile(rawBytes, navigation);
        var remainingRaw = 8 * 1024 * 1024;
        var remainingCompressed = 4 * 1024 * 1024;
        CompiledSchemaCatalog? catalog = null;
        long? next = navigation is null ? 0 : null;
        var fetched = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (next is long offset)
            {
                if (fetched++ >= 24 || remainingRaw <= 0 || remainingCompressed <= 0
                    || await fetch(offset, remainingRaw, remainingCompressed, token).ConfigureAwait(false) is not { } segment
                    || segment.Data.Length > remainingRaw || segment.CompressedBytes <= 0
                    || segment.CompressedBytes > remainingCompressed || !file.TryAdd(offset, segment))
                {
                    return null;
                }

                remainingRaw -= segment.Data.Length;
                remainingCompressed -= segment.CompressedBytes;
            }

            try
            {
                using var connection = SnapshotFile.CreateConnection();
                file.Open(connection);
                if (catalog is null
                    && await ReadMetaLongAsync(connection, null, RestoreEpochMetaKey, token).ConfigureAwait(false) is long epoch
                    && epoch == expectedEpoch
                    && await LoadCatalogForSlotAsync(null, connection, null, token).ConfigureAwait(false) is CompiledSchemaCatalog loaded
                    && file.Missing is null)
                {
                    catalog = loaded;
                    rememberDeletes(!loaded.Schemas.Values.Any(static schema => schema.Fields.Any(static field =>
                        field is { Type: FieldType.Ref, OnDelete: OnDeleteAction.Cascade or OnDeleteAction.SetNull })));
                }

                if (catalog is not null)
                {
                    var result = await WithinDeadlineAsync<ColdReadOutcome?>(connection, SqliteAdapter.ReadCommandTimeout,
                        ct => ExecuteColdReadAsync(new ReadScope(connection, null, ct), request, catalog),
                        static timeout => null, token).ConfigureAwait(false);
                    if (file.Missing is null)
                    {
                        return result;
                    }
                }
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or FormatException or InvalidDataException)
            {
                if (file.Missing is null)
                {
                    return null;
                }
            }

            if (file.Missing is not long missing)
            {
                return null;
            }

            next = missing;
        }
    }

    private static async ValueTask<ColdReadOutcome?> ExecuteColdReadAsync(
        ReadScope scope, ColdReadRequest request, CompiledSchemaCatalog catalog)
    {
        ColdReadOutcome result = request.Operation switch
        {
            ColdDocumentLookup lookup => await ExecuteGetDocumentCatalogAsync(scope, request.Collection,
                lookup.Id, lookup.Include, null, catalog, scope.Token).ConfigureAwait(false),
            QueryRequest query => await ExecuteQueryCatalogAsync(scope, request.Collection, query, catalog, scope.Token).ConfigureAwait(false),
        };
        return result switch
        {
            GetDocumentOutcome doc when doc is StorageFailure => null,
            QueryDocumentsOutcome query when query is StorageFailure => null,
            GetDocumentOutcome or QueryDocumentsOutcome => result,
        };
    }
}
