using System.Buffers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class QueryDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : CachedReadEndpoint<QueryRequest>(dbAccess, engine, reads, readCache)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/query");
        Alias("/databases/{database}/collections/{collection}/query");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Query documents");
        Description("Queries documents with a JSON body: where filter (shorthand or canonical), sort, include, select and limit/offset or cursor paging. Requires the read scope for API keys.");
        Accepts<QueryRequest>("application/json");
        Produces<QueryResponse>(StatusCodes.Status200OK);
    }

    protected override bool UsesClock(QueryRequest request) => ExpressionClasses.UsesClock(request);

    protected override ReadCacheKind CacheKind => ReadCacheKind.QueryPost;

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        string dbKey,
        string collection,
        QueryRequest request,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        Engine.WriteQueryJsonAsync(dbKey, collection, request, output, cancellationToken);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, string collection, QueryRequest request) =>
        TemplateReadResults.Query(HttpContext, snapshot.Query(collection, request));
}
