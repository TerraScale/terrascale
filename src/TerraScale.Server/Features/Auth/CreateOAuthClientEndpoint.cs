using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class CreateOAuthClientEndpoint(RequestAuth auth, AuthStore authStore, AuditStore audit, CredentialAuthors authors) : Endpoint<CreateOAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/oauth/clients");
        AuthenticateInHandler();
        Tags("OAuth");
        Summary("Create OAuth client");
        Description("Registers an OAuth 2.0 / OIDC client for a project and returns its client secret once. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<CreatedOAuthClientResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CreateOAuthClientRequest request, CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted granted => await CreateAsync(projectId, request, granted.User.UserId, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, CreateOAuthClientRequest request, string createdBy, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var author = await authors.OfUserAsync(projectId, createdBy, createdBy, cancellationToken);
        return author switch
        {
            CredentialAuthor resolved => await CreateClientAsync(projectId, request, resolved, cancellationToken),
            NoCredentialAuthor => await CreateClientAsync(projectId, request, null, cancellationToken),
            CredentialAuthorDenied denied => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, MemberCredentialOffboarding.RemovalReason, denied.Message),
            SystemStorageError failure => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message),
        };
    }

    private async ValueTask<IResult> CreateClientAsync(string projectId, CreateOAuthClientRequest request, CredentialAuthor? createdBy, CancellationToken cancellationToken)
    {
        var created = await authStore.CreateOAuthClientAsync(projectId, request, createdBy, cancellationToken);
        return created switch
        {
            CreatedOAuthClientResponse response => await audit.RecordedAsync(
                HttpContext,
                Results.Json(response, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                projectId,
                AuditActions.OAuthClientCreated,
                AuditTargets.OAuthClient,
                response.Client.ClientId,
                AuditStore.Details(("name", response.Client.Name), ("scopes", response.Client.Scopes), ("public", response.Client.IsPublic ? "true" : "false"))),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
