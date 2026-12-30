using System.Buffers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : CachedReadEndpoint<SearchRequest>(dbAccess, engine, reads, readCache)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents (body)");
        Description("Full-text search with a JSON body: query, optional where filter, include, select and limit/offset. Results are ranked by relevance. match any also finds documents with only some of the words, languages also matches plurals and other word forms in pt and en, idsOnly returns ids and scores only (limit up to 1000), and vector joins a vector ranking with the same filter. Requires the read scope for API keys.");
        Accepts<SearchRequest>("application/json");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    protected override bool UsesClock(SearchRequest request) => ExpressionClasses.UsesClock(request);

    protected override ReadCacheKind CacheKind => ReadCacheKind.SearchPost;

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        string dbKey,
        string collection,
        SearchRequest request,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        Engine.WriteSearchJsonAsync(dbKey, collection, request, output, cancellationToken);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, string collection, SearchRequest request) =>
        TemplateReadResults.Query(HttpContext, snapshot.Search(collection, request));
}
