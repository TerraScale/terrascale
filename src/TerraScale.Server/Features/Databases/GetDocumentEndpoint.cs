using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class GetDocumentEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    EdgeHandouts handouts,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : EdgeCachedReadEndpoint<GetDocumentRequest, DocumentReadOptions>(dbAccess, engine, config, handouts, reads, readCache)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Get document");
        Description("Returns one document by id. Use include to embed related documents and select to return only some fields. Requires the read scope.");
        Produces<StoredDocument>(StatusCodes.Status200OK);
    }

    protected override ReadCacheKind CacheKind => ReadCacheKind.GetDocument;

    protected override bool CacheOnFirstRead(DocumentReadOptions query) => query.Include is { Count: > 0 };

    protected override ValueTask<IResult> ReadAsync(AuthorizedDocumentRead db, GetDocumentRequest request, CancellationToken cancellationToken) =>
        DocumentQueryStringParser.ParseRead(request) switch
        {
            DocumentQueryInvalid invalid => Invalid(invalid),
            DocumentReadOptions options => ResolveAsync(
                new EdgeCachedRead<GetDocumentRequest, DocumentReadOptions>(db, request, options, DatabaseAccess.RouteValue(HttpContext, "collection"), DatabaseAccess.RouteValue(HttpContext, "id")),
                cancellationToken),
        };

    protected override bool TryBuildQueryKey(GetDocumentRequest request, out string? queryKey) =>
        ReadResponseCache.TryBuildGetDocumentQueryKey(request.Include, request.Select, out queryKey);

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        in EdgeCachedRead<GetDocumentRequest, DocumentReadOptions> read,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        Engine.WriteDocumentJsonAsync(read.Db.EngineKey, read.Collection, read.Id, output, read.Query.Include, read.Query.Select, cancellationToken);

    protected override ValueTask<string[]?> TagsAsync(
        in EdgeCachedRead<GetDocumentRequest, DocumentReadOptions> read,
        CancellationToken cancellationToken) =>
        cache.TagsAsync(read.Db, read.Collection, cancellationToken, include: read.Query.Include, id: read.Id);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, in EdgeCachedRead<GetDocumentRequest, DocumentReadOptions> read) =>
        TemplateReadResults.Document(HttpContext, snapshot.Document(read.Collection, read.Id, read.Query));
}
