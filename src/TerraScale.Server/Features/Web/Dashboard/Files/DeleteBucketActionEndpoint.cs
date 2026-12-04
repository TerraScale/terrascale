using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Files;

public sealed class DeleteBucketActionEndpoint(RequestAuth auth, SystemStore systemStore, FileBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/files/buckets/{bucket}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        FilesResponse response = session switch
        {
            AuthenticatedUser user => await ScopeAndDeleteAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
        };
        return FilesWorkspace.ToResult(response);
    }

    private async ValueTask<FilesResponse> ScopeAndDeleteAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await FilesWorkspace.ReadSignalsAsync(HttpContext, cancellationToken);
        var signalProjectId = signals switch
        {
            FilesSignals values => values.ActiveProjectId,
            InvalidSignalPayload => string.Empty,
        };
        var scope = await FilesWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            signalProjectId,
            allowFallback: false,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await DeleteAsync(project, WebSession.RouteValue(HttpContext, "bucket"), cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
            FilesScopeFailure failure => FilesWorkspace.FailureScreen(failure, new FilesToast("error", failure.Message)),
        };
    }

    private async ValueTask<FilesScreen> DeleteAsync(ProjectInfo project, string bucketName, CancellationToken cancellationToken)
    {
        var deleted = await systemStore.DeleteBucketAsync(project.Id, bucketName, cancellationToken);
        return deleted switch
        {
            bool => await RemoveBlobsAndReloadAsync(project, bucketName, cancellationToken),
            SystemNotFound notFound => await ReloadAsync(project, bucketName, new FilesToast("error", notFound.Message), cancellationToken),
            SystemStorageError error => await ReloadAsync(project, bucketName, new FilesToast("error", error.Message), cancellationToken),
        };
    }

    private ValueTask<FilesScreen> RemoveBlobsAndReloadAsync(ProjectInfo project, string bucketName, CancellationToken cancellationToken)
    {
        blobs.DeleteBucket(project.Id, bucketName);
        return ReloadAsync(project, string.Empty, new FilesToast("ok", $"Bucket '{bucketName}' deleted."), cancellationToken);
    }

    private ValueTask<FilesScreen> ReloadAsync(ProjectInfo project, string bucketName, FilesToast toast, CancellationToken cancellationToken) =>
        FilesWorkspace.LoadScreenAsync(systemStore, project, bucketName, string.Empty, toast, resetForm: false, cancellationToken);
}
