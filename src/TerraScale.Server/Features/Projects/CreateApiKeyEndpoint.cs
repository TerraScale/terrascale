using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class CreateApiKeyEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<CreateApiKeyRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/keys");
        AuthenticateInHandler();
        Tags("Projects");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<CreatedApiKeyResponse>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateApiKeyRequest request, CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => await CreateAsync(projectId, request.Name, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateApiKeyAsync(projectId, name, cancellationToken);
        return res switch
        {
            CreatedApiKeyResponse created => Results.Json(created, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
