using System.Buffers;
using System.Buffers.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CountDocumentsEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    EdgeHandouts handouts,
    ReadCacheDependencies cache,
    TenantReadView reads,
    ReadResponseCache readCache) : EdgeCachedReadEndpoint<CountDocumentsRequest, QueryRequest>(dbAccess, engine, config, handouts, reads, readCache)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/count");
        Alias("/databases/{database}/collections/{collection}/count");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Count documents");
        Description("Counts the documents in a collection, optionally narrowed by a where filter (shorthand such as {\"status\":\"open\"} or canonical JSON). Requires the read scope; honors X-TerraScale-Bookmark for read-your-writes.");
        Produces<CountDocumentsResponse>(StatusCodes.Status200OK);
    }

    protected override bool UsesClock(QueryRequest request) => ExpressionClasses.UsesClock(request);

    protected override ReadCacheKind CacheKind => ReadCacheKind.Count;

    protected override ValueTask<IResult> ReadAsync(AuthorizedDocumentRead db, CountDocumentsRequest request, CancellationToken cancellationToken) =>
        DocumentQueryStringParser.ParseCount(request) switch
        {
            DocumentQueryInvalid invalid => Invalid(invalid),
            QueryRequest query => ResolveAsync(
                new EdgeCachedRead<CountDocumentsRequest, QueryRequest>(db, request, query, DatabaseAccess.RouteValue(HttpContext, "collection"), string.Empty),
                cancellationToken),
        };

    protected override ValueTask<DirectJsonReadOutcome> WriteAsync(
        in EdgeCachedRead<CountDocumentsRequest, QueryRequest> read,
        IBufferWriter<byte> output,
        CancellationToken cancellationToken) =>
        WriteCountAsync(Engine.CountDocumentsAsync(read.Db.EngineKey, read.Collection, read.Query.Where, cancellationToken), output);

    protected override ValueTask<string[]?> TagsAsync(
        in EdgeCachedRead<CountDocumentsRequest, QueryRequest> read,
        CancellationToken cancellationToken) =>
        cache.TagsAsync(read.Db, read.Collection, cancellationToken, read.Query.Where);

    protected override IResult ReadTemplate(TemplateDatabaseRead snapshot, in EdgeCachedRead<CountDocumentsRequest, QueryRequest> read) =>
        TemplateReadResults.Count(HttpContext, snapshot.Count(read.Collection, read.Query));

    private static async ValueTask<DirectJsonReadOutcome> WriteCountAsync(ValueTask<CountDocumentsOutcome> counted, IBufferWriter<byte> output) =>
        await counted switch
        {
            long count => WriteCount(count, output),
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => invalid,
            StorageFailure failure => failure,
        };

    private static DirectJsonWritten WriteCount(long count, IBufferWriter<byte> output)
    {
        var target = output.GetSpan(32);
        "{\"count\":"u8.CopyTo(target);
        Utf8Formatter.TryFormat(count, target[9..], out var digits);
        target[9 + digits] = (byte)'}';
        output.Advance(10 + digits);
        return new DirectJsonWritten(1);
    }
}
