using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class VectorSearchDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads) : Endpoint<VectorSearchRequest, IResult>
{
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
        Produces<VectorSearchResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status422UnprocessableEntity);
    }

    public override async ValueTask<IResult> HandleAsync(VectorSearchRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
            {
                ApiServiceUnavailable unavailable => unavailable,
                LiveDatabaseRead => Map(await engine.VectorSearchAsync(db.EngineKey, collection, request, cancellationToken), request),
                TemplateDatabaseRead template => Map(template.VectorSearch(collection, request)),
            },
        };
    }

    private IResult Map(VectorSearchOutcome outcome, VectorSearchRequest? liveRequest = null)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        return outcome switch
        {
            VectorSearchResult result => Found(result, liveRequest),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            VectorSearchBudgetExceeded exceeded => RequestAuth.ErrorResult(StatusCodes.Status422UnprocessableEntity, "vector_search_budget_exceeded", exceeded.Message),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    private IResult Found(VectorSearchResult result, VectorSearchRequest? liveRequest)
    {
        if (liveRequest is not null && !ExpressionClasses.UsesClock(liveRequest.Where))
        {
            ReadCacheHeaders.AllowPrivateCache(HttpContext);
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsRead: result.RowsRead);
        return Results.Json(result.Response, ServerJson.Options);
    }
}
