using System.Buffers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class AggregateDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    TenantReadView reads,
    ReadResponseCache readCache) : CachedReadEndpoint<AggregateRequest>(dbAccess, engine, reads, readCache)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/aggregate");
        Alias("/databases/{database}/collections/{collection}/aggregate");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Aggregate documents");
        Description("Computes count, sum, avg, min and max metrics over filtered documents, optionally grouped by fields. Requires the read scope for API keys.");
        Accepts<AggregateRequest>("application/json");
        Produces<AggregateResponse>(StatusCodes.Status200OK);
    }

    protected override bool UsesClock(AggregateRequest request) => ExpressionClasses.UsesClock(request);

    protected override ReadCacheKind CacheKind => ReadCacheKind.Aggregate;

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        string dbKey,
        string collection,
        AggregateRequest request,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        Engine.WriteAggregateJsonAsync(dbKey, collection, request, output, cancellationToken);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, string collection, AggregateRequest request) =>
        TemplateReadResults.Aggregate(HttpContext, snapshot.Aggregate(collection, request));
}
