using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class GetDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Produces<StoredDocument>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var includeParam = HttpContext.Request.Query["include"].ToString();
        IReadOnlyList<IncludeSpec>? includes = null;
        if (includeParam.Length > 0)
        {
            var names = includeParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            includes = names.Select(static n => new IncludeSpec(n)).ToArray();
        }

        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await GetAsync(db.EngineKey, collection, id, includes, cancellationToken),
        };
    }

    private async ValueTask<IResult> GetAsync(
        string dbKey,
        string collection,
        string id,
        IReadOnlyList<IncludeSpec>? includes,
        CancellationToken cancellationToken)
    {
        var res = await engine.GetDocumentAsync(dbKey, collection, id, includes, cancellationToken);
        return res switch
        {
            StoredDocument doc => Results.Json(doc, ServerJsonContext.Default.StoredDocument),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
