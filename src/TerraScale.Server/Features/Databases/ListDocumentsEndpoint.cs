using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    EdgeHandouts handouts,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : EdgeCachedReadEndpoint<ListDocumentsRequest, QueryRequest>(dbAccess, engine, config, handouts, reads, readCache)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents");
        Alias("/databases/{database}/collections/{collection}/documents");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("List documents");
        Description("Lists documents in a collection with optional where filter (shorthand or canonical JSON), comma-separated sort/include/select, and limit/offset or cursor paging. Requires the read scope; honors X-TerraScale-Bookmark for read-your-writes.");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    protected override bool UsesClock(QueryRequest request) => ExpressionClasses.UsesClock(request);

    protected override ReadCacheKind CacheKind => ReadCacheKind.ListDocuments;

    protected override ValueTask<IResult> ReadAsync(AuthorizedDocumentRead db, ListDocumentsRequest request, CancellationToken cancellationToken) =>
        DocumentQueryStringParser.ParseQuery(request) switch
        {
            DocumentQueryInvalid invalid => Invalid(invalid),
            QueryRequest query => ResolveAsync(
                new EdgeCachedRead<ListDocumentsRequest, QueryRequest>(db, request, query, DatabaseAccess.RouteValue(HttpContext, "collection"), string.Empty),
                cancellationToken),
        };

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        in EdgeCachedRead<ListDocumentsRequest, QueryRequest> read,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        Engine.WriteQueryJsonAsync(read.Db.EngineKey, read.Collection, read.Query, output, cancellationToken);

    protected override ValueTask<string[]?> TagsAsync(
        in EdgeCachedRead<ListDocumentsRequest, QueryRequest> read,
        CancellationToken cancellationToken) =>
        cache.TagsAsync(read.Db, read.Collection, cancellationToken, read.Query.Where, read.Query.Include);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, in EdgeCachedRead<ListDocumentsRequest, QueryRequest> read) =>
        TemplateReadResults.Query(HttpContext, snapshot.Query(read.Collection, read.Query));
}
