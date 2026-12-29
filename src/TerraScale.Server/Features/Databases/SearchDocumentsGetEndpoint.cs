using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class SearchDocumentsGetEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    EdgeHandouts handouts,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : EdgeCachedReadEndpoint<SearchDocumentsGetRequest, SearchRequest>(dbAccess, engine, config, handouts, reads, readCache)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/search");
        Alias("/databases/{database}/collections/{collection}/search");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Search documents");
        Description("Full-text search over a collection's searchable fields with q, ranked by relevance. Combine with a where filter, include and select; match, languages, scores and idsOnly work as in the POST body; page with limit/offset (cursor and sort are rejected). Requires the read scope.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    protected override bool UsesClock(SearchRequest request) => ExpressionClasses.UsesClock(request);

    protected override ReadCacheKind CacheKind => ReadCacheKind.SearchGet;

    protected override ValueTask<IResult> ReadAsync(AuthorizedDocumentRead db, SearchDocumentsGetRequest request, CancellationToken cancellationToken) =>
        DocumentQueryStringParser.ParseSearch(request, HttpContext.Request.Query) switch
        {
            DocumentQueryInvalid invalid => Invalid(invalid),
            SearchRequest search => ResolveAsync(
                new EdgeCachedRead<SearchDocumentsGetRequest, SearchRequest>(db, request, search, DatabaseAccess.RouteValue(HttpContext, "collection"), string.Empty),
                cancellationToken),
        };

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        in EdgeCachedRead<SearchDocumentsGetRequest, SearchRequest> read,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        Engine.WriteSearchJsonAsync(read.Db.EngineKey, read.Collection, read.Query, output, cancellationToken);

    protected override ValueTask<string[]?> TagsAsync(
        in EdgeCachedRead<SearchDocumentsGetRequest, SearchRequest> read,
        CancellationToken cancellationToken) =>
        cache.TagsAsync(read.Db, read.Collection, cancellationToken, read.Query.Where, read.Query.Include);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, in EdgeCachedRead<SearchDocumentsGetRequest, SearchRequest> read) =>
        TemplateReadResults.Query(HttpContext, snapshot.Search(read.Collection, read.Query));
}
