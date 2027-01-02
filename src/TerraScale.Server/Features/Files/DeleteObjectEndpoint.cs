using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteObjectEndpoint(
    RequestAuth auth,
    FileCatalogStore catalog,
    FileObjectService files,
    BillingStore billingStore,
    PlatformEventBus events,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        Alias("/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Summary("Delete object");
        Description("Deletes an object by key. Requires the write scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        return ObjectKeys.ValidateRequest(HttpContext) switch
        {
            InvalidObjectKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            ValidObjectKey key => await AuthorizeAndDeleteAsync(projectId, bucketName, key.Value, cancellationToken),
        };
    }

    private async ValueTask<IResult> AuthorizeAndDeleteAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeFilesAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ResolveAndDeleteAsync(granted.Project, FileScope.Bucket(HttpContext, bucketName), key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndDeleteAsync(ProjectInfo project, string bucketName, string key, CancellationToken cancellationToken)
    {
        var bucket = await catalog.GetBucketByNameAsync(project.Id, bucketName, cancellationToken);
        return bucket switch
        {
            FileBucketRecord rec => await DeleteAsync(project, rec, key, cancellationToken),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(ProjectInfo project, FileBucketRecord bucket, string key, CancellationToken cancellationToken)
    {
        if (ObjectLookup.ValidateKey(HttpContext, key) is InvalidObjectKey invalid)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message);
        }

        var del = await catalog.DeleteObjectAsync(bucket.Id, key, ObjectHttp.WriteConditions(HttpContext.Request), cancellationToken);
        return del switch
        {
            DeletedObjectResult deleted => CompleteDelete(project, bucket.Name, deleted.Key),
            FileCatalogPreconditionFailed failed => RequestAuth.ErrorResult(StatusCodes.Status412PreconditionFailed, "precondition_failed", failed.Message),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult CompleteDelete(ProjectInfo project, string bucketName, string key)
    {
        billingStore.InvalidateProjectStorageQuota(project.OwnerId, project.Id);
        files.SignalDeleteJobs();
        events.Publish(new FileDeletedEvent(project.Id, FileCatalogStore.LogicalBucketName(bucketName), key, timeProvider.GetUtcNow(), FileScope.TenantId(HttpContext)));
        return Results.Json(new DeletedResponse(key), ServerJson.Options);
    }
}
