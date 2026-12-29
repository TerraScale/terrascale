using System.Buffers;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class VectorSearchDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : CachedPostEndpoint<VectorSearchRequest, VectorSearchOutcome>(dbAccess, engine, reads, readCache)
{
    private readonly union VectorRead(VectorSearchResult, IResult);

    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/vector-search");
        Alias("/databases/{database}/collections/{collection}/vector-search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents by vector");
        Description("Ranks documents by exact cosine similarity between `vector` and the numeric array stored in `field`, highest score first and ties by ascending id. "
            + "Vectors hold 1 to 4096 finite numbers and `limit` accepts 1 to 1000 (default 10). `where` uses the query filter syntax. "
            + "Documents whose field is missing, not a numeric array, of a different dimension, non-finite or zero magnitude are skipped. "
            + "Each request may scan at most 20000 matching vectors and 64 MiB of vector data; larger scans fail with 422 `vector_search_budget_exceeded` instead of returning partial results. "
            + "Requires the read scope for API keys.");
        Accepts<VectorSearchRequest>("application/json");
        Produces<VectorSearchResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status422UnprocessableEntity);
    }

    protected override ReadCacheKind CacheKind => ReadCacheKind.VectorSearch;

    protected override bool UsesClock(VectorSearchRequest request) => ExpressionClasses.UsesClock(request.Where);

    protected override ValueTask<VectorSearchOutcome> WriteAsync(
        string dbKey, string collection, VectorSearchRequest request, IBufferWriter<byte> output, CancellationToken cancellationToken) =>
        Engine.VectorSearchAsync(dbKey, collection, request, cancellationToken);

    private protected override BufferedReadOutcome Complete(VectorSearchOutcome outcome, IBufferWriter<byte> output) =>
        Map(outcome) switch
        {
            VectorSearchResult result => WriteResult(output, result),
            IResult error => error,
        };

    private static DirectJsonWritten WriteResult(IBufferWriter<byte> output, VectorSearchResult result)
    {
        using var writer = new Utf8JsonWriter(output, DirectJson.WriterOptions);
        JsonSerializer.Serialize(writer, result.Response, ServerJson.Options);
        return new DirectJsonWritten(checked((int)result.RowsRead));
    }

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, string collection, VectorSearchRequest request)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext);
        return Map(snapshot.VectorSearch(collection, request)) switch
        {
            VectorSearchResult result => Results.Json(result.Response, ServerJson.Options),
            IResult error => error,
        };
    }

    private static VectorRead Map(VectorSearchOutcome outcome) =>
        outcome switch
        {
            VectorSearchResult result => result,
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            VectorSearchBudgetExceeded exceeded => RequestAuth.ErrorResult(StatusCodes.Status422UnprocessableEntity, "vector_search_budget_exceeded", exceeded.Message),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
}
