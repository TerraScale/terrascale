using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class HeadObjectEndpoint(RequestAuth auth, FileCatalogStore catalog) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Verbs(HttpMethods.Head);
        Route("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        Alias("/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Summary("Get object metadata");
        Description("Returns an object's headers (size, content type, ETag) without the body. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces(StatusCodes.Status200OK);
        Produces(StatusCodes.Status304NotModified);
        Produces(StatusCodes.Status404NotFound);
        Produces(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        return ObjectKeys.ValidateRequest(HttpContext) switch
        {
            InvalidObjectKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            ValidObjectKey key => await AuthorizeAndHeadAsync(projectId, bucketName, key.Value, cancellationToken),
        };
    }

    private async ValueTask<IResult> AuthorizeAndHeadAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeFilesAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ObjectLookup.ResolveAsync(
                HttpContext,
                catalog,
                granted.Project.Id,
                FileScope.Bucket(HttpContext, bucketName),
                key,
                (_, obj) => ValueTask.FromResult(Describe(obj.ToObjectInfo())),
                cancellationToken),
        };
    }

    private IResult Describe(ObjectInfo meta)
    {
        var response = HttpContext.Response;
        ObjectHttp.SetValidators(response, meta);
        switch (ObjectHttp.EvaluatePreconditions(HttpContext.Request, meta))
        {
            case PreconditionEvaluation.PreconditionFailed:
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
            case PreconditionEvaluation.NotModified:
                return Results.StatusCode(StatusCodes.Status304NotModified);
            case PreconditionEvaluation.Proceed:
                break;
        }

        var contentType = ObjectContentTypes.Normalize(meta.ContentType);
        ObjectHttp.SetSecurityHeaders(response, meta, contentType, HttpContext.Request);
        response.ContentType = contentType;
        response.Headers.ContentLength = meta.SizeBytes;
        response.Headers.AcceptRanges = "bytes";
        return Results.StatusCode(StatusCodes.Status200OK);
    }
}
