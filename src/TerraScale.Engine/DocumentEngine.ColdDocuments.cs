using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct SnapshotSegment(long Offset, ReadOnlyMemory<byte> Data, int CompressedBytes);

public sealed record ColdDocumentLookup(string Id, IReadOnlyList<IncludeSpec>? Include)
{
    public IReadOnlyList<string>? Select { get; init; }
}

public readonly record struct ProjectedColdDocument(StoredDocument Document);

public sealed record ColdTextSearch(SearchRequest Request, string Expression, IReadOnlyList<VectorSearchHit>? VectorHits);

public sealed record ColdVectorSearch(string DatabaseKey, VectorSearchRequest Request);

public readonly union ColdReadOperation(ColdDocumentLookup, QueryRequest, AggregateRequest, ColdTextSearch, ColdVectorSearch);

public sealed record ColdReadRequest(string Collection, ColdReadOperation Operation, bool SmallSnapshotOnly = false);

public readonly union ColdReadOutcome(GetDocumentOutcome, ProjectedColdDocument, QueryDocumentsOutcome, AggregateDocumentsOutcome, VectorSearchOutcome);

public sealed partial class DocumentEngine
{
    private readonly record struct SnapshotCatalog(CompiledSchemaCatalog Catalog, bool IndependentDeletes, int EstimatedBytes);

    private readonly BoundedLruCache<SnapshotCatalog> _snapshotCatalogs = new(2 * 1024 * 1024, static item => item.EstimatedBytes);
    private readonly BoundedLruCache<SnapshotPageEntry> _snapshotPages = new(9 * 1024 * 1024, static page => page.EstimatedBytes);
    private Func<string, ColdReadRequest, CancellationToken, ValueTask<ColdReadOutcome?>>? _coldReader;

    public bool TryGetSnapshotNavigation(string snapshotKey, out SnapshotNavigation? navigation)
    {
        var found = _snapshotPages.TryGet(snapshotKey, out var entry);
        navigation = entry.Navigation;
        return found && entry.Data is null;
    }

    public void RememberSnapshotNavigation(string snapshotKey, SnapshotNavigation? navigation) =>
        _snapshotPages.Set(snapshotKey, new SnapshotPageEntry(navigation, null));

    public void ForgetSnapshot(string prefix)
    {
        _snapshotCatalogs.RemovePrefix(prefix);
        _snapshotPages.RemovePrefix(prefix);
    }

    private static int CatalogBytes(CompiledSchemaCatalog catalog)
    {
        long bytes = 4096;
        foreach (var schema in catalog.Schemas.Values)
        {
            bytes += 16384L + 2L * (schema.Description?.Length ?? 0) + 1024L * (schema.Indexes.Count + schema.Relations.Count);
            foreach (var field in schema.Fields)
            {
                bytes += 4096L + 6L * (field.DefaultValue?.Length ?? 0);
                if (field.AllowedValues is { } values)
                {
                    foreach (var value in values) { bytes += 32L + 2L * value.Length; }
                }
            }
        }

        return (int)Math.Min(bytes, int.MaxValue);
    }

    public void SetColdReader(Func<string, ColdReadRequest, CancellationToken, ValueTask<ColdReadOutcome?>> reader) =>
        Volatile.Write(ref _coldReader, reader);

