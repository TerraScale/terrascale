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
        Summary("Create API key");
        Description("Creates a project API key with read, write and/or admin scopes and an optional expiry; the secret is returned once. Requires the project owner's user session; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<CreatedApiKeyResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(CreateApiKeyRequest request, CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await CreateAsync(projectId, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, CreateApiKeyRequest request, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateApiKeyAsync(projectId, request, cancellationToken);
        return res switch
        {
            CreatedApiKeyResponse created => Results.Json(created, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
