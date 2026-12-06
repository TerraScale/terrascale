using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteBucketEndpoint(RequestAuth auth, SystemStore systemStore, TieredBlobStore blobs, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}");
        Alias("/buckets/{bucket}");
        AuthenticateInHandler();
        Tags("Files");
        Summary("Delete bucket");
        Description("Deletes a bucket and every object in it. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucket = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DeleteAsync(granted.Project.Id, bucket, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string bucket, CancellationToken cancellationToken)
    {
        var res = await systemStore.DeleteBucketAsync(projectId, bucket, cancellationToken);
        return res switch
        {
            bool => await audit.RecordedAsync(
                HttpContext,
                await DeleteBlobsAndRespondAsync(projectId, bucket, cancellationToken),
                projectId,
                AuditActions.BucketDeleted,
                AuditTargets.Bucket,
                bucket),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> DeleteBlobsAndRespondAsync(string projectId, string bucket, CancellationToken cancellationToken)
    {
        var removed = await blobs.DeleteBucketAsync(projectId, bucket, cancellationToken);
        return removed switch
        {
            S3Deleted => Results.Json(new DeletedResponse(bucket), ServerJson.Options),
            S3Error error => RequestAuth.ErrorResult(
                StatusCodes.Status502BadGateway,
                "object_storage_error",
                $"Bucket metadata was deleted but removing mirrored blobs failed: {error.Code}."),
        };
    }
}
