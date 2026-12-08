using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class CreateApiKeyEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit, CredentialAuthors authors) : Endpoint<CreateApiKeyRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/keys");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Create API key");
        Description("Creates a project API key with read, write and/or admin scopes and an optional expiry; the secret is returned once. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<CreatedApiKeyResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(CreateApiKeyRequest request, CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await CreateAsync(projectId, request, granted.User.UserId, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, CreateApiKeyRequest request, string createdBy, CancellationToken cancellationToken)
    {
        var author = await authors.OfUserAsync(projectId, createdBy, createdBy, cancellationToken);
        if (author is SystemStorageError authorFailure)
        {
            return RequestAuth.StorageErrorResult(authorFailure.Message);
        }

        var res = await systemStore.CreateApiKeyAsync(projectId, request, CredentialAuthors.Of(author), cancellationToken);
        return res switch
        {
            CreatedApiKeyResponse created => await audit.RecordedAsync(
                HttpContext,
                Results.Json(created, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                projectId,
                AuditActions.ApiKeyCreated,
                AuditTargets.ApiKey,
                created.Key.Id,
                AuditStore.Details(("name", created.Key.Name), ("prefix", created.Key.Prefix), ("scopes", string.Join(',', created.Key.Scopes ?? [])))),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
