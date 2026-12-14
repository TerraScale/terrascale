using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class AggregateDocumentsEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads) : Endpoint<AggregateRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/aggregate");
        Alias("/databases/{database}/collections/{collection}/aggregate");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Aggregate documents");
        Description("Computes count, sum, avg, min and max metrics over filtered documents, optionally grouped by fields. Requires the read scope for API keys.");
        Produces<AggregateResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(AggregateRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
            {
                ApiServiceUnavailable unavailable => unavailable,
                LiveDatabaseRead => await AggregateAsync(db.EngineKey, collection, request, cancellationToken),
                TemplateDatabaseRead template => TemplateReadResults.Aggregate(HttpContext, template.Aggregate(collection, request)),
            },
        };
    }

    private async ValueTask<IResult> AggregateAsync(string dbKey, string collection, AggregateRequest request, CancellationToken cancellationToken)
    {
        var buf = DirectJson.RentAsyncBuffer();
        var handedOff = false;
        try
        {
            var res = await engine.WriteAggregateJsonAsync(dbKey, collection, request, buf, cancellationToken);
            return res switch
            {
                DirectJsonWritten written => HandOffSuccess(written.ItemCount, buf, ref handedOff),
                CollectionNotFound nf => RequestAuth.MapEngineError(nf),
                DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
                EngineValidationFailure v => RequestAuth.MapEngineError(v),
                StorageFailure s => RequestAuth.MapEngineError(s),
            };
        }
        finally
        {
            if (!handedOff)
            {
                buf.Dispose();
            }
        }
    }

    private IResult HandOffSuccess(int count, PooledUtf8Buffer buf, ref bool handedOff)
    {
        HttpContext.Features.Set(new Analytics.DocumentWork(RowsRead: count));
        var result = DirectJson.RawUtf8(buf);
        handedOff = true;
        return result;
    }
}