    private async ValueTask<GetDocumentOutcome?> ReadColdDocumentAsync(
        string databaseKey, string collection, string id, IReadOnlyList<IncludeSpec>? include,
        IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        var result = await TryReadColdAsync(databaseKey, new ColdReadRequest(collection, new ColdDocumentLookup(id, include) { Select = select }),
            cancellationToken).ConfigureAwait(false);
        if (result is not { } read) { return null; }
        if (read is ProjectedColdDocument projected) { return projected.Document; }
        if (read is not GetDocumentOutcome outcome)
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
        var batch = request.Where is { Op: FilterOperator.In, Field: "id", Value: { ValueKind: JsonValueKind.Array } values }
            && values.GetArrayLength() <= QueryLimits.MaxInValues;
        var page = request is { Where: null, IncludeTotal: false, Offset: 0, Limit: > 0 and <= 50, Sort: null or [] or [{ Field: "id" }] };
        if (!bounded && !batch && !page)
        {
            return null;
        }

        var result = await TryReadColdAsync(databaseKey, new ColdReadRequest(collection, request, SmallSnapshotOnly: !bounded), token).ConfigureAwait(false);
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
        SnapshotNavigation? navigation = null, string? snapshotKey = null)
    {
        if (!SnapshotFile.Available || rawBytes <= 0)
        {
            return null;
        }

        var pageKey = request.Operation is ColdDocumentLookup && navigation is not null ? snapshotKey : null;
        var file = new SnapshotFile(rawBytes, navigation, _snapshotPages, pageKey);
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
                    && epoch == expectedEpoch && file.Missing is null)
                {
                    if (snapshotKey is not null && _snapshotCatalogs.TryGet(snapshotKey, out var cached))
                    {
                        catalog = cached.Catalog;
                        rememberDeletes(cached.IndependentDeletes);
                    }
                    else if (await LoadCatalogForSlotAsync(null, connection, null, token).ConfigureAwait(false) is CompiledSchemaCatalog loaded
                        && file.Missing is null)
                    {
                        catalog = loaded;
                        var independent = !loaded.Schemas.Values.Any(static schema => schema.Fields.Any(static field =>
                            field is { Type: FieldType.Ref, OnDelete: OnDeleteAction.Cascade or OnDeleteAction.SetNull }));
                        rememberDeletes(independent);
                        if (snapshotKey is not null)
                        {
                            var bytes = CatalogBytes(loaded);
                            if (bytes <= _snapshotCatalogs.Capacity)
                            {
                                _snapshotCatalogs.Set(snapshotKey, new SnapshotCatalog(loaded, independent, bytes));
                            }
                        }
                    }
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

    private async ValueTask<ColdReadOutcome?> ExecuteColdReadAsync(
        ReadScope scope, ColdReadRequest request, CompiledSchemaCatalog catalog)
    {
        ColdReadOutcome result = request.Operation switch
        {
            ColdDocumentLookup lookup => await ExecuteGetDocumentCatalogAsync(scope, request.Collection,
                lookup.Id, lookup.Include, lookup.Select, catalog, scope.Token).ConfigureAwait(false),
            AggregateRequest aggregate => ExecuteAggregateCatalogSync(scope, request.Collection, aggregate, catalog, scope.Token),
            ColdTextSearch search => await ExecuteSearchCatalogAsync(scope, request.Collection, search.Request, search.Expression, catalog, search.VectorHits, scope.Token).ConfigureAwait(false),
            ColdVectorSearch vector => ExecuteColdVector(scope, request.Collection, vector, catalog),
            QueryRequest query => await ExecuteQueryCatalogAsync(scope, request.Collection, query, catalog, scope.Token).ConfigureAwait(false),
        };
        return result switch
        {
            GetDocumentOutcome doc when doc is StorageFailure => null,
            GetDocumentOutcome doc when doc is StoredDocument row && request.Operation is ColdDocumentLookup { Select.Count: > 0 } =>
                new ProjectedColdDocument(row),
            QueryDocumentsOutcome query when query is StorageFailure => null,
            AggregateDocumentsOutcome aggregate when aggregate is StorageFailure => null,
            VectorSearchOutcome vector when vector is StorageFailure => null,
            GetDocumentOutcome or ProjectedColdDocument or QueryDocumentsOutcome or AggregateDocumentsOutcome or VectorSearchOutcome => result,
        };
    }

    private VectorSearchOutcome ExecuteColdVector(ReadScope scope, string collection, ColdVectorSearch vector, CompiledSchemaCatalog catalog)
    {
        if (PrepareVectorQuery(vector.Request) is not PreparedVectorQuery prepared)
        {
            return new EngineValidationFailure("Vector search request is invalid.");
        }

        var db = SqliteRaw.GetHandle(scope.Conn);
        return ExecuteVectorSearchRaw(vector.DatabaseKey, null, db, SqliteAdapter.GetPooledHandleState(db),
            catalog, collection, vector.Request, prepared, scope.Token);
    }
}
