using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Files;

public sealed class CreateBucketActionEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/files/buckets");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        FilesResponse response = session switch
        {
            AuthenticatedUser user => await ReadAndCreateAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
        };
        return FilesWorkspace.ToResult(response);
    }

    private async ValueTask<FilesResponse> ReadAndCreateAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await FilesWorkspace.ReadSignalsAsync(HttpContext, cancellationToken);
        return signals switch
        {
            FilesSignals values => await ScopeAndCreateAsync(user, values, cancellationToken),
            InvalidSignalPayload invalid => FilesWorkspace.FailureScreen(
                new FilesScopeFailure(invalid.Message),
                new FilesToast("error", invalid.Message)),
        };
    }

    private async ValueTask<FilesResponse> ScopeAndCreateAsync(AuthenticatedUser user, FilesSignals values, CancellationToken cancellationToken)
    {
        var scope = await FilesWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            values.ActiveProjectId,
            allowFallback: false,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await CreateAsync(project, values.NewBucketName, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
            FilesScopeFailure failure => FilesWorkspace.FailureScreen(failure, new FilesToast("error", failure.Message)),
        };
    }

    private async ValueTask<FilesScreen> CreateAsync(ProjectInfo project, string bucketName, CancellationToken cancellationToken)
    {
        var created = await systemStore.CreateBucketAsync(project.Id, bucketName, cancellationToken);
        return created switch
        {
            BucketInfo bucket => await FilesWorkspace.LoadScreenAsync(
                systemStore,
                project,
                bucket.Name,
                string.Empty,
                new FilesToast("ok", $"Bucket '{bucket.Name}' created."),
                resetForm: true,
                cancellationToken),
            SystemConflict conflict => await ReloadWithErrorAsync(project, conflict.Message, cancellationToken),
            SystemValidation invalid => await ReloadWithErrorAsync(project, invalid.Message, cancellationToken),
            SystemStorageError error => await ReloadWithErrorAsync(project, error.Message, cancellationToken),
        };
    }

    private ValueTask<FilesScreen> ReloadWithErrorAsync(ProjectInfo project, string message, CancellationToken cancellationToken) =>
        FilesWorkspace.LoadScreenAsync(
            systemStore,
            project,
            string.Empty,
            string.Empty,
            new FilesToast("error", message),
            resetForm: false,
            cancellationToken);
}
